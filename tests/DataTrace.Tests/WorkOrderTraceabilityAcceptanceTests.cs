using System.Diagnostics;
using DataTrace.Application.Configuration;
using DataTrace.Application.Runtime;
using DataTrace.Collector;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DataTrace.Tests;

/// <summary>任务 09：工单精确绑定、原子同步切换、归属查询区分、补认审计与进度口径。</summary>
public class WorkOrderTraceabilityAcceptanceTests
{
    private static async Task<ConfigDbContext> OpenConfigAsync(InfrastructureContext ctx)
        => ctx.Scope.ServiceProvider.GetRequiredService<ConfigDbContext>();

    private static async Task<(ConfigDbContext Db, IConfigRepository Repo, Recipe Recipe, Station First, Station Last)> PrepareAsync(
        InfrastructureContext ctx,
        bool withStations = false)
    {
        var db = await OpenConfigAsync(ctx);
        var recipe = new Recipe { Code = "MODEL-X", Name = "同型号", Model = "MODEL-X", Enabled = true };
        db.Recipes.Add(recipe);
        await db.SaveChangesAsync();

        Station? first = null;
        Station? last = null;
        if (withStations)
        {
            var plcId = await db.PlcConnections.Select(item => item.Id).FirstAsync();
            first = new Station
            {
                Code = "WO-FIRST",
                Name = "首站",
                Sequence = 9000,
                IsFirstStation = true,
                Enabled = true,
                PlcConnectionId = plcId
            };
            last = new Station
            {
                Code = "WO-LAST",
                Name = "末站",
                Sequence = 10000,
                IsLastStation = true,
                Enabled = true,
                PlcConnectionId = plcId
            };
            db.Stations.AddRange(first, last);
            await db.SaveChangesAsync();
        }

        var repo = ctx.Scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        await repo.BumpVersionAsync();
        return (db, repo, recipe, first!, last!);
    }

    private static async Task<WorkOrder> AddOrderAsync(
        IConfigRepository repo,
        Recipe recipe,
        string code,
        WorkOrderBindingMode mode,
        int? planned = 10)
    {
        await repo.SaveWorkOrderAsync(new WorkOrder
        {
            Code = code,
            RecipeId = recipe.Id,
            Model = recipe.Model,
            BindingMode = mode,
            PlannedQuantity = planned,
            Status = WorkOrderStatus.Pending
        });
        return (await repo.GetWorkOrdersAsync()).Single(order => order.Code == code);
    }

    private static CollectAssessment Assessment() => new() { TagValues = [], Products = [], Curves = [] };

    private static async Task<CollectSessionCoordinator> CoordinatorAsync(InfrastructureContext ctx)
        => new(ctx.ScopeFactory, NullLogger<CollectSessionCoordinator>.Instance);

