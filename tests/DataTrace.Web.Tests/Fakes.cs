using DataTrace.Application.Acquisition;
using DataTrace.Application.Configuration;
using DataTrace.Application.Identity;
using DataTrace.Collector;
using DataTrace.Domain.Acquisition;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Components.Dialogs;
using DataTrace.Web.Services;
using DataTrace.Contracts;
using DataTrace.Export;
using DataTrace.FileDialogs;
using DataTrace.Globalization;
using DataTrace.Presentation;
using DataTrace.Security;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace DataTrace.Web.Tests;

internal sealed class AllowConfigurationAuthorizer : IConfigurationAuthorizer
{
    public Task AuthorizeChangeAsync(string actor, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public Task AuthorizeRoleAsync(
        string actor,
        IReadOnlyCollection<string> allowedRoles,
        CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public Task AuthorizeCurrentRoleAsync(
        IReadOnlyCollection<string> allowedRoles,
        CancellationToken cancellationToken = default)
        => Task.CompletedTask;
}

/// <summary>内存配置仓库：暴露一份快照，记录写入调用。</summary>
public sealed class FakeConfigRepository : IConfigRepository
{
    public AppConfigurationSnapshot Snapshot { get; set; } = new();

    public List<string> Calls { get; } = [];

    public List<SystemSettings> SavedSettings { get; } = [];

    /// <summary>页面交回来的实体，供断言"界面把什么写下去了"。</summary>
    public List<Station> SavedStations { get; } = [];

    public List<TagDefinition> SavedTags { get; } = [];

    public List<int> DeletedTagIds { get; } = [];

    /// <summary>测试钩子：按批次内序号（从 0 开始）模拟保存失败；单批只在全部成功后才提交到内存记录。</summary>
    public Func<int, Exception?>? BatchTagSaveFailureAt { get; set; }

    public List<CurveDefinition> SavedCurves { get; } = [];

    public List<ConfigurationRevisionSummary> RevisionHistory { get; } = [];

    public List<ConfigurationReviewRecord> PendingReviews { get; } = [];

    public Dictionary<long, ConfigurationRevision> RevisionDetails { get; } = [];

    public Task<IReadOnlyList<ConfigurationReviewRecord>> GetPendingConfigurationReviewsAsync(
        CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<ConfigurationReviewRecord>>(PendingReviews.ToList());

    /// <summary>置为异常工厂即可让读取/保存失败，用于验证页面的降级分支。</summary>
    public Func<Exception>? FailWith { get; set; }

    public int SnapshotReads => Calls.Count(c => c == nameof(GetSnapshotAsync));

    // R13 配置修订链：组件层替身只保留最小形状（空历史），真库行为由 PersistenceStoreTests 覆盖。
    public Task<IReadOnlyList<ConfigurationRevisionSummary>> GetRevisionHistoryAsync(
        int skip = 0, int take = 50, CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(GetRevisionHistoryAsync));
        return Task.FromResult<IReadOnlyList<ConfigurationRevisionSummary>>(RevisionHistory.Skip(skip).Take(take).ToList());
    }

    public Task<ConfigurationRevision?> GetRevisionAsync(long revisionId, CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(GetRevisionAsync));
        return Task.FromResult(RevisionDetails.GetValueOrDefault(revisionId));
    }

    public Task<bool> HasPendingMesOutboxForMonthAsync(string monthKey, CancellationToken cancellationToken = default)
        => Task.FromResult(false);

    public Task AppendRevisionAsync(ConfigAudit audit, CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(AppendRevisionAsync));
        return Task.CompletedTask;
    }

