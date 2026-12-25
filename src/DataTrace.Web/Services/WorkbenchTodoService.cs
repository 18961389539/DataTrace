using DataTrace.Application.Alarms;
using DataTrace.Application.Assets;
using DataTrace.Application.Configuration;
using DataTrace.Application.Diagnostics;
using DataTrace.Application.Mes;
using DataTrace.Application.Quality;
using DataTrace.Application.Realtime;
using DataTrace.Application.Runtime;
using DataTrace.Application.Traceability;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Globalization;

namespace DataTrace.Web.Services;

/// <summary>工作台待办中的一条任务：数量与快捷操作均来自实时业务数据。</summary>
public sealed record WorkbenchTodoItem(
    string Key,
    string Title,
    int Count,
    string ActionLabel,
    string Href,
    string Description = "");

/// <summary>角色工作台待办报告。Items 始终包含该角色的全部待办行（数量可为 0）。</summary>
public sealed record WorkbenchTodoReport(
    string Role,
    string Title,
    string Subtitle,
    IReadOnlyList<WorkbenchTodoItem> Items,
    IReadOnlyList<string> Notes,
    DateTime GeneratedAt)
{
    public int TotalCount => Items.Sum(item => item.Count);

    public int ActionableCount => Items.Count(item => item.Count > 0);
}

/// <summary>
/// 工作台待办中心：按登录用户角色汇总实时业务数据，告诉用户今天需要处理什么。
/// 各数据源按需解析，单个数据源未注册或暂时失败时只返回 0 并记录提示，不影响其它待办。
/// </summary>
public sealed class WorkbenchTodoService
{
    private readonly IServiceProvider _services;

    public WorkbenchTodoService(IServiceProvider services)
        => _services = services ?? throw new ArgumentNullException(nameof(services));

    public async Task<WorkbenchTodoReport> BuildAsync(
        string role,
        string? userName = null,
        DateTime? now = null,
        CancellationToken cancellationToken = default)
    {
        var current = now ?? DateTime.Now;
        var notes = new List<string>();
        return role switch
        {
            AppRoles.Operator => await BuildOperatorAsync(userName, current, notes, cancellationToken).ConfigureAwait(false),
            AppRoles.Engineer => await BuildEngineerAsync(userName, current, notes, cancellationToken).ConfigureAwait(false),
            AppRoles.QualityEngineer => await BuildQualityAsync(userName, current, notes, cancellationToken).ConfigureAwait(false),
            AppRoles.Administrator => await BuildAdminAsync(userName, current, notes, cancellationToken).ConfigureAwait(false),
            _ => new WorkbenchTodoReport(
                AppRoles.Viewer,
                "今日待办",
                "只读角色没有需要处理的工作任务；可从下方常用入口查看看板、数据与报表。",
                [],
                notes,
                current)
        };
    }