    [Fact]
    public async Task Atomic_switch_rolls_back_both_when_second_step_fails_and_keeps_only_order_branch()
    {
        var workspace = new TempWorkspace();
        var path = workspace.Path("config.db");
        await using var db = await TestDatabase.CreateConfigAsync(path);
        db.SystemSettings.Add(new SystemSettings { CollectEnabled = false });
        db.ConfigVersions.Add(new ConfigVersion { Version = 1 });
        var recipeA = new Recipe { Code = "A", Name = "型号A", Model = "A", Enabled = true };
        var recipeB = new Recipe { Code = "B", Name = "型号B", Model = "B", Enabled = true };
        db.Recipes.AddRange(recipeA, recipeB);
        await db.SaveChangesAsync();

        var repo = new ConfigRepository(db, TestDatabase.FactoryFor(db));
        var changes = new ConfigurationChangeService(repo, new AuditLogger(db));
        await repo.SaveWorkOrderAsync(new WorkOrder { Code = "WO-A", RecipeId = recipeA.Id, Model = "A", BindingMode = WorkOrderBindingMode.Exact });
        await repo.SaveWorkOrderAsync(new WorkOrder { Code = "WO-B", RecipeId = recipeB.Id, Model = "B", BindingMode = WorkOrderBindingMode.Exact });
        var orderA = (await repo.GetWorkOrdersAsync()).Single(order => order.Code == "WO-A");
        var orderB = (await repo.GetWorkOrdersAsync()).Single(order => order.Code == "WO-B");

        await changes.SetCurrentWorkOrderAndRecipeAsync(
            orderA.Id, recipeA.Id,
            new ConfigAudit("alice", "Activate", "WorkOrder", "WO-A", null, "current=true"),
            new ConfigAudit("alice", "Activate", "Recipe", "A", null, "active=A"));
        Assert.True((await repo.GetWorkOrdersAsync()).Single(order => order.Id == orderA.Id).IsCurrent);
        Assert.Equal(recipeA.Id, (await repo.GetSnapshotAsync()).Settings.ActiveRecipeId);
        var versionBefore = await repo.GetVersionAsync();

        var failed = await Assert.ThrowsAsync<ConfigurationChangeFailedException>(() =>
            changes.SetCurrentWorkOrderAndRecipeAsync(
                orderB.Id, 999999,
                new ConfigAudit("alice", "Activate", "WorkOrder", "WO-B", null, "current=true"),
                new ConfigAudit("alice", "Activate", "Recipe", "999999", null, "active=missing")));
        Assert.Contains("回滚", failed.Message);

        db.ChangeTracker.Clear();
        var ordersAfterFailure = await repo.GetWorkOrdersAsync();
        Assert.True(ordersAfterFailure.Single(order => order.Id == orderA.Id).IsCurrent);
        Assert.False(ordersAfterFailure.Single(order => order.Id == orderB.Id).IsCurrent);
        Assert.Equal(WorkOrderStatus.InProgress, ordersAfterFailure.Single(order => order.Id == orderA.Id).Status);
        Assert.Equal(WorkOrderStatus.Pending, ordersAfterFailure.Single(order => order.Id == orderB.Id).Status);
        Assert.Equal(recipeA.Id, (await repo.GetSnapshotAsync()).Settings.ActiveRecipeId);
        Assert.Equal(versionBefore, await repo.GetVersionAsync());

        // 成功同时切换
        await changes.SetCurrentWorkOrderAndRecipeAsync(
            orderB.Id, recipeB.Id,
            new ConfigAudit("alice", "Activate", "WorkOrder", "WO-B", null, "current=true"),
            new ConfigAudit("alice", "Activate", "Recipe", "B", null, "active=B"));
        db.ChangeTracker.Clear();
        Assert.True((await repo.GetWorkOrdersAsync()).Single(order => order.Id == orderB.Id).IsCurrent);
        Assert.Equal(recipeB.Id, (await repo.GetSnapshotAsync()).Settings.ActiveRecipeId);

        // 保留“只设当前工单”分支：型号保持 B
        await changes.SetCurrentWorkOrderAndRecipeAsync(
            orderA.Id, null,
            new ConfigAudit("alice", "Activate", "WorkOrder", "WO-A", null, "current=true"));
        db.ChangeTracker.Clear();
        Assert.True((await repo.GetWorkOrdersAsync()).Single(order => order.Id == orderA.Id).IsCurrent);
        Assert.Equal(recipeB.Id, (await repo.GetSnapshotAsync()).Settings.ActiveRecipeId);
    }

    [Fact]
    public async Task Exact_binding_interleaved_same_model_cross_month_rename_delete_and_zero_intersection()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        var (db, repo, recipe, first, last) = await PrepareAsync(ctx, withStations: true);
        var orderA = await AddOrderAsync(repo, recipe, "WO-A", WorkOrderBindingMode.Exact);
        var orderB = await AddOrderAsync(repo, recipe, "WO-B", WorkOrderBindingMode.Exact);
        var snapshot = await repo.GetSnapshotAsync();
        var firstStation = snapshot.Stations.Single(station => station.Code == "WO-FIRST");
        var lastStation = snapshot.Stations.Single(station => station.Code == "WO-LAST");
        var config = new AppConfigurationSnapshot
        {
            Settings = snapshot.Settings.Clone(),
            PlcConnections = snapshot.PlcConnections,
            Stations = [firstStation, lastStation],
            Recipes = snapshot.Recipes,
            ActiveRecipe = recipe
        };
        var coordinator = await CoordinatorAsync(ctx);