    public Task RestoreRevisionAsync(long revisionId, CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(RestoreRevisionAsync));
        return Task.CompletedTask;
    }

    public Task EnsureCurrentVersionAsync(int expectedVersion, CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(EnsureCurrentVersionAsync));
        if (Snapshot.Version != expectedVersion)
        {
            throw new ConfigurationConcurrencyException(expectedVersion, Snapshot.Version);
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> ValidateSnapshotAsync(AppConfigurationSnapshot snapshot, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<string>>([]);

    public Task<IReadOnlyList<ActiveSessionSummary>> GetActiveSessionSummariesAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<ActiveSessionSummary>>([]);

    public Task<ConfigurationVersionSnapshot?> GetVersionSnapshotAsync(long revisionId, CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(GetVersionSnapshotAsync));
        return Task.FromResult<ConfigurationVersionSnapshot?>(null);
    }

    public Task<ConfigurationVersionSnapshot?> GetVersionSnapshotByConfigVersionAsync(int configVersion, CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(GetVersionSnapshotByConfigVersionAsync));
        return Task.FromResult<ConfigurationVersionSnapshot?>(null);
    }

    public Task<ConfigurationVersionSnapshot> CreateDraftRevisionAsync(CreateConfigurationDraftCommand command, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Web 组件测试替身不实现配置草稿写入，由 DataTrace.Tests 真库用例覆盖。");

    public Task<ConfigurationVersionSnapshot> ValidateDraftRevisionAsync(ValidateConfigurationDraftCommand command, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Web 组件测试替身不实现配置草稿写入，由 DataTrace.Tests 真库用例覆盖。");

    public Task<ConfigurationVersionSnapshot> PublishDraftRevisionAsync(PublishConfigurationDraftCommand command, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Web 组件测试替身不实现配置草稿发布，由 DataTrace.Tests 真库用例覆盖。");

    public Task<ConfigurationVersionSnapshot> PublishPilotDraftRevisionAsync(PublishPilotConfigurationDraftCommand command, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Web 组件测试替身不实现配置试点发布，由 DataTrace.Tests 真库用例覆盖。");

    public Task<ConfigurationVersionSnapshot> UpdateRevisionVerificationAsync(UpdateConfigurationVerificationCommand command, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Web 组件测试替身不实现配置验证状态更新，由 DataTrace.Tests 真库用例覆盖。");

    public Task<ConfigurationVersionSnapshot> DeprecateVersionAsync(DeprecateConfigurationVersionCommand command, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Web 组件测试替身不实现配置版本废弃，由 DataTrace.Tests 真库用例覆盖。");

    public Task<AppConfigurationSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(GetSnapshotAsync));
        ThrowIfConfigured();
        // 每次读都给出新的 Settings 实例，跟真库（每次从 EF 物化）一致。
        // 共用同一个实例时，界面上一改就等于改了"库里的那一行"，
        // "放弃修改"、"改了还没保存"这类用例就全都失去意义了。
        return Task.FromResult(new AppConfigurationSnapshot
        {
            Settings = CloneSettings(Snapshot.Settings),
            PlcConnections = Snapshot.PlcConnections,
            Stations = Snapshot.Stations,
            Recipes = Snapshot.Recipes,
            ActiveRecipe = Snapshot.ActiveRecipe,
            Version = Snapshot.Version,
            ConfigurationRevisionId = Snapshot.ConfigurationRevisionId
        });
    }

    private static SystemSettings CloneSettings(SystemSettings src) => new()
    {
        Id = src.Id,
        ScanIntervalMs = src.ScanIntervalMs,
        WriteRetryCount = src.WriteRetryCount,
        WriteRetryDelayMs = src.WriteRetryDelayMs,
        RetentionYears = src.RetentionYears,
        CurveRootPath = src.CurveRootPath,
        SpoolPath = src.SpoolPath,
        RuntimeDbPath = src.RuntimeDbPath,
        CollectEnabled = src.CollectEnabled,
        MesEnabled = src.MesEnabled,
        MesEndpoint = src.MesEndpoint,
        MesTimeoutSeconds = src.MesTimeoutSeconds,
        MesReceiptMode = src.MesReceiptMode,
        MesSuccessField = src.MesSuccessField,
        MesBusinessCodeField = src.MesBusinessCodeField,
        MesReceiptNoField = src.MesReceiptNoField,
        MesErrorMessageField = src.MesErrorMessageField,
        MesRetryableField = src.MesRetryableField,
        MesSuccessValues = src.MesSuccessValues,
        MesAcceptedValues = src.MesAcceptedValues,
        MesQueryEndpoint = src.MesQueryEndpoint,
        MesAcceptedTimeoutMinutes = src.MesAcceptedTimeoutMinutes,
        SimulatorAutoRun = src.SimulatorAutoRun,
        SimulatorIntervalMs = src.SimulatorIntervalMs,
        SimulatorNgPercent = src.SimulatorNgPercent,
        SimulatorPalletPool = src.SimulatorPalletPool,
        ActiveRecipeId = src.ActiveRecipeId,
        AlarmWebhookUrl = src.AlarmWebhookUrl
    };

    public Task SaveSettingsAsync(SaveSettingsCommand settings, CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(SaveSettingsAsync));
        ThrowIfConfigured();
        SavedSettings.Add(settings.ToEntity());
        return Task.CompletedTask;
    }

    /// <summary>MES 推送状态：默认给一份"没有积压"的快照，用例可覆盖。</summary>
    public MesOutboxSnapshot MesOutboxStatus { get; set; } = new();

    public Task<MesOutboxSnapshot> GetMesOutboxStatusAsync(CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(GetMesOutboxStatusAsync));
        return Task.FromResult(MesOutboxStatus);
    }

    /// <summary>按会话登记的 MES 出站记录；没登记的会话查出 null。</summary>
    public Dictionary<(string MonthKey, long SessionId), MesSessionOutbox> MesOutbox { get; } = new();

    public Task<MesSessionOutbox?> FindMesOutboxAsync(string monthKey, long sessionId, CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(FindMesOutboxAsync));
        return Task.FromResult(MesOutbox.GetValueOrDefault((monthKey, sessionId)));
    }

    public Task<int> GetVersionAsync(CancellationToken cancellationToken = default) => Task.FromResult(Snapshot.Version);

    public Task<IReadOnlyList<PlcConnection>> GetPlcConnectionsAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(Snapshot.PlcConnections);

    public Task<PlcConnection?> GetPlcConnectionAsync(int id, CancellationToken cancellationToken = default)
        => Task.FromResult(Snapshot.PlcConnections.FirstOrDefault(x => x.Id == id));

    public Task<int> SavePlcConnectionAsync(SavePlcConnectionCommand connection, CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(SavePlcConnectionAsync));
        return Task.FromResult(connection.Id);
    }

    public Task DeletePlcConnectionAsync(int id, CancellationToken cancellationToken = default)
        => Recorded(nameof(DeletePlcConnectionAsync));

    public Task<IReadOnlyList<Station>> GetStationsAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(Snapshot.Stations);

    public Task<Station?> GetStationAsync(int id, CancellationToken cancellationToken = default)
        => Task.FromResult(Snapshot.Stations.FirstOrDefault(x => x.Id == id));

    public Task<int> SaveStationAsync(SaveStationCommand station, CancellationToken cancellationToken = default)
    {
        var entity = station.ToEntity();
        SavedStations.Add(entity);
        Calls.Add(nameof(SaveStationAsync));
        return Task.FromResult(entity.Id);
    }

    public Task DeleteStationAsync(int id, CancellationToken cancellationToken = default)
        => Recorded(nameof(DeleteStationAsync));

    public Task<int> SaveTagAsync(SaveTagCommand tag, CancellationToken cancellationToken = default)
    {
        var entity = tag.ToEntity();
        entity.Name = (entity.Name ?? "").Trim();
        SavedTags.Add(entity);
        Calls.Add(nameof(SaveTagAsync));
        return Task.FromResult(entity.Id);
    }

    public Task<int> SaveStationAlarmAsync(SaveStationAlarmCommand alarm, CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(SaveStationAlarmAsync));
        return Task.FromResult(alarm.Id == 0 ? 1 : alarm.Id);
    }

    public Task DeleteStationAlarmAsync(int id, CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(DeleteStationAlarmAsync));
        return Task.CompletedTask;
    }

    public Task DeleteTagAsync(int id, CancellationToken cancellationToken = default)
        => Recorded(nameof(DeleteTagAsync));

    public Task<IReadOnlyList<int>> SaveTagsBatchAsync(
        IReadOnlyList<TagBatchChange> changes,
        CancellationToken cancellationToken = default)
    {
        var stagedTags = new List<TagDefinition>();
        var stagedDeletes = new List<int>();
        var nextId = Math.Max(1, Snapshot.Stations.SelectMany(station => station.Tags).Select(tag => tag.Id).DefaultIfEmpty(0).Max() + 1);
        for (var index = 0; index < changes.Count; index++)
        {
            if (BatchTagSaveFailureAt?.Invoke(index) is { } failure)
            {
                throw failure;
            }

            var change = changes[index];
            if (change.Tag is { } incoming)
            {
                var copy = incoming.Clone();
                copy.Name = (copy.Name ?? "").Trim();
                copy.PositionIndex = copy.PositionIndex > 0 ? copy.PositionIndex : 1;
                if (copy.Id <= 0)
                {
                    copy.Id = nextId++;
                }

                stagedTags.Add(copy);
            }
            else if (change.DeleteId is > 0)
            {
                stagedDeletes.Add(change.DeleteId.Value);
            }
        }

        SavedTags.AddRange(stagedTags);
        DeletedTagIds.AddRange(stagedDeletes);
        Calls.Add(nameof(SaveTagsBatchAsync));
        return Task.FromResult<IReadOnlyList<int>>(stagedTags.Select(tag => tag.Id).ToList());
    }

    public Task<int> SaveCurveAsync(SaveCurveCommand curve, CancellationToken cancellationToken = default)
    {
        var entity = curve.ToEntity();
        entity.Code = entity.Code.Trim();
        SavedCurves.Add(entity);
        Calls.Add(nameof(SaveCurveAsync));
        return Task.FromResult(entity.Id);
    }

    public Task DeleteCurveAsync(int id, CancellationToken cancellationToken = default)
        => Recorded(nameof(DeleteCurveAsync));

    public Task SaveCurveCriteriaAsync(int curveId, IReadOnlyList<SaveCurveCriterionCommand> criteria, CancellationToken cancellationToken = default)
        => Recorded(nameof(SaveCurveCriteriaAsync));

    public Task SaveHeartbeatAsync(SaveHeartbeatCommand heartbeat, CancellationToken cancellationToken = default)
        => Recorded(nameof(SaveHeartbeatAsync));

    public Task<IReadOnlyList<Recipe>> GetRecipesAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(Snapshot.Recipes);

    public Task<SavedRecipe> SaveRecipeAsync(SaveRecipeCommand recipe, CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(SaveRecipeAsync));
        var entity = recipe.ToEntity();
        entity.Code = entity.Code.Trim();
        entity.Name = entity.Name.Trim();
        if (entity.Name.Length == 0)
        {
            entity.Name = entity.Code;
        }

        return Task.FromResult(new SavedRecipe(entity.Id, entity.Code, entity.Name));
    }

    public Task SaveRecipeLimitsAsync(int recipeId, IReadOnlyList<SaveRecipeLimitCommand> limits, CancellationToken cancellationToken = default)
        => Recorded(nameof(SaveRecipeLimitsAsync));

    public Task DeleteRecipeAsync(int id, CancellationToken cancellationToken = default)
        => Recorded(nameof(DeleteRecipeAsync));

    public Task SetActiveRecipeAsync(int? recipeId, CancellationToken cancellationToken = default)
        => Recorded(nameof(SetActiveRecipeAsync));

    /// <summary>工单档案：页面用例直接从这里取列表并断言写下了什么。</summary>
    public List<WorkOrder> WorkOrders { get; } = [];

    public List<WorkOrder> SavedWorkOrders { get; } = [];

    public List<int> DeletedWorkOrderIds { get; } = [];

    public Task<IReadOnlyList<WorkOrder>> GetWorkOrdersAsync(CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(GetWorkOrdersAsync));
        ThrowIfConfigured();
        return Task.FromResult<IReadOnlyList<WorkOrder>>(WorkOrders
            .OrderBy(order => order.Status)
            .ThenByDescending(order => order.CreatedAt)
            .ThenBy(order => order.Code)
            .ToList());
    }

    public Task<WorkOrder?> GetWorkOrderAsync(int id, CancellationToken cancellationToken = default)
        => Task.FromResult(WorkOrders.FirstOrDefault(order => order.Id == id));

    public Task SaveWorkOrderAsync(WorkOrder workOrder, CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(SaveWorkOrderAsync));
        ThrowIfConfigured();
        SavedWorkOrders.Add(workOrder);
        return Task.CompletedTask;
    }

    public Task DeleteWorkOrderAsync(int id, CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(DeleteWorkOrderAsync));
        ThrowIfConfigured();
        DeletedWorkOrderIds.Add(id);
        return Task.CompletedTask;
    }

    public Task SetCurrentWorkOrderAsync(int? id, CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(SetCurrentWorkOrderAsync));
        ThrowIfConfigured();
        foreach (var order in WorkOrders)
        {
            order.IsCurrent = false;
        }

        if (id is int workOrderId && WorkOrders.FirstOrDefault(order => order.Id == workOrderId) is { } target)
        {
            target.IsCurrent = true;
            target.Status = WorkOrderStatus.InProgress;
        }

        return Task.CompletedTask;
    }

    public Task BumpVersionAsync(CancellationToken cancellationToken = default)
        => Recorded(nameof(BumpVersionAsync));

    /// <summary>
    /// 替身不建真事务，直接执行工作块。
    /// </summary>
    /// <remarks>
    /// 这里只做"配置写入 + 审计写入都会被调用到"的接线验证；真正的回滚语义
    /// （审计写失败后配置也没落库）由 DataTrace.Tests 用真 SQLite 配置库验证。
    /// </remarks>
    public Task<T> InTransactionAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken = default)
        => work(cancellationToken);

    private Task Recorded(string call)
    {
        Calls.Add(call);
        return Task.CompletedTask;
    }

    /// <summary>注入了失败原因就抛出去，用来驱动页面的降级分支。</summary>
    private void ThrowIfConfigured()
    {
        if (FailWith is { } factory)
        {
            throw factory();
        }
    }
}