    private async Task<WorkbenchTodoReport> BuildOperatorAsync(
        string? userName, DateTime now, List<string> notes, CancellationToken ct)
    {
        var items = new List<WorkbenchTodoItem>();

        var alarms = Resolve<IAlarmIncidents>();
        var attention = alarms is null
            ? []
            : await SafeAsync(() => alarms.ListAttentionAsync(ct), [], notes, "报警", ct).ConfigureAwait(false);
        var needsOwner = attention.Where(item => item.NeedsOwner).ToList();
        items.Add(new WorkbenchTodoItem(
            "alarms-to-take", "待接手报警", needsOwner.Count, "立即处理", "/alarms?group=NeedsOwner",
            needsOwner.Count == 0
                ? "当前没有等待接手的报警"
                : $"最高优先级：{needsOwner.OrderByDescending(item => item.Severity).First().Message}"));

        var trace = Resolve<IProductTraceabilityService>();
        var pendingRetest = trace is null
            ? []
            : await SafeAsync(() => trace.ListPendingRetestAsync(ct), [], notes, "复测", ct).ConfigureAwait(false);
        items.Add(new WorkbenchTodoItem(
            "retest-pending", "待复测产品", pendingRetest.Count, "查看产品", "/query?judge=Ng",
            pendingRetest.Count == 0
                ? "暂无待复测产品"
                : $"待复测/返工结论待定：{Summarize(pendingRetest.Select(item => item.ProductSerialNo))}"));

        var config = Resolve<IConfigRepository>();
        var orders = config is null
            ? []
            : await SafeAsync(() => config.GetWorkOrdersAsync(ct), [], notes, "工单", ct).ConfigureAwait(false);
        var currentOrder = orders.FirstOrDefault(order => order.IsCurrent && order.Status is WorkOrderStatus.InProgress or WorkOrderStatus.Pending)
                           ?? orders.FirstOrDefault(order => order.IsCurrent);
        WorkOrderProgress? progress = null;
        if (currentOrder is not null && config is not null)
        {
            progress = await SafeAsyncNullable(() => config.GetWorkOrderProgressAsync(currentOrder, ct), notes, "工单进度", ct).ConfigureAwait(false);
        }

        var planned = currentOrder?.PlannedQuantity ?? progress?.PlannedQuantity ?? 0;
        var completed = progress?.Completed ?? 0;
        items.Add(new WorkbenchTodoItem(
            "workorder-unfinished", "当前工单未完成", Math.Max(0, planned - completed), "查看进度", "/config/workorders",
            currentOrder is null
                ? "当前没有进行中的工单"
                : $"当前工单 {currentOrder.Code}：已完成 {completed} / 计划 {(planned > 0 ? planned.ToString() : "未下达")}"));

        var (incidents, workbench) = await LoadQualitySnapshotAsync(userName, now, notes, ct).ConfigureAwait(false);
        var pendingConfirm = workbench?.Counts.PendingReview ?? incidents.Count(item => item.Status == QualityIncidentStatus.PendingReview);
        items.Add(new WorkbenchTodoItem(
            "incidents-confirm", "待确认异常", pendingConfirm, "查看详情", "/quality/incidents?queue=review",
            pendingConfirm == 0 ? "暂无待确认质量异常" : $"{pendingConfirm} 条质量异常等待确认/复核"));

        return new WorkbenchTodoReport(
            AppRoles.Operator,
            "今日待办",
            "按实时报警、复测、工单与质量异常数据汇总，直接处理与你相关的现场任务。",
            items, notes, now);
    }