        await repo.SetCurrentWorkOrderWithRecipeAsync(orderA.Id, recipe.Id);

        // A 第一件 08:00 首站锁定 A；B 13:00 开单后，A 最后一件 14:00 才过末站。
        var aStart = new DateTime(2026, 12, 31, 23, 50, 0);
        var aFinish = new DateTime(2027, 1, 1, 0, 10, 0);
        var bStart = new DateTime(2027, 1, 1, 0, 5, 0);
        var bFinish = new DateTime(2027, 1, 1, 0, 20, 0);

        var aFirst = await coordinator.PersistAsync(
            firstStation, config, "PALLET-A", aStart, Stopwatch.StartNew(), null, Assessment(), null, CancellationToken.None,
            deviceEventId: 9001);
        Assert.Equal(orderA.Id, aFirst.Record.WorkOrderId);
        Assert.Equal("WO-A", aFirst.Record.WorkOrderCodeSnapshot);
        Assert.Equal(recipe.Model, aFirst.Record.WorkOrderModelSnapshot);
        Assert.Equal(aStart, aFirst.Record.WorkOrderBoundAt);

        // 切换当前工单到 B：A 的在制件仍属于 A。
        await repo.SetCurrentWorkOrderWithRecipeAsync(orderB.Id, recipe.Id);
        var aLast = await coordinator.PersistAsync(
            lastStation, config, "PALLET-A", aFinish, Stopwatch.StartNew(), null, Assessment(), CancellationToken.None);
        Assert.Equal(orderA.Id, aLast.Record.WorkOrderId);
        Assert.Equal("WO-A", aLast.Record.WorkOrderCodeSnapshot);
        Assert.Equal(aStart, aLast.Record.WorkOrderBoundAt);

        var bFirst = await coordinator.PersistAsync(
            firstStation, config, "PALLET-B", bStart, Stopwatch.StartNew(), null, Assessment(), CancellationToken.None);
        Assert.Equal(orderB.Id, bFirst.Record.WorkOrderId);
        var bLast = await coordinator.PersistAsync(
            lastStation, config, "PALLET-B", bFinish, Stopwatch.StartNew(), null, Assessment(), CancellationToken.None);
        Assert.Equal(orderB.Id, bLast.Record.WorkOrderId);

        var store = ctx.Scope.ServiceProvider.GetRequiredService<IRuntimeStore>();
        var all = await store.QueryAsync(new CollectQueryRequest
        {
            From = new DateTime(2026, 12, 1),
            To = new DateTime(2027, 2, 1),
            Take = 100
        });
        Assert.Equal(4, all.Total);

        var aRecords = await store.QueryAsync(new CollectQueryRequest
        {
            From = new DateTime(2026, 12, 1),
            To = new DateTime(2027, 2, 1),
            WorkOrderId = orderA.Id,
            WorkOrderMatchMode = WorkOrderMatchMode.Bound,
            Take = 100
        });
        var bRecords = await store.QueryAsync(new CollectQueryRequest
        {
            From = new DateTime(2026, 12, 1),
            To = new DateTime(2027, 2, 1),
            WorkOrderId = orderB.Id,
            WorkOrderMatchMode = WorkOrderMatchMode.Bound,
            Take = 100
        });
        Assert.Equal(2, aRecords.Total);
        Assert.Equal(2, bRecords.Total);
        Assert.Empty(aRecords.Items.Select(item => (item.MonthKey, item.Record.Id))
            .Intersect(bRecords.Items.Select(item => (item.MonthKey, item.Record.Id))));
        Assert.All(aRecords.Items, item => Assert.Equal("WO-A", item.Record.WorkOrderCodeSnapshot));
        Assert.All(bRecords.Items, item => Assert.Equal("WO-B", item.Record.WorkOrderCodeSnapshot));