/// <summary>可控的模拟产线，只记录调用并回抛状态。</summary>
public sealed class FakeLineSimulator : ILineSimulator
{
    public LineSimulatorStatus Status { get; set; } = new();

    public List<bool> RunningChanges { get; } = [];

    public List<string?> RunRequests { get; } = [];

    public Func<Exception>? FailRunWith { get; set; }

    /// <summary>默认"走完了"；用例可改成超时/中断，验证页面不再无脑报成功。</summary>
    public LineRunResult RunResult { get; set; } = new(true, null, false, "托盘已走完全线");

    public event Action? Changed;

    public void RaiseChanged() => Changed?.Invoke();

    public void SetRunning(bool running) => RunningChanges.Add(running);

    public Task<LineRunResult> RunOnePalletAsync(string? palletCode = null, CancellationToken cancellationToken = default)
    {
        RunRequests.Add(palletCode);
        if (FailRunWith is { } factory)
        {
            throw factory();
        }

        return Task.FromResult(RunResult);
    }
}

/// <summary>MudBlazor 的提示条替身：ISnackbar 成员太多，用 mock 接住，只把消息收集出来。</summary>
public sealed class ToastSpy
{
    public List<(string Message, Severity Severity, Action<SnackbarOptions>? Configure, string? Key)> Shown { get; } = [];

