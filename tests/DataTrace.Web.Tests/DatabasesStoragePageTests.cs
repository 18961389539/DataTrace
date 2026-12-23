using DataTrace.Application.Backup;
using DataTrace.Application.Runtime;
using DataTrace.Application.Storage;
using DataTrace.Domain.Constants;
using DataTrace.Web.Components.Pages;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace DataTrace.Web.Tests;

/// <summary>数据库与存储页：容量预测、分级归档、保留策略、完整性检查、低负载维护与恢复演练入口。</summary>
public class DatabasesStoragePageTests : WebTestBase
{
    private static readonly DateTime Now = new(2026, 12, 20, 4, 0, 0, DateTimeKind.Local);
    private readonly Mock<IDatabaseInventoryService> _inventory = new();
    private readonly Mock<IStorageGovernanceService> _governance = new();
    private readonly Mock<IRestoreDrillService> _restoreDrill = new();

    private void RegisterServices()
    {
        UseRole(AppRoles.Administrator);
        _inventory.Setup(x => x.InspectAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DatabaseInventoryReport(Now, "Asia/Shanghai", 20,
            [
                new DatabaseInventoryItem("config", null, "config.db", 20, 20, false, 1024, 0, 0,
                    null, null, null, null, true, "正常", Now)
            ]));

        _governance.Setup(x => x.ForecastCapacityAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorageCapacityForecast
            {
                GeneratedAt = Now,
                DataRoot = "data",
                UsedBytes = 2L * 1024 * 1024,
                DiskCapacityBytes = 100L * 1024 * 1024,
                DiskFreeBytes = 50L * 1024 * 1024,
                MonthlyGrowthBytes = 1024 * 1024,
                DailyGrowthBytes = 1024 * 1024 / 30d,
                DaysUntilFull = 1500,
                EstimatedFullAt = Now.AddDays(1500),
                Projected30DaysBytes = 3L * 1024 * 1024,
                Projected90DaysBytes = 5L * 1024 * 1024,
                Status = StorageForecastStatus.Healthy,
                WarningDays = 30,
                CriticalDays = 7,
                Summary = "容量充足，按当前增速预计 1500 天后写满。",
                History = [new StorageHistoryPoint("202612", 2L * 1024 * 1024, 3)],
                Recommendations = ["当前热数据窗口 3 个月，历史月份可归档以降低在线查询负载。"]
            });
        _governance.Setup(x => x.GetProviderReport())
            .Returns(new DatabaseProviderReport("SQLite", "SQLite 本地文件：data", false,
            [
                new DatabaseProviderCapability("SQLite", true, true, false, false, "WAL + 备份", "默认"),
                new DatabaseProviderCapability("PostgreSQL", false, false, true, true, "VACUUM + pg_dump", "可选")
            ], []));
        _governance.Setup(x => x.GetRetentionPolicyAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorageRetentionPolicyView
            {
                CustomerId = "dev",
                LineName = "LINE-1",
                DefaultRetentionDays = 1095,
                EffectiveRules =
                [
                    new StorageRetentionEffectiveRule(StorageDataType.MonthDatabase, 1095, "数据类型规则（MonthDatabase）"),
                    new StorageRetentionEffectiveRule(StorageDataType.Curve, 365, "数据类型规则（Curve）")
                ],
                Notes = ["规则优先级：数据类型 > 产线 > 客户 > 默认"]
            });
        _governance.Setup(x => x.ListArchivedAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ArchivedMonthInfo("202601", 4096, Now.AddDays(-1), ["runtime/data_202601.db"])]);
        _governance.Setup(x => x.CheckIntegrityAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorageIntegrityReport
            {
                CheckedAt = Now,
                DatabaseCount = 1,
                CurveCount = 1,
                ArchiveCount = 1,
                IndexAssociationCount = 5,
                Findings = [new StorageIntegrityFinding("curve-file-missing", "High", "202612", "发现 1 个曲线文件缺失")]
            });
        _governance.Setup(x => x.RunTieringAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorageTieringReport
            {
                ExecutedAt = Now,
                DryRun = true,
                HotMonths = 3,
                Moves = [new StorageTierMove("202601", StorageTierOperation.Archive, 4096, "data", "archive", ["runtime/data_202601.db"])]
            });
        _governance.Setup(x => x.RunMaintenanceAsync(It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorageMaintenanceExecution
            {
                ExecutedAt = Now,
                DryRun = true,
                Trigger = "manual",
                Databases = [new StorageMaintenanceDatabaseResult("202612", "dry-run", "dry-run", 2048, 2048)],
                Notes = ["已获取数据维护写屏障"]
            });
        _governance.Setup(x => x.RunRetentionAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorageRetentionExecutionReport
            {
                ExecutedAt = Now,
                DryRun = true,
                Candidates = [new StorageRetentionCandidate(StorageDataType.ArchivedMonth, "202001", "archive", 4096, 30, Now.AddDays(-100), false, "过期")]
            });
        _restoreDrill.Setup(x => x.RunAsync(It.IsAny<RestoreDrillRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RestoreDrillReport
            {
                DrillId = "DRILL-1",
                BackupSetPath = "backups/20261220",
                Success = true,
                StartedAt = Now,
                FinishedAt = Now.AddSeconds(12),
                RtoSeconds = 12,
                RpoSeconds = 3600,
                RestoredCollectRecords = 100,
                RestoredPalletSessions = 10,
                VerifiedCurveFiles = 5,
                VerifiedArchiveFiles = 2,
                Steps = [new RestoreDrillStep("校验数据库", true, "quick_check ok", 12)]
            });

        Context.Services.AddSingleton(_inventory.Object);
        Context.Services.AddSingleton(_governance.Object);
        Context.Services.AddSingleton(_restoreDrill.Object);
        Context.Services.AddSingleton(new StorageLifecycleOptions
        {
            HotMonths = 3,
            MaintenanceWindowStart = "03:00",
            MaintenanceWindowEnd = "05:00",
            MaintenanceIntervalHours = 24,
            MaintenanceEnabled = true
        });
    }

    [Fact]
    public async Task Storage_governance_page_renders_sections_and_runs_actions()
    {
        RegisterServices();
        var cut = Context.Render<Databases>();
        cut.WaitForAssertion(() => Assert.Contains("数据容量预测", cut.Markup));

        foreach (var text in new[]
                 {
                     "数据容量预测",
                     "自动存储分级（热数据 / 归档层）",
                     "存储保留策略（客户 / 产线 / 数据类型）",
                     "备份恢复演练",
                     "数据完整性检查（月库 / 曲线 / 索引关联）",
                     "低负载数据库维护",
                     "数据库提供程序与扩展能力"
                 })
        {
            Assert.Contains(text, cut.Markup);
        }

        Assert.Contains("容量充足", cut.Markup);
        Assert.Contains("202601", cut.Markup);
        Assert.Contains("数据类型规则（Curve）", cut.Markup);
        Assert.Contains("PostgreSQL", cut.Markup);

        ClickButton(cut, "立即检查");
        cut.WaitForAssertion(() => Assert.Contains("curve-file-missing", cut.Markup));

        ClickButton(cut, "预览维护");
        cut.WaitForAssertion(() => Assert.Contains("维护预览", cut.Markup));

        ClickButton(cut, "执行恢复演练");
        cut.WaitForAssertion(() => Assert.Contains("恢复演练通过", cut.Markup));

        ClickButton(cut, "预览归档");
        cut.WaitForAssertion(() => Assert.Contains("归档预览", cut.Markup));

        ClickButton(cut, "保留清理预览");
        cut.WaitForAssertion(() => Assert.Contains("清理预览", cut.Markup));
    }
}