        // 改名：历史快照仍可按旧快照号查询；按稳定标识仍只返回原单。
        var renamed = (await repo.GetWorkOrdersAsync()).Single(order => order.Id == orderA.Id);
        renamed.Code = "WO-A-RENAMED";
        await repo.SaveWorkOrderAsync(renamed);
        var oldSnapshotQuery = await store.QueryAsync(new CollectQueryRequest
        {
            From = new DateTime(2026, 12, 1),
            To = new DateTime(2027, 2, 1),
            WorkOrderCode = "WO-A",
            WorkOrderMatchMode = WorkOrderMatchMode.Bound,
            Take = 100
        });
        Assert.Equal(2, oldSnapshotQuery.Total);
        Assert.All(oldSnapshotQuery.Items, item => Assert.Equal("WO-A", item.Record.WorkOrderCodeSnapshot));

        // 删除：历史记录仍按稳定标识与快照可查，不串到 B。
        await repo.DeleteWorkOrderAsync(orderA.Id);
        var deletedQuery = await store.QueryAsync(new CollectQueryRequest
        {
            From = new DateTime(2026, 12, 1),
            To = new DateTime(2027, 2, 1),
            WorkOrderId = orderA.Id,
            WorkOrderMatchMode = WorkOrderMatchMode.Bound,
            Take = 100
        });
        Assert.Equal(2, deletedQuery.Total);
        Assert.Empty(deletedQuery.Items.Select(item => (item.MonthKey, item.Record.Id))
            .Intersect(bRecords.Items.Select(item => (item.MonthKey, item.Record.Id))));
        var snapshots = await store.ListWorkOrderSnapshotsAsync();
        Assert.Contains(snapshots, item => item.WorkOrderCode == "WO-A" && item.WorkOrderId == orderA.Id);