    public Mock<ISnackbar> Mock { get; } = new();

    public ToastSpy()
    {
        Mock.Setup(s => s.Add(
                It.IsAny<string>(),
                It.IsAny<Severity>(),
                It.IsAny<Action<SnackbarOptions>>(),
                It.IsAny<string?>()))
            .Callback<string, Severity, Action<SnackbarOptions>, string?>((m, severity, configure, key) => Shown.Add((m, severity, configure, key)));
    }

    public IReadOnlyList<string> Messages => Shown.Select(x => x.Message).ToList();

    public string? LastMessage => Shown.Count == 0 ? null : Shown[^1].Message;

    public Severity LastSeverity => Shown.Count == 0 ? Severity.Info : Shown[^1].Severity;

    /// <summary>回放 DtToast 挂上去的时长/交互配置，用来断言严重度分档。</summary>
    public SnackbarOptions OptionsOf(int index = 0)
    {
        var options = new SnackbarOptions(Shown[index].Severity, new SnackbarConfiguration());
        Shown[index].Configure?.Invoke(options);
        return options;
    }
}

/// <summary>确认框替身：记录弹了几次、什么文案（含第二道门的勾选语），并按脚本返回是/否；同时记录编辑类对话框的下发参数。</summary>
public sealed class DialogSpy
{
    /// <summary>打开过的确认框：(标题, 正文, 勾选语)。用来断言问了什么，以及"我了解…"是怎么写的。</summary>
    public List<(string Title, string Message, string Acknowledge)> MessageBoxes { get; } = [];