    private async Task<WorkbenchTodoReport> BuildEngineerAsync(
        string? userName, DateTime now, List<string> notes, CancellationToken ct)
    {
        var items = new List<WorkbenchTodoItem>();
        var config = Resolve<IConfigRepository>();
        var runtime = Resolve<IRuntimeStatusHub>();

        var snapshot = config is null
            ? null
            : await SafeAsyncNullable(() => config.GetSnapshotAsync(ct), notes, "配置", ct).ConfigureAwait(false);
        var comm = EvaluateCommunicationFaults(runtime, snapshot);
        items.Add(new WorkbenchTodoItem(
            "comm-fault-stations", "通信异常工站", comm.Count, "进入诊断", "/diagnostics#diag-plc",
            comm.Count == 0 ? "暂无通信异常工站" : $"通信异常：{Summarize(comm.Labels)}"));

        var diagnosis = Resolve<ITagQualityDiagnosisService>();
        var diagnosisReport = diagnosis?.Current ?? TagQualityDiagnosisReport.Empty;
        var actionable = diagnosisReport.Actionable;
        items.Add(new WorkbenchTodoItem(
            "data-anomaly-tags", "数据异常点位", actionable.Count, "联合试读", "/diagnostics/tag-quality",
            actionable.Count == 0
                ? diagnosisReport.GeneratedAt > DateTime.MinValue ? "当前未发现可处置的数据异常点位" : "尚未产生点位诊断结果"
                : $"待处置点位：{Summarize(actionable.Select(item => $"{item.StationCode}/{item.TagName}").Distinct())}"));

        var drafts = Resolve<IConfigDraftStore>();
        var draftKeys = drafts is null
            ? []
            : await SafeAsync(() => drafts.ListKeysAsync("", ct), [], notes, "配置草稿", ct).ConfigureAwait(false);
        items.Add(new WorkbenchTodoItem(
            "config-drafts", "未完成配置草稿", draftKeys.Count, "继续编辑", "/config/stations",
            draftKeys.Count == 0 ? "没有未完成的配置草稿" : $"草稿：{Summarize(draftKeys)}"));

        var mes = Resolve<IMesReconciliationService>();
        var mesReport = mes is null
            ? null
            : await SafeAsyncNullable(() => mes.BuildAsync(null, ct), notes, "MES 对账", ct).ConfigureAwait(false);
        var mesFailures = CountMesFailures(mesReport);
        items.Add(new WorkbenchTodoItem(
            "mes-upload-failures", "MES 上传失败", mesFailures, "进入对账", "/mes-reconciliation",
            mesFailures == 0 ? "暂无 MES 上传失败" : $"{mesFailures} 条 MES 出站记录失败/待人工核对"));

        var trace = Resolve<IProductTraceabilityService>();
        var equipment = trace is null
            ? []
            : await SafeAsync(() => trace.ListEquipmentAsync(null, ct), [], notes, "测试设备", ct).ConfigureAwait(false);
        var dueEquipment = EvaluateDueEquipment(equipment, now);
        items.Add(new WorkbenchTodoItem(
            "equipment-calibration-due", "即将到期的测试设备校准", dueEquipment.Count, "查看设备", "/trace",
            dueEquipment.Count == 0
                ? "暂无即将到期或已过期的测试设备"
                : $"需关注：{Summarize(dueEquipment.Select(item => item.Label))}"));

        var assetService = Resolve<IAssetManagementService>();
        var assetReminders = assetService is null
            ? []
            : await SafeAsync(() => assetService.ListDueRemindersAsync(now, ct), [], notes, "设备维保", ct).ConfigureAwait(false);
        items.Add(new WorkbenchTodoItem(
            "asset-maintenance-due", "待处理设备保养/点检/校准", assetReminders.Count, "前往维保", "/assets",
            assetReminders.Count == 0
                ? "暂无临期或超期的设备维保与校准任务"
                : $"需处理：{Summarize(assetReminders.Select(r => $"{r.AssetCode}({r.Kind})"))}"));

        var reviews = config is null
            ? []
            : await SafeAsync(() => config.GetPendingConfigurationReviewsAsync(ct), [], notes, "配置审核", ct).ConfigureAwait(false);
        var pendingReviews = (reviews ?? []).Where(item => item is not null && item.Decision == ConfigurationReviewDecision.Pending).ToList();
        items.Add(new WorkbenchTodoItem(
            "config-reviews-pending", "待审核配置", pendingReviews.Count, "查看差异", "/config/settings#versions",
            pendingReviews.Count == 0
                ? "暂无待审核配置"
                : $"等待审核：{Summarize(pendingReviews.Select(item => $"草稿 #{item.DraftId}（{item.SubmittedBy}）"))}"));

        return new WorkbenchTodoReport(
            AppRoles.Engineer,
            "今日待办",
            "汇总通信、点位数据质量、配置草稿、MES 出站、设备校准与待审核配置，优先处理影响生产可靠性的任务。",
            items, notes, now);
    }

    private async Task<WorkbenchTodoReport> BuildQualityAsync(
        string? userName, DateTime now, List<string> notes, CancellationToken ct)
    {
        var items = new List<WorkbenchTodoItem>();
        var (incidents, workbench) = await LoadQualitySnapshotAsync(userName, now, notes, ct).ConfigureAwait(false);
        var runtime = Resolve<IRuntimeStatusHub>();
        var threshold = SystemDefaults.ConsecutiveNgAlarmCount;

        var todayItems = incidents.Where(item => item.CreatedAt.Date == now.Date).ToList();
        items.Add(new WorkbenchTodoItem(
            "quality-new-today", "今日新增质量异常", todayItems.Count, "查看异常", "/quality/incidents",
            todayItems.Count == 0 ? "今日暂无新增质量异常" : $"今日新增 {todayItems.Count} 条：{Summarize(todayItems.Select(i => i.IncidentNumber))}"));

        var ngStations = (runtime?.NgStreaks ?? [])
            .Where(item => item.Kind == StationStreakKind.Quality && item.Count >= threshold)
            .GroupBy(item => item.StationId > 0 ? $"#{item.StationId}" : item.StationCode, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(item => item.Count).First())
            .ToList();
        items.Add(new WorkbenchTodoItem(
            "quality-consecutive-ng", "连续不良工站", ngStations.Count, "查看工站", "/alarms?kind=ConsecutiveNg",
            ngStations.Count == 0
                ? "暂无连续不良工站"
                : $"连续不良：{Summarize(ngStations.Select(item => $"{item.StationCode}（连续 {item.Count} 件）"))}"));

        var driftPoints = new Dictionary<(int StationId, int TagId), string>();
        foreach (var drift in runtime?.DriftNotices ?? [])
        {
            driftPoints[(drift.StationId, drift.TagId)] = $"{drift.StationCode}/{drift.TagName}（{drift.Detail}）";
        }

        foreach (var warning in (runtime?.WarningStreaks ?? []).Where(item => item.Count >= threshold))
        {
            driftPoints.TryAdd((warning.StationId, warning.TagId), $"{warning.StationCode}/{warning.TagName}（连续 {warning.Count} 件预警）");
        }

        items.Add(new WorkbenchTodoItem(
            "quality-capability-decline", "过程能力下降点位", driftPoints.Count, "查看点位", "/diagnostics/tag-quality",
            driftPoints.Count == 0 ? "暂无过程能力下降/控制图漂移点位" : $"需关注：{Summarize(driftPoints.Values)}"));

        var awaitingVerification = incidents.Where(item => item.WorkflowStep == QualityWorkflowStep.EffectivenessVerification).ToList();
        items.Add(new WorkbenchTodoItem(
            "quality-actions-to-verify", "待验证纠正措施", awaitingVerification.Count, "验证措施", "/quality/incidents",
            awaitingVerification.Count == 0
                ? "暂无待验证纠正措施"
                : $"待效果验证：{Summarize(awaitingVerification.Select(item => $"{item.IncidentNumber} {item.Title}"))}"));

        var trace = Resolve<IProductTraceabilityService>();
        var suspectBatches = trace is null
            ? []
            : await SafeAsync(() => trace.ListSuspectComponentBatchesAsync(ct), [], notes, "零部件批次", ct).ConfigureAwait(false);
        items.Add(new WorkbenchTodoItem(
            "quality-abnormal-batches", "异常零部件批次", suspectBatches.Count, "查看批次", "/trace",
            suspectBatches.Count == 0 ? "暂无涉及待复测/返工产品的异常零部件批次" : $"涉及批次：{Summarize(suspectBatches)}"));

        var repeated = workbench?.Counts.Duplicate ?? 0;
        items.Add(new WorkbenchTodoItem(
            "quality-recurrence", "同类问题复发提醒", repeated, "查看复发", "/quality/incidents?queue=duplicate",
            repeated == 0 ? "近 30 天暂无同类问题重复发生" : $"{repeated} 条质量异常与历史问题重复发生/高频复发"));

        return new WorkbenchTodoReport(
            AppRoles.QualityEngineer,
            "今日待办",
            "聚焦今日新增异常、连续不良、过程能力下降、纠正措施验证、异常批次与同类问题复发。",
            items, notes, now);
    }

    private async Task<WorkbenchTodoReport> BuildAdminAsync(
        string? userName, DateTime now, List<string> notes, CancellationToken ct)
    {
        var items = new List<WorkbenchTodoItem>();
        var config = Resolve<IConfigRepository>();
        var runtime = Resolve<IRuntimeStatusHub>();

        var alarms = Resolve<IAlarmIncidents>();
        var attention = alarms is null
            ? []
            : await SafeAsync(() => alarms.ListAttentionAsync(ct), [], notes, "报警", ct).ConfigureAwait(false);
        items.Add(new WorkbenchTodoItem(
            "alarms-to-take", "待接手报警", attention.Count(item => item.NeedsOwner), "立即处理", "/alarms?group=NeedsOwner",
            "需要立即接手处置的当前报警"));

        var reviews = config is null
            ? []
            : await SafeAsync(() => config.GetPendingConfigurationReviewsAsync(ct), [], notes, "配置审核", ct).ConfigureAwait(false);
        items.Add(new WorkbenchTodoItem(
            "config-reviews-pending", "待审核配置",
            (reviews ?? []).Count(item => item is not null && item.Decision == ConfigurationReviewDecision.Pending),
            "查看差异", "/config/settings#versions", "配置双人审核队列中等待管理员审核的草稿"));

        var drafts = Resolve<IConfigDraftStore>();
        var draftKeys = drafts is null
            ? []
            : await SafeAsync(() => drafts.ListKeysAsync("", ct), [], notes, "配置草稿", ct).ConfigureAwait(false);
        items.Add(new WorkbenchTodoItem(
            "config-drafts", "未完成配置草稿", draftKeys.Count, "继续编辑", "/config/stations", "本机保存但尚未发布的配置草稿"));

        var mes = Resolve<IMesReconciliationService>();
        var mesReport = mes is null
            ? null
            : await SafeAsyncNullable(() => mes.BuildAsync(null, ct), notes, "MES 对账", ct).ConfigureAwait(false);
        items.Add(new WorkbenchTodoItem(
            "mes-upload-failures", "MES 上传失败", CountMesFailures(mesReport), "进入对账", "/mes-reconciliation", "MES 出站失败与待人工核对记录"));

        var snapshot = config is null
            ? null
            : await SafeAsyncNullable(() => config.GetSnapshotAsync(ct), notes, "配置", ct).ConfigureAwait(false);
        var comm = EvaluateCommunicationFaults(runtime, snapshot);
        items.Add(new WorkbenchTodoItem(
            "comm-fault-stations", "通信异常工站", comm.Count, "进入诊断", "/diagnostics#diag-plc",
            comm.Count == 0 ? "暂无通信异常工站" : $"通信异常：{Summarize(comm.Labels)}"));

        var (incidents, _) = await LoadQualitySnapshotAsync(userName, now, notes, ct).ConfigureAwait(false);
        var todayNew = incidents.Count(item => item.CreatedAt.Date == now.Date);
        items.Add(new WorkbenchTodoItem(
            "quality-new-today", "今日新增质量异常", todayNew, "查看异常", "/quality/incidents",
            todayNew == 0 ? "今日暂无新增质量异常" : $"今日新增 {todayNew} 条质量异常"));

        return new WorkbenchTodoReport(
            AppRoles.Administrator,
            "今日待办",
            "汇总配置审核、报警、MES 对账、通信异常与质量异常，帮助你快速分派和决策。",
            items, notes, now);
    }

    private async Task<(IReadOnlyList<QualityIncidentListItem> Items, QualityIncidentWorkbenchResult? Workbench)> LoadQualitySnapshotAsync(
        string? userName, DateTime now, List<string> notes, CancellationToken ct)
    {
        var incidentsService = Resolve<IQualityIncidentService>();
        if (incidentsService is null)
        {
            return ([], null);
        }

        var list = await SafeAsyncNullable(
            () => incidentsService.ListAsync(new QualityIncidentQuery { Skip = 0, Take = 500 }, ct),
            notes, "质量异常", ct).ConfigureAwait(false);
        var workbench = await SafeAsyncNullable(
            () => incidentsService.GetWorkbenchAsync(
                new QualityIncidentWorkbenchQuery { Viewer = userName, Now = now, Take = 1 }, ct),
            notes, "质量异常工作台", ct).ConfigureAwait(false);
        return ((IReadOnlyList<QualityIncidentListItem>)(list?.Items ?? []), workbench);
    }

    private static int CountMesFailures(MesReconciliationReport? report)
    {
        if (report is null)
        {
            return 0;
        }

        var failedKinds = report.Differences.Count(item => item.Kind is
            MesReconciliationDifferenceKind.DeadLetter
            or MesReconciliationDifferenceKind.RetryWaiting
            or MesReconciliationDifferenceKind.BusinessRejected
            or MesReconciliationDifferenceKind.ManualReview);
        if (failedKinds > 0)
        {
            return failedKinds;
        }

        // 某些统计快照只有汇总行；回退到汇总中的拒收 + 死信数量，避免把失败显示成 0。
        return report.Summary.Sum(row => Math.Max(0, row.DeadLetter) + Math.Max(0, row.Rejected));
    }

    private static (int Count, IReadOnlyList<string> Labels) EvaluateCommunicationFaults(
        IRuntimeStatusHub? runtime, AppConfigurationSnapshot? snapshot)
    {
        if (runtime is null)
        {
            return (0, []);
        }

        var labels = new List<string>();
        var stationKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var station in runtime.Stations.Where(item => item.State == StationRuntimeState.Fault))
        {
            var key = station.StationId > 0 ? $"#{station.StationId}" : station.StationCode;
            if (stationKeys.Add(key))
            {
                labels.Add(string.IsNullOrWhiteSpace(station.StationCode) ? $"工站 {key}" : station.StationCode);
            }
        }

        var badPlcs = runtime.Plcs
            .Where(item => item.State == PlcConnectionState.Disconnected || (!item.Connected && item.FailureStreak > 0))
            .ToList();
        foreach (var plc in badPlcs)
        {
            var affected = (snapshot?.Stations ?? [])
                .Where(station => station.PlcConnectionId == plc.PlcConnectionId)
                .ToList();
            if (affected.Count == 0)
            {
                var key = $"plc:{plc.PlcConnectionId}";
                if (stationKeys.Add(key))
                {
                    labels.Add(string.IsNullOrWhiteSpace(plc.Name) ? $"PLC {plc.PlcConnectionId}" : plc.Name);
                }

                continue;
            }

            foreach (var station in affected)
            {
                var key = station.Id > 0 ? $"#{station.Id}" : $"code:{station.Code}";
                if (stationKeys.Add(key))
                {
                    labels.Add(string.IsNullOrWhiteSpace(station.Code) ? station.Name : station.Code);
                }
            }
        }

        return (labels.Count, labels);
    }

    private static List<(string Label, int? Days)> EvaluateDueEquipment(IReadOnlyList<TestEquipment> equipment, DateTime now)
    {
        var result = new List<(string Label, int? Days)>();
        foreach (var item in equipment.Where(item => item.Enabled))
        {
            var (status, days) = ProductTraceAnalyzer.EvaluateCalibration(item, now);
            if (status is EquipmentCalibrationStatus.ExpiringSoon or EquipmentCalibrationStatus.Expired)
            {
                var label = string.IsNullOrWhiteSpace(item.Code) ? item.Name : item.Code;
                var due = days is null ? "到期日未知" : days < 0 ? $"已过期 {-days} 天" : days == 0 ? "今日到期" : $"{days} 天后到期";
                result.Add(($"{label}（{due}）", days));
            }
        }

        return result.OrderBy(item => item.Days ?? int.MaxValue).ToList();
    }

    private T? Resolve<T>() where T : class => _services.GetService(typeof(T)) as T;

    private static async Task<T> SafeAsync<T>(
        Func<Task<T>> action,
        T fallback,
        List<string> notes,
        string label,
        CancellationToken ct)
    {
        try
        {
            var result = await action().ConfigureAwait(false);
            return result ?? fallback;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            notes.Add($"{label}数据暂时无法读取，对应待办数量暂按 0 展示。");
            return fallback;
        }
    }

    private static async Task<T?> SafeAsyncNullable<T>(
        Func<Task<T>> action,
        List<string> notes,
        string label,
        CancellationToken ct) where T : class
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            notes.Add($"{label}数据暂时无法读取，对应待办数量暂按 0 展示。");
            return null;
        }
    }

    private static string Summarize(IEnumerable<string> values, int take = 3)
    {
        var list = values.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct().Take(take + 1).ToList();
        if (list.Count == 0)
        {
            return "—";
        }

        return list.Count <= take ? string.Join("、", list) : $"{string.Join("、", list.Take(take))} 等 {list.Count} 项";
    }

    private static string SummarizeSerials(IEnumerable<string> values, int take = 3)
        => Summarize(values, take);
}