        // 断电重放：同一设备事件再次提交按事件身份去重，不改变原绑定也不归到当前单 B。
        var replay = await coordinator.PersistAsync(
            firstStation, config, "PALLET-A", aStart, Stopwatch.StartNew(), null, Assessment(), null, CancellationToken.None,
            deviceEventId: 9001);
        Assert.Equal(orderA.Id, replay.Record.WorkOrderId);
        Assert.Equal("WO-A", replay.Record.WorkOrderCodeSnapshot);
    }

    [Fact]
    public async Task Query_distinguishes_bound_inferred_and_unbound_and_reassign_is_audited()
    {
        await using var ctx = await InfrastructureContext.CreateAsync(configure: services =>
            services.AddScoped<DataTrace.Application.Identity.IConfigurationAuthorizer, AllowAllAuthorizer>());
        var (db, repo, recipe, first, last) = await PrepareAsync(ctx, withStations: true);
        var orderA = await AddOrderAsync(repo, recipe, "WO-A", WorkOrderBindingMode.Exact);
        var orderB = await AddOrderAsync(repo, recipe, "WO-B", WorkOrderBindingMode.Exact);
        var snapshot = await repo.GetSnapshotAsync();
        var firstStation = snapshot.Stations.Single(station => station.Code == "WO-FIRST");
        var lastStation = snapshot.Stations.Single(station => station.Code == "WO-LAST");
        var config = new AppConfigurationSnapshot
        {
            Settings = snapshot.Settings.Clone(),
            PlcConnections = snapshot.PlcConnections,
            Stations = [firstStation, lastStation],
            Recipes = snapshot.Recipes,
            ActiveRecipe = recipe
        };
        var coordinator = await CoordinatorAsync(ctx);
        await repo.SetCurrentWorkOrderWithRecipeAsync(orderA.Id, recipe.Id);
        var bound = await coordinator.PersistAsync(
            firstStation, config, "P-BOUND", new DateTime(2026, 12, 20, 9, 0, 0), Stopwatch.StartNew(), null, Assessment(), CancellationToken.None);

        await repo.SetCurrentWorkOrderWithRecipeAsync(orderB.Id, recipe.Id);
        await repo.SaveWorkOrderAsync(new WorkOrder
        {
            Id = orderB.Id,
            Code = orderB.Code,
            RecipeId = recipe.Id,
            Model = recipe.Model,
            BindingMode = WorkOrderBindingMode.Ledger,
            PlannedQuantity = 10,
            Status = WorkOrderStatus.InProgress,
            StartDate = new DateTime(2026, 12, 20),
            EndDate = new DateTime(2026, 12, 20)
        });
        // 台账模式下首站不再绑定工单，形成未绑定记录。
        var unbound = await coordinator.PersistAsync(
            firstStation, config, "P-UNBOUND", new DateTime(2026, 12, 20, 10, 0, 0), Stopwatch.StartNew(), null, Assessment(), CancellationToken.None);
        Assert.Null(unbound.Record.WorkOrderId);
        Assert.Null(unbound.Record.WorkOrderCodeSnapshot);

        var store = ctx.Scope.ServiceProvider.GetRequiredService<IRuntimeStore>();
        var requestBase = new CollectQueryRequest
        {
            From = new DateTime(2026, 12, 20),
            To = new DateTime(2026, 12, 21),
            Take = 100
        };
        var boundOnly = await store.QueryAsync(new CollectQueryRequest
        {
            From = requestBase.From,
            To = requestBase.To,
            Take = 100,
            WorkOrderMatchMode = WorkOrderMatchMode.Bound
        });
        Assert.Equal(1, boundOnly.Total);
        Assert.Equal("P-BOUND", boundOnly.Items.Single().Record.PalletCode);

        var unboundOnly = await store.QueryAsync(new CollectQueryRequest
        {
            From = requestBase.From,
            To = requestBase.To,
            Take = 100,
            WorkOrderMatchMode = WorkOrderMatchMode.Unbound
        });
        Assert.Equal(1, unboundOnly.Total);
        Assert.Equal("P-UNBOUND", unboundOnly.Items.Single().Record.PalletCode);

        var inferred = await store.QueryAsync(new CollectQueryRequest
        {
            From = requestBase.From,
            To = requestBase.To,
            Take = 100,
            WorkOrderMatchMode = WorkOrderMatchMode.Inferred,
            InferredWorkOrderRecipeCode = recipe.Code,
            InferredWorkOrderFrom = new DateTime(2026, 12, 20, 9, 30, 0),
            InferredWorkOrderTo = new DateTime(2026, 12, 20, 11, 0, 0)
        });
        Assert.Equal(1, inferred.Total);
        Assert.Equal("P-UNBOUND", inferred.Items.Single().Record.PalletCode);

        // 有权限人员补认未绑定历史记录并写审计；历史记录不会被批量猜填。
        var association = ctx.Scope.ServiceProvider.GetRequiredService<IWorkOrderAssociationService>();
        var result = await association.ReassignAsync(
            orderB.Id, unbound.MonthKey, [unbound.Record.Id], "admin", "现场核对为 B 单补录");
        Assert.Equal(1, result.UpdatedRecords);
        var after = await store.QueryAsync(new CollectQueryRequest
        {
            From = requestBase.From,
            To = requestBase.To,
            Take = 100,
            WorkOrderId = orderB.Id,
            WorkOrderMatchMode = WorkOrderMatchMode.Bound
        });
        Assert.Equal(1, after.Total);
        Assert.Equal("WO-B", after.Items.Single().Record.WorkOrderCodeSnapshot);
        var audit = ctx.Scope.ServiceProvider.GetRequiredService<IAuditLogger>();
        var logs = await audit.QueryAsync(entityType: "CollectRecord", take: 10);
        Assert.Contains(logs.Items, item => item.Action == "ReassignWorkOrder" && item.UserName == "admin");
    }

    [Fact]
    public async Task Progress_counts_pieces_not_station_rows_and_uses_clear_unit_basis()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        var (db, repo, recipe, first, last) = await PrepareAsync(ctx, withStations: true);
        var order = await AddOrderAsync(repo, recipe, "WO-PROGRESS", WorkOrderBindingMode.Exact, planned: 10);
        var snapshot = await repo.GetSnapshotAsync();
        var lastStation = snapshot.Stations.Single(station => station.Code == "WO-LAST");
        var factory = ctx.Scope.ServiceProvider.GetRequiredService<RuntimeDbFactory>();

        async Task AddPieceAsync(string pallet, bool completed, Judgement[] stationJudgements, SessionStatus status)
        {
            await using var month = factory.Open("202612");
            var session = new PalletSession
            {
                SerialNo = $"SN-{pallet}",
                PalletCode = pallet,
                StartTime = new DateTime(2026, 12, 20, 8, 0, 0),
                Status = status,
                Judgement = stationJudgements.LastOrDefault(),
                WorkOrderId = order.Id,
                WorkOrderCodeSnapshot = order.Code,
                WorkOrderModelSnapshot = recipe.Model,
                WorkOrderRecipeCodeSnapshot = recipe.Code,
                WorkOrderBoundAt = new DateTime(2026, 12, 20, 8, 0, 0)
            };
            month.PalletSessions.Add(session);
            await month.SaveChangesAsync();
            for (var index = 0; index < stationJudgements.Length; index++)
            {
                month.CollectRecords.Add(new CollectRecord
                {
                    PalletSessionId = session.Id,
                    SerialNo = session.SerialNo,
                    PalletCode = pallet,
                    StationId = completed && index == stationJudgements.Length - 1 ? lastStation.Id : first.Id,
                    StationCode = completed && index == stationJudgements.Length - 1 ? lastStation.Code : first.Code,
                    TriggerTime = new DateTime(2026, 12, 20, 9, index, 0),
                    CompleteTime = new DateTime(2026, 12, 20, 9, index, 0),
                    ResultCode = ResultCodes.Success,
                    Judgement = stationJudgements[index],
                    RecipeCode = recipe.Code,
                    WorkOrderId = order.Id,
                    WorkOrderCodeSnapshot = order.Code,
                    WorkOrderModelSnapshot = recipe.Model,
                    WorkOrderRecipeCodeSnapshot = recipe.Code,
                    WorkOrderBoundAt = session.WorkOrderBoundAt
                });
            }

            await month.SaveChangesAsync();
        }

        // 一次合格：两站都 OK；返工：首站 NG、末站 OK；报废：末站 NG；在制：未到末站。
        await AddPieceAsync("P1", true, [Judgement.Ok, Judgement.Ok], SessionStatus.Closed);
        await AddPieceAsync("P2", true, [Judgement.Ng, Judgement.Ok], SessionStatus.Closed);
        await AddPieceAsync("P3", true, [Judgement.Ok, Judgement.Ng], SessionStatus.Closed);
        await AddPieceAsync("P4", false, [Judgement.Ok], SessionStatus.Open);

        var service = ctx.Scope.ServiceProvider.GetRequiredService<IWorkOrderProgressService>();
        var progress = await service.GetProgressAsync(order);
        Assert.Equal(10, progress.PlannedQuantity);
        Assert.Equal(3, progress.Completed);
        Assert.Equal(1, progress.FirstPassQualified);
        Assert.Equal(1, progress.Reworked);
        Assert.Equal(2, progress.FinalQualified);
        Assert.Equal(1, progress.Scrapped);
        Assert.Equal(1, progress.InProgress);
        Assert.Contains("不按工站采集行数", progress.UnitBasis);
    }

    private sealed class AllowAllAuthorizer : DataTrace.Application.Identity.IConfigurationAuthorizer
    {
        public Task AuthorizeChangeAsync(string actor, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task AuthorizeRoleAsync(string actor, IReadOnlyCollection<string> allowedRoles, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task AuthorizeCurrentRoleAsync(IReadOnlyCollection<string> allowedRoles, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