    /// <summary>打开过的编辑对话框：(标题, 参数)。用来断言页面下发了什么默认值。</summary>
    public List<(string Title, DialogParameters Parameters)> Shown { get; } = [];

    /// <summary>确认框的返回值；不设按"用户点了确认"算，设成 false 模拟用户取消。</summary>
    public bool? MessageBoxResult { get; set; } = true;

    /// <summary>普通三选确认框（ShowMessageBox）：标题、正文、两个按钮文案。</summary>
    public List<(string Title, string Message, string? YesText, string? NoText)> Prompts { get; } = [];

    /// <summary>三选确认框的返回值：true=是，false=否，null=关闭。</summary>
    public bool? PromptResult { get; set; } = true;

    /// <summary>对话框的返回结果；不设则视为用户取消（页面据此不做任何写入）。</summary>
    public DialogResult? DialogResult { get; set; }

    /// <summary>保存前变更摘要确认：记录弹过的摘要，默认按“用户确认”返回。</summary>
    public List<(string Title, DialogParameters Parameters)> Summaries { get; } = [];

    public bool SummaryConfirmed { get; set; } = true;

    public Mock<IDialogService> Mock { get; } = new();

    public DialogSpy()
    {
        // 危险操作确认：页面统一走 ConfirmDangerAsync → ShowAsync<ConfirmDangerDialog>。
        // 不桩的话 ShowAsync 返回 null，页面解引用 Result 时会 NRE。
        Mock.Setup(d => d.ShowAsync<ConfirmDangerDialog>(
                It.IsAny<string>(),
                It.IsAny<DialogParameters>(),
                It.IsAny<DialogOptions>()))
            .Returns((string title, DialogParameters parameters, DialogOptions _) =>
            {
                lock (MessageBoxes)
                {
                    MessageBoxes.Add((
                        title,
                        parameters.Get<string>("Message") ?? "",
                        parameters.Get<string>("Acknowledge") ?? ""));
                }

                var reference = new Mock<IDialogReference>();
                reference.SetupGet(r => r.Result).Returns(() => Task.FromResult<DialogResult?>(
                    MessageBoxResult == true ? DialogResult.Ok(true) : DialogResult.Cancel()));
                return Task.FromResult(reference.Object);
            });

        // 普通三选确认框（如“是否同时切换当前型号”）：页面用返回值区分“是/否/关闭”。
        Mock.Setup(d => d.ShowMessageBox(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<DialogOptions>()))
            .Returns((string title, string message, string yesText, string? noText, string? cancelText, DialogOptions? _) =>
            {
                lock (Prompts)
                {
                    Prompts.Add((title, message, yesText, noText));
                }

                return Task.FromResult(PromptResult);
            });

        Mock.Setup(d => d.ShowAsync<QualityIncidentUnsavedDialog>(
                It.IsAny<string>(),
                It.IsAny<DialogParameters>(),
                It.IsAny<DialogOptions>()))
            .Returns((string title, DialogParameters parameters, DialogOptions _) =>
            {
                lock (Shown)
                {
                    Shown.Add((title, parameters));
                }

                var reference = new Mock<IDialogReference>();
                reference.SetupGet(r => r.Result).Returns(() => Task.FromResult(DialogResult));
                return Task.FromResult(reference.Object);
            });

        Mock.Setup(d => d.ShowAsync<PlcReadTestDialog>(
                It.IsAny<string>(),
                It.IsAny<DialogParameters>(),
                It.IsAny<DialogOptions>()))
            .Returns((string title, DialogParameters parameters, DialogOptions _) =>
            {
                lock (Shown)
                {
                    Shown.Add((title, parameters));
                }

                var reference = new Mock<IDialogReference>();
                reference.SetupGet(r => r.Result).Returns(() => Task.FromResult(DialogResult));
                return Task.FromResult(reference.Object);
            });

        Mock.Setup(d => d.ShowAsync<PlcEditDialog>(
                It.IsAny<string>(),
                It.IsAny<DialogParameters>(),
                It.IsAny<DialogOptions>()))
            .Returns((string title, DialogParameters parameters, DialogOptions _) =>
            {
                lock (Shown)
                {
                    Shown.Add((title, parameters));
                }

                var reference = new Mock<IDialogReference>();
                reference.SetupGet(r => r.Result).Returns(() => Task.FromResult(DialogResult));
                return Task.FromResult(reference.Object);
            });

        // 点位编辑对话框：页面把它当"表单入口"，用例要断言下发过哪些参数、拿到结果后写了什么。
        Mock.Setup(d => d.ShowAsync<TagEditDialog>(
                It.IsAny<string>(),
                It.IsAny<DialogParameters>(),
                It.IsAny<DialogOptions>()))
            .Returns((string title, DialogParameters parameters, DialogOptions _) =>
            {
                lock (Shown)
                {
                    Shown.Add((title, parameters));
                }

                var reference = new Mock<IDialogReference>();
                reference.SetupGet(r => r.Result).Returns(() => Task.FromResult(DialogResult));
                return Task.FromResult(reference.Object);
            });

        Mock.Setup(d => d.ShowAsync<StationAlarmEditDialog>(
                It.IsAny<string>(),
                It.IsAny<DialogParameters>(),
                It.IsAny<DialogOptions>()))
            .Returns((string title, DialogParameters parameters, DialogOptions _) =>
            {
                lock (Shown)
                {
                    Shown.Add((title, parameters));
                }

                var reference = new Mock<IDialogReference>();
                reference.SetupGet(r => r.Result).Returns(() => Task.FromResult(DialogResult));
                return Task.FromResult(reference.Object);
            });

        Mock.Setup(d => d.ShowAsync<StationAlarmBatchDialog>(
                It.IsAny<string>(),
                It.IsAny<DialogParameters>(),
                It.IsAny<DialogOptions>()))
            .Returns((string title, DialogParameters parameters, DialogOptions _) =>
            {
                lock (Shown)
                {
                    Shown.Add((title, parameters));
                }

                var reference = new Mock<IDialogReference>();
                reference.SetupGet(r => r.Result).Returns(() => Task.FromResult(DialogResult));
                return Task.FromResult(reference.Object);
            });

        // 工单编辑对话框：页面把它当"表单入口"，用例断言默认值与提交后的写入。
        Mock.Setup(d => d.ShowAsync<WorkOrderEditDialog>(
                It.IsAny<string>(),
                It.IsAny<DialogParameters>(),
                It.IsAny<DialogOptions>()))
            .Returns((string title, DialogParameters parameters, DialogOptions _) =>
            {
                lock (Shown)
                {
                    Shown.Add((title, parameters));
                }

                var reference = new Mock<IDialogReference>();
                reference.SetupGet(r => r.Result).Returns(() => Task.FromResult(DialogResult));
                return Task.FromResult(reference.Object);
            });

        Mock.Setup(d => d.ShowAsync<WorkOrderSwitchReviewDialog>(
                It.IsAny<string>(),
                It.IsAny<DialogParameters>(),
                It.IsAny<DialogOptions>()))
            .Returns((string title, DialogParameters parameters, DialogOptions _) =>
            {
                lock (Shown)
                {
                    Shown.Add((title, parameters));
                }

                var reference = new Mock<IDialogReference>();
                reference.SetupGet(r => r.Result).Returns(() => Task.FromResult(DialogResult));
                return Task.FromResult(reference.Object);
            });

        Mock.Setup(d => d.ShowAsync<WorkOrderImportDialog>(
                It.IsAny<string>(),
                It.IsAny<DialogParameters>(),
                It.IsAny<DialogOptions>()))
            .Returns((string title, DialogParameters parameters, DialogOptions _) =>
            {
                lock (Shown)
                {
                    Shown.Add((title, parameters));
                }

                var reference = new Mock<IDialogReference>();
                reference.SetupGet(r => r.Result).Returns(() => Task.FromResult(DialogResult));
                return Task.FromResult(reference.Object);
            });

        Mock.Setup(d => d.ShowAsync<WorkOrderReconciliationDialog>(
                It.IsAny<string>(),
                It.IsAny<DialogParameters>(),
                It.IsAny<DialogOptions>()))
            .Returns((string title, DialogParameters parameters, DialogOptions _) =>
            {
                lock (Shown)
                {
                    Shown.Add((title, parameters));
                }

                var reference = new Mock<IDialogReference>();
                reference.SetupGet(r => r.Result).Returns(() => Task.FromResult(DialogResult));
                return Task.FromResult(reference.Object);
            });

        // 曲线编辑对话框：同上。
        Mock.Setup(d => d.ShowAsync<CurveEditDialog>(
                It.IsAny<string>(),
                It.IsAny<DialogParameters>(),
                It.IsAny<DialogOptions>()))
            .Returns((string title, DialogParameters parameters, DialogOptions _) =>
            {
                lock (Shown)
                {
                    Shown.Add((title, parameters));
                }

                var reference = new Mock<IDialogReference>();
                reference.SetupGet(r => r.Result).Returns(() => Task.FromResult(DialogResult));
                return Task.FromResult(reference.Object);
            });

        // 波形判据对话框：不桩的话 ShowAsync 返回 null，页面解引用 Result 时会 NRE。
        Mock.Setup(d => d.ShowAsync<CurveCriterionDialog>(
                It.IsAny<string>(),
                It.IsAny<DialogParameters>(),
                It.IsAny<DialogOptions>()))
            .Returns((string title, DialogParameters parameters, DialogOptions _) =>
            {
                lock (Shown)
                {
                    Shown.Add((title, parameters));
                }

                var reference = new Mock<IDialogReference>();
                reference.SetupGet(r => r.Result).Returns(() => Task.FromResult(DialogResult));
                return Task.FromResult(reference.Object);
            });

        // 保存前变更摘要：默认确认通过，既有用例点一次保存仍能直接落库；新用例可关掉确认或检查摘要参数。
        Mock.Setup(d => d.ShowAsync<ConfigSaveSummaryDialog>(
                It.IsAny<string>(),
                It.IsAny<DialogParameters>(),
                It.IsAny<DialogOptions>()))
            .Returns((string title, DialogParameters parameters, DialogOptions _) =>
            {
                lock (Summaries)
                {
                    Summaries.Add((title, parameters));
                }

                var reference = new Mock<IDialogReference>();
                reference.SetupGet(r => r.Result).Returns(() => Task.FromResult<DialogResult?>(
                    SummaryConfirmed ? DialogResult.Ok(true) : DialogResult.Cancel()));
                return Task.FromResult(reference.Object);
            });

        Mock.Setup(d => d.ShowAsync<RecipeEditDialog>(
                It.IsAny<string>(),
                It.IsAny<DialogParameters>(),
                It.IsAny<DialogOptions>()))
            .Returns((string title, DialogParameters parameters, DialogOptions _) =>
            {
                lock (Shown)
                {
                    Shown.Add((title, parameters));
                }

                var reference = new Mock<IDialogReference>();
                reference.SetupGet(r => r.Result).Returns(() => Task.FromResult(DialogResult));
                return Task.FromResult(reference.Object);
            });

        // 型号限值对话框：从点位编辑跳转定位时会自动打开，页面用例据此断言定位参数（型号、点位 Id）。
        Mock.Setup(d => d.ShowAsync<RecipeLimitDialog>(
                It.IsAny<string>(),
                It.IsAny<DialogParameters>(),
                It.IsAny<DialogOptions>()))
            .Returns((string title, DialogParameters parameters, DialogOptions _) =>
            {
                lock (Shown)
                {
                    Shown.Add((title, parameters));
                }

                var reference = new Mock<IDialogReference>();
                reference.SetupGet(r => r.Result).Returns(() => Task.FromResult(DialogResult));
                return Task.FromResult(reference.Object);
            });

        StubEngineeringDialog<StationCopyDialog>();
        StubEngineeringDialog<StationTemplateDialog>();
        StubEngineeringDialog<StationCompareDialog>();
        StubEngineeringDialog<StationPublishCheckDialog>();
        StubEngineeringDialog<StationRevisionDialog>();
        StubEngineeringDialog<TagBatchEditDialog>();
        StubEngineeringDialog<TagImportPreviewDialog>();
        StubEngineeringDialog<JointTrialReadDialog>();
        StubEngineeringDialog<StationAcquisitionStrategyDialog>();
        StubEngineeringDialog<AcquisitionCaptureDialog>();
    }

    private void StubEngineeringDialog<TDialog>() where TDialog : Microsoft.AspNetCore.Components.IComponent
    {
        Mock.Setup(d => d.ShowAsync<TDialog>(
                It.IsAny<string>(),
                It.IsAny<DialogParameters>(),
                It.IsAny<DialogOptions>()))
            .Returns((string title, DialogParameters parameters, DialogOptions _) =>
            {
                lock (Shown)
                {
                    Shown.Add((title, parameters));
                }

                var reference = new Mock<IDialogReference>();
                reference.SetupGet(r => r.Result).Returns(() => Task.FromResult(DialogResult));
                return Task.FromResult(reference.Object);
            });
    }
}

/// <summary>系统文件框替身：不弹真正的对话框，按用例给定的路径回填。</summary>
public sealed class FakeJsonFileDialog : IJsonFileDialog
{
    public string? Result { get; set; }

    public string? LastRequest { get; set; }

    public DataFileFormat LastFormat { get; set; }

    public Task<string?> PickAsync(string? currentPath, DataFileFormat format)
    {
        LastRequest = currentPath;
        LastFormat = format;
        return Task.FromResult(Result);
    }
}

/// <summary>
/// 工站试读替身。默认"可用"且返回空结果 —— 这样渲染工站配置页的测试只会多出一个按钮，
/// 不会被一条"为什么不能试读"的提示条影响既有断言。
/// </summary>
public sealed class FakeStationTrialReader : IStationTrialReader
{
    public string? Unavailable { get; set; }

    public StationTrialResult? Result { get; set; }

    public int CallCount { get; private set; }

    public string? UnavailableReason(int plcConnectionId) => Unavailable;

    public Task<StationTrialResult> ReadAsync(
        Station station,
        PlcConnection connection,
        CancellationToken cancellationToken = default)
    {
        CallCount++;
        return Task.FromResult(Result ?? Empty());
    }

    private static StationTrialResult Empty() => new(
        DateTime.Now,
        0,
        0,
        0,
        new StationTrialTrigger("", 0, null, false, null),
        null,
        null,
        [],
        [],
        null);
}

/// <summary>采集策略手动入口替身：记录调用并返回预设结果。</summary>
public sealed class FakeAcquisitionStrategyOperations : IAcquisitionStrategyOperations
{
    public AcquisitionCaptureOutcome ManualResult { get; set; } = new(true, "手动采集完成");
    public AcquisitionCaptureOutcome EventResult { get; set; } = new(true, "事件前后记录已保存");
    public int ManualCalls { get; private set; }
    public int EventCalls { get; private set; }

    public Task<AcquisitionCaptureOutcome> CaptureManualAsync(
        int stationId,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        ManualCalls++;
        return Task.FromResult(ManualResult);
    }

    public Task<AcquisitionCaptureOutcome> TriggerManualEventAsync(
        int stationId,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        EventCalls++;
        return Task.FromResult(EventResult);
    }
}

/// <summary>采集记录存档替身：内存保存，供工站页与数据记录对话框测试。</summary>
public sealed class FakeAcquisitionCaptureStore : IAcquisitionCaptureStore
{
    public List<AcquisitionCaptureRecord> Records { get; } = [];

    public Task SaveAsync(AcquisitionCaptureRecord capture, CancellationToken cancellationToken = default)
    {
        Records.RemoveAll(x => x.CaptureId == capture.CaptureId);
        Records.Add(capture);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<AcquisitionCaptureRecord>> ListAsync(
        int? stationId = null,
        int take = 50,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<AcquisitionCaptureRecord> result = Records
            .Where(x => stationId is null || x.StationId == stationId)
            .OrderByDescending(x => x.TriggeredAt)
            .Take(take)
            .ToList();
        return Task.FromResult(result);
    }

    public Task<AcquisitionCaptureRecord?> GetAsync(string captureId, CancellationToken cancellationToken = default)
        => Task.FromResult(Records.FirstOrDefault(x => x.CaptureId == captureId));
}

/// <summary>非生产工作闸门替身：默认放行，可设置原因模拟慢工站/积压期间的节流。</summary>
public sealed class FakeNonProductionWorkGate : INonProductionWorkGate
{
    public string? ThrottleReason { get; set; }

    public int CallCount { get; private set; }

    public bool IsThrottled(int plcConnectionId, NonProductionWorkKind kind, out string? reason)
    {
        CallCount++;
        reason = ThrottleReason;
        return ThrottleReason is not null;
    }
}

/// <summary>PLC 连接读取测试替身。页面测试只确认按钮把连接交出去，不真的连 PLC。</summary>
public sealed class FakePlcConnectionProbe : IPlcConnectionProbe
{
    public PlcProbeResult? Result { get; set; }

    /// <summary>按调用序号（从 1 开始）生成结果：模拟连续读取时的数值波动与偶发失败。</summary>
    public Func<int, PlcProbeResult>? ResultFactory { get; set; }

    public int CallCount { get; private set; }

    public string? LastAddress { get; private set; }

    public PlcConnectTestResult? ConnectResult { get; set; }

    public PlcBitProbeResult? BitResult { get; set; }

    public int ConnectCallCount { get; private set; }

    public int BitCallCount { get; private set; }

    public Task<PlcProbeResult> ReadAsync(
        PlcConnection connection,
        string? address,
        PlcDataType dataType,
        int stringLength,
        CancellationToken cancellationToken = default)
    {
        CallCount++;
        LastAddress = address;
        if (ResultFactory is { } factory)
        {
            return Task.FromResult(factory(CallCount));
        }

        return Task.FromResult(Result ?? new PlcProbeResult(
            DateTime.Now, 1, address?.Trim() ?? "", dataType, "0001", "1", false, null));
    }

    public Task<PlcBitProbeResult> ReadBitAsync(
        PlcConnection connection,
        string? address,
        CancellationToken cancellationToken = default)
    {
        BitCallCount++;
        LastAddress = address;
        return Task.FromResult(BitResult ?? new PlcBitProbeResult(
            DateTime.Now, 2, address?.Trim() ?? "", true, "True (1)", false, null));
    }

    public Task<PlcConnectTestResult> TestConnectionAsync(
        PlcConnection connection,
        CancellationToken cancellationToken = default)
    {
        ConnectCallCount++;
        return Task.FromResult(ConnectResult ?? new PlcConnectTestResult(DateTime.Now, 1, false, null));
    }
}
