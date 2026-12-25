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

/// <summary>工作台待办优先级。</summary>
public enum WorkbenchTodoPriority
{
    Urgent = 0,
    Normal = 1,
    Info = 2
}

/// <summary>工作台待办中的一条任务：数量与快捷操作均来自实时业务数据。</summary>
public sealed record WorkbenchTodoItem(
    string Key,
    string Title,
    int Count,
    string ActionLabel,
    string Href,
    string Description = "",
    WorkbenchTodoPriority Priority = WorkbenchTodoPriority.Normal,
    bool IsQuantityMetric = false,
    bool IsDegraded = false);

/// <summary>角色工作台待办报告。Items 始终包含该角色的全部待办行（数量可为 0）。</summary>
public sealed record WorkbenchTodoReport(
    string Role,
    string Title,
    string Subtitle,
    IReadOnlyList<WorkbenchTodoItem> Items,
    IReadOnlyList<string> Notes,
    DateTime GeneratedAt)
{
    /// <summary>事件/单据型待办总条数（排除工单剩余件数等产量型指标，避免大数量淹没高危报警）。</summary>
    public int TotalCount => Items.Where(item => !item.IsQuantityMetric).Sum(item => item.Count);

    public int ActionableCount => Items.Count(item => item.Count > 0);

    public int UrgentActionableCount => Items.Count(item => item.Count > 0 && item.Priority == WorkbenchTodoPriority.Urgent);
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
        var (attention, alarmDegraded) = alarms is null
            ? ((IReadOnlyList<AlarmIncidentDraft>)[], false)
            : await SafeWithStatusAsync(() => alarms.ListAttentionAsync(ct), (IReadOnlyList<AlarmIncidentDraft>)[], notes, "报警", ct).ConfigureAwait(false);
        var needsOwner = attention.Where(item => item.NeedsOwner).ToList();
        items.Add(new WorkbenchTodoItem(
            "alarms-to-take", "待接手报警", needsOwner.Count, "立即处理", "/alarms?group=NeedsOwner",
            alarmDegraded
                ? "报警数据暂时无法读取，数量暂按 0 展示"
                : needsOwner.Count == 0
                    ? "当前没有等待接手的报警"
                    : $"最高优先级：{needsOwner.OrderByDescending(item => item.Severity).First().Message}",
            WorkbenchTodoPriority.Urgent,
            IsDegraded: alarmDegraded));

        var trace = Resolve<IProductTraceabilityService>();
        var (pendingRetest, retestDegraded) = trace is null
            ? ((IReadOnlyList<ProductReworkRecord>)[], false)
            : await SafeWithStatusAsync(() => trace.ListPendingRetestAsync(ct), (IReadOnlyList<ProductReworkRecord>)[], notes, "复测", ct).ConfigureAwait(false);
        items.Add(new WorkbenchTodoItem(
            "retest-pending", "待复测产品", pendingRetest.Count, "查看产品", "/query?judge=Ng",
            retestDegraded
                ? "复测数据暂时无法读取，数量暂按 0 展示"
                : pendingRetest.Count == 0
                    ? "暂无待复测产品"
                    : $"待复测/返工结论待定：{Summarize(pendingRetest.Select(item => item.ProductSerialNo))}",
            WorkbenchTodoPriority.Normal,
            IsDegraded: retestDegraded));

        var config = Resolve<IConfigRepository>();
        var (orders, orderDegraded) = config is null
            ? ((IReadOnlyList<WorkOrder>)[], false)
            : await SafeWithStatusAsync(() => config.GetWorkOrdersAsync(ct), (IReadOnlyList<WorkOrder>)[], notes, "工单", ct).ConfigureAwait(false);
        var currentOrder = orders.FirstOrDefault(order => order.IsCurrent && order.Status is WorkOrderStatus.InProgress or WorkOrderStatus.Pending)
                           ?? orders.FirstOrDefault(order => order.IsCurrent);
        WorkOrderProgress? progress = null;
        var progressDegraded = false;
        if (currentOrder is not null && config is not null)
        {
            (progress, progressDegraded) = await SafeNullableWithStatusAsync(() => config.GetWorkOrderProgressAsync(currentOrder, ct), notes, "工单进度", ct).ConfigureAwait(false);
        }

        var planned = currentOrder?.PlannedQuantity ?? progress?.PlannedQuantity ?? 0;
        var completed = progress?.Completed ?? 0;
        var workorderDegraded = orderDegraded || progressDegraded;
        items.Add(new WorkbenchTodoItem(
            "workorder-unfinished", "当前工单未完成（件）", Math.Max(0, planned - completed), "查看进度", "/config/workorders",
            workorderDegraded
                ? "工单数据暂时无法读取，数量暂按 0 展示"
                : currentOrder is null
                    ? "当前没有进行中的工单"
                    : $"当前工单 {currentOrder.Code}：已完成 {completed} / 计划 {(planned > 0 ? planned.ToString() : "未下达")}",
            WorkbenchTodoPriority.Info,
            IsQuantityMetric: true,
            IsDegraded: workorderDegraded));

        var (workbench, qualityDegraded) = await LoadQualitySnapshotAsync(userName, now, notes, ct).ConfigureAwait(false);
        var pendingConfirm = workbench?.Counts.PendingReview ?? 0;
        items.Add(new WorkbenchTodoItem(
            "incidents-confirm", "待确认异常", pendingConfirm, "查看详情", "/quality/incidents?queue=review",
            qualityDegraded
                ? "质量异常数据暂时无法读取，数量暂按 0 展示"
                : pendingConfirm == 0 ? "暂无待确认质量异常" : $"{pendingConfirm} 条质量异常等待确认/复核",
            WorkbenchTodoPriority.Normal,
            IsDegraded: qualityDegraded));

        return new WorkbenchTodoReport(
            AppRoles.Operator,
            "今日待办",
            "按实时报警、复测、工单与质量异常数据汇总，直接处理与你相关的现场任务。",
            OrderItems(items), notes, now);
    }

    private async Task<WorkbenchTodoReport> BuildEngineerAsync(
        string? userName, DateTime now, List<string> notes, CancellationToken ct)
    {
        var items = new List<WorkbenchTodoItem>();
        var config = Resolve<IConfigRepository>();
        var runtime = Resolve<IRuntimeStatusHub>();

        var (snapshot, configDegraded) = config is null
            ? ((AppConfigurationSnapshot?)null, false)
            : await SafeNullableWithStatusAsync(() => config.GetSnapshotAsync(ct), notes, "配置", ct).ConfigureAwait(false);
        var comm = EvaluateCommunicationFaults(runtime, snapshot);
        items.Add(new WorkbenchTodoItem(
            "comm-fault-stations", "通信异常工站", comm.Count, "进入诊断", "/diagnostics#diag-plc",
            comm.Count == 0
                ? (configDegraded ? "配置快照读取失败，仅基于实时状态评估" : "暂无通信异常工站")
                : $"通信异常：{Summarize(comm.Labels)}",
            WorkbenchTodoPriority.Urgent,
            IsDegraded: configDegraded && comm.Count == 0));

        var diagnosis = Resolve<ITagQualityDiagnosisService>();
        var diagnosisReport = diagnosis?.Current ?? TagQualityDiagnosisReport.Empty;
        var actionable = diagnosisReport.Actionable;
        items.Add(new WorkbenchTodoItem(
            "data-anomaly-tags", "数据异常点位", actionable.Count, "联合试读", "/diagnostics/tag-quality",
            actionable.Count == 0
                ? diagnosisReport.GeneratedAt > DateTime.MinValue ? "当前未发现可处置的数据异常点位" : "尚未产生点位诊断结果"
                : $"待处置点位：{Summarize(actionable.Select(item => $"{item.StationCode}/{item.TagName}").Distinct())}",
            WorkbenchTodoPriority.Normal));

        var drafts = Resolve<IConfigDraftStore>();
        var (draftKeys, draftDegraded) = drafts is null
            ? ((IReadOnlyList<string>)[], false)
            : await SafeWithStatusAsync(() => drafts.ListKeysAsync("", ct), (IReadOnlyList<string>)[], notes, "配置草稿", ct).ConfigureAwait(false);
        items.Add(new WorkbenchTodoItem(
            "config-drafts", "未完成配置草稿", draftKeys.Count, "继续编辑", "/config/stations",
            draftDegraded
                ? "配置草稿暂时无法读取，数量暂按 0 展示"
                : draftKeys.Count == 0 ? "没有未完成的配置草稿" : $"草稿：{Summarize(draftKeys)}",
            WorkbenchTodoPriority.Info,
            IsDegraded: draftDegraded));

        var mes = Resolve<IMesReconciliationService>();
        var (mesReport, mesDegraded) = mes is null
            ? ((MesReconciliationReport?)null, false)
            : await SafeNullableWithStatusAsync(() => mes.BuildAsync(null, ct), notes, "MES 对账", ct).ConfigureAwait(false);
        var mesFailures = CountMesFailures(mesReport);
        items.Add(new WorkbenchTodoItem(
            "mes-upload-failures", "MES 上传失败", mesFailures, "进入对账", "/mes-reconciliation",
            mesDegraded
                ? "MES 对账数据暂时无法读取，数量暂按 0 展示"
                : mesFailures == 0 ? "暂无 MES 上传失败" : $"{mesFailures} 条 MES 出站记录失败/待人工核对",
            WorkbenchTodoPriority.Urgent,
            IsDegraded: mesDegraded));

        var trace = Resolve<IProductTraceabilityService>();
        var (equipment, equipmentDegraded) = trace is null
            ? ((IReadOnlyList<TestEquipment>)[], false)
            : await SafeWithStatusAsync(() => trace.ListEquipmentAsync(null, ct), (IReadOnlyList<TestEquipment>)[], notes, "测试设备", ct).ConfigureAwait(false);
        var dueEquipment = EvaluateDueEquipment(equipment, now);
        items.Add(new WorkbenchTodoItem(
            "equipment-calibration-due", "即将到期的测试设备校准", dueEquipment.Count, "查看设备", "/trace",
            equipmentDegraded
                ? "测试设备数据暂时无法读取，数量暂按 0 展示"
                : dueEquipment.Count == 0
                    ? "暂无即将到期或已过期的测试设备"
                    : $"需关注：{Summarize(dueEquipment.Select(item => item.Label))}",
            WorkbenchTodoPriority.Normal,
            IsDegraded: equipmentDegraded));

        var assetService = Resolve<IAssetManagementService>();
        var (assetReminders, assetDegraded) = assetService is null
            ? ((IReadOnlyList<AssetReminderItem>)[], false)
            : await SafeWithStatusAsync(() => assetService.ListDueRemindersAsync(now, ct), (IReadOnlyList<AssetReminderItem>)[], notes, "设备维保", ct).ConfigureAwait(false);
        items.Add(new WorkbenchTodoItem(
            "asset-maintenance-due", "待处理设备保养/点检/校准", assetReminders.Count, "前往维保", "/assets",
            assetDegraded
                ? "设备维保数据暂时无法读取，数量暂按 0 展示"
                : assetReminders.Count == 0
                    ? "暂无临期或超期的设备维保与校准任务"
                    : $"需处理：{Summarize(assetReminders.Select(r => $"{r.AssetCode}({r.Kind})"))}",
            WorkbenchTodoPriority.Normal,
            IsDegraded: assetDegraded));

        var (reviews, reviewDegraded) = config is null
            ? ((IReadOnlyList<ConfigurationReviewRecord>)[], false)
            : await SafeWithStatusAsync(() => config.GetPendingConfigurationReviewsAsync(ct), (IReadOnlyList<ConfigurationReviewRecord>)[], notes, "配置审核", ct).ConfigureAwait(false);
        var pendingReviews = (reviews ?? []).Where(item => item is not null && item.Decision == ConfigurationReviewDecision.Pending).ToList();
        items.Add(new WorkbenchTodoItem(
            "config-reviews-pending", "待审核配置", pendingReviews.Count, "查看差异", "/config/settings#versions",
            reviewDegraded
                ? "配置审核队列暂时无法读取，数量暂按 0 展示"
                : pendingReviews.Count == 0
                    ? "暂无待审核配置"
                    : $"等待审核：{Summarize(pendingReviews.Select(item => $"草稿 #{item.DraftId}（{item.SubmittedBy}）"))}",
            WorkbenchTodoPriority.Normal,
            IsDegraded: reviewDegraded));

        return new WorkbenchTodoReport(
            AppRoles.Engineer,
            "今日待办",
            "汇总通信、点位数据质量、配置草稿、MES 出站、设备校准与待审核配置，优先处理影响生产可靠性的任务。",
            OrderItems(items), notes, now);
    }

    private async Task<WorkbenchTodoReport> BuildQualityAsync(
        string? userName, DateTime now, List<string> notes, CancellationToken ct)
    {
        var items = new List<WorkbenchTodoItem>();
        var (workbench, qualityDegraded) = await LoadQualitySnapshotAsync(userName, now, notes, ct).ConfigureAwait(false);
        var runtime = Resolve<IRuntimeStatusHub>();
        var threshold = SystemDefaults.ConsecutiveNgAlarmCount;
        var sampleItems = workbench?.Items.Items ?? [];

        var todayCount = workbench?.Counts.TodayNew ?? 0;
        var todayNumbers = sampleItems.Where(item => item.CreatedAt.Date == now.Date).Select(i => i.IncidentNumber).ToList();
        items.Add(new WorkbenchTodoItem(
            "quality-new-today", "今日新增质量异常", todayCount, "查看异常", "/quality/incidents",
            qualityDegraded
                ? "质量异常数据暂时无法读取，数量暂按 0 展示"
                : todayCount == 0
                    ? "今日暂无新增质量异常"
                    : todayNumbers.Count > 0 ? $"今日新增 {todayCount} 条：{Summarize(todayNumbers)}" : $"今日新增 {todayCount} 条质量异常",
            WorkbenchTodoPriority.Normal,
            IsDegraded: qualityDegraded));

        var ngStations = (runtime?.NgStreaks ?? [])
            .Where(item => item.Kind == StationStreakKind.Quality && item.Count >= threshold)
            .GroupBy(item => item.StationId > 0 ? $"#{item.StationId}" : item.StationCode, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(item => item.Count).First())
            .ToList();
        items.Add(new WorkbenchTodoItem(
            "quality-consecutive-ng", "连续不良工站", ngStations.Count, "查看工站", "/alarms?kind=ConsecutiveNg",
            ngStations.Count == 0
                ? "暂无连续不良工站"
                : $"连续不良：{Summarize(ngStations.Select(item => $"{item.StationCode}（连续 {item.Count} 件）"))}",
            WorkbenchTodoPriority.Urgent));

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
            driftPoints.Count == 0 ? "暂无过程能力下降/控制图漂移点位" : $"需关注：{Summarize(driftPoints.Values)}",
            WorkbenchTodoPriority.Normal));

        var awaitingCount = workbench?.Counts.AwaitingVerification ?? 0;
        var awaitingLabels = sampleItems
            .Where(item => item.WorkflowStep == QualityWorkflowStep.EffectivenessVerification)
            .Select(item => $"{item.IncidentNumber} {item.Title}")
            .ToList();
        items.Add(new WorkbenchTodoItem(
            "quality-actions-to-verify", "待验证纠正措施", awaitingCount, "验证措施", "/quality/incidents",
            qualityDegraded
                ? "质量异常数据暂时无法读取，数量暂按 0 展示"
                : awaitingCount == 0
                    ? "暂无待验证纠正措施"
                    : awaitingLabels.Count > 0 ? $"待效果验证：{Summarize(awaitingLabels)}" : $"{awaitingCount} 项纠正措施等待效果验证",
            WorkbenchTodoPriority.Normal,
            IsDegraded: qualityDegraded));

        var trace = Resolve<IProductTraceabilityService>();
        var (suspectBatches, batchDegraded) = trace is null
            ? ((IReadOnlyList<string>)[], false)
            : await SafeWithStatusAsync(() => trace.ListSuspectComponentBatchesAsync(ct), (IReadOnlyList<string>)[], notes, "零部件批次", ct).ConfigureAwait(false);
        items.Add(new WorkbenchTodoItem(
            "quality-abnormal-batches", "异常零部件批次", suspectBatches.Count, "查看批次", "/trace",
            batchDegraded
                ? "零部件批次数据暂时无法读取，数量暂按 0 展示"
                : suspectBatches.Count == 0 ? "暂无涉及待复测/返工产品的异常零部件批次" : $"涉及批次：{Summarize(suspectBatches)}",
            WorkbenchTodoPriority.Normal,
            IsDegraded: batchDegraded));

        var repeated = workbench?.Counts.Duplicate ?? 0;
        items.Add(new WorkbenchTodoItem(
            "quality-recurrence", "同类问题复发提醒", repeated, "查看复发", "/quality/incidents?queue=duplicate",
            qualityDegraded
                ? "质量异常数据暂时无法读取，数量暂按 0 展示"
                : repeated == 0 ? "近 30 天暂无同类问题重复发生" : $"{repeated} 条质量异常与历史问题重复发生/高频复发",
            WorkbenchTodoPriority.Normal,
            IsDegraded: qualityDegraded));

        return new WorkbenchTodoReport(
            AppRoles.QualityEngineer,
            "今日待办",
            "聚焦今日新增异常、连续不良、过程能力下降、纠正措施验证、异常批次与同类问题复发。",
            OrderItems(items), notes, now);
    }

    private async Task<WorkbenchTodoReport> BuildAdminAsync(
        string? userName, DateTime now, List<string> notes, CancellationToken ct)
    {
        var items = new List<WorkbenchTodoItem>();
        var config = Resolve<IConfigRepository>();
        var runtime = Resolve<IRuntimeStatusHub>();

        var alarms = Resolve<IAlarmIncidents>();
        var (attention, alarmDegraded) = alarms is null
            ? ((IReadOnlyList<AlarmIncidentDraft>)[], false)
            : await SafeWithStatusAsync(() => alarms.ListAttentionAsync(ct), (IReadOnlyList<AlarmIncidentDraft>)[], notes, "报警", ct).ConfigureAwait(false);
        var needsOwnerCount = attention.Count(item => item.NeedsOwner);
        items.Add(new WorkbenchTodoItem(
            "alarms-to-take", "待接手报警", needsOwnerCount, "立即处理", "/alarms?group=NeedsOwner",
            alarmDegraded ? "报警数据暂时无法读取，数量暂按 0 展示" : "需要立即接手处置的当前报警",
            WorkbenchTodoPriority.Urgent,
            IsDegraded: alarmDegraded));

        var (reviews, reviewDegraded) = config is null
            ? ((IReadOnlyList<ConfigurationReviewRecord>)[], false)
            : await SafeWithStatusAsync(() => config.GetPendingConfigurationReviewsAsync(ct), (IReadOnlyList<ConfigurationReviewRecord>)[], notes, "配置审核", ct).ConfigureAwait(false);
        items.Add(new WorkbenchTodoItem(
            "config-reviews-pending", "待审核配置",
            (reviews ?? []).Count(item => item is not null && item.Decision == ConfigurationReviewDecision.Pending),
            "查看差异", "/config/settings#versions",
            reviewDegraded ? "配置审核队列暂时无法读取，数量暂按 0 展示" : "配置双人审核队列中等待管理员审核的草稿",
            WorkbenchTodoPriority.Normal,
            IsDegraded: reviewDegraded));

        var drafts = Resolve<IConfigDraftStore>();
        var (draftKeys, draftDegraded) = drafts is null
            ? ((IReadOnlyList<string>)[], false)
            : await SafeWithStatusAsync(() => drafts.ListKeysAsync("", ct), (IReadOnlyList<string>)[], notes, "配置草稿", ct).ConfigureAwait(false);
        items.Add(new WorkbenchTodoItem(
            "config-drafts", "未完成配置草稿", draftKeys.Count, "继续编辑", "/config/stations",
            draftDegraded ? "配置草稿暂时无法读取，数量暂按 0 展示" : "本机保存但尚未发布的配置草稿",
            WorkbenchTodoPriority.Info,
            IsDegraded: draftDegraded));

        var mes = Resolve<IMesReconciliationService>();
        var (mesReport, mesDegraded) = mes is null
            ? ((MesReconciliationReport?)null, false)
            : await SafeNullableWithStatusAsync(() => mes.BuildAsync(null, ct), notes, "MES 对账", ct).ConfigureAwait(false);
        items.Add(new WorkbenchTodoItem(
            "mes-upload-failures", "MES 上传失败", CountMesFailures(mesReport), "进入对账", "/mes-reconciliation",
            mesDegraded ? "MES 对账数据暂时无法读取，数量暂按 0 展示" : "MES 出站失败与待人工核对记录",
            WorkbenchTodoPriority.Urgent,
            IsDegraded: mesDegraded));

        var (snapshot, configDegraded) = config is null
            ? ((AppConfigurationSnapshot?)null, false)
            : await SafeNullableWithStatusAsync(() => config.GetSnapshotAsync(ct), notes, "配置", ct).ConfigureAwait(false);
        var comm = EvaluateCommunicationFaults(runtime, snapshot);
        items.Add(new WorkbenchTodoItem(
            "comm-fault-stations", "通信异常工站", comm.Count, "进入诊断", "/diagnostics#diag-plc",
            comm.Count == 0
                ? (configDegraded ? "配置快照读取失败，仅基于实时状态评估" : "暂无通信异常工站")
                : $"通信异常：{Summarize(comm.Labels)}",
            WorkbenchTodoPriority.Urgent,
            IsDegraded: configDegraded && comm.Count == 0));

        var (workbench, qualityDegraded) = await LoadQualitySnapshotAsync(userName, now, notes, ct).ConfigureAwait(false);
        var todayNew = workbench?.Counts.TodayNew ?? 0;
        items.Add(new WorkbenchTodoItem(
            "quality-new-today", "今日新增质量异常", todayNew, "查看异常", "/quality/incidents",
            qualityDegraded
                ? "质量异常数据暂时无法读取，数量暂按 0 展示"
                : todayNew == 0 ? "今日暂无新增质量异常" : $"今日新增 {todayNew} 条质量异常",
            WorkbenchTodoPriority.Normal,
            IsDegraded: qualityDegraded));

        return new WorkbenchTodoReport(
            AppRoles.Administrator,
            "今日待办",
            "汇总配置审核、报警、MES 对账、通信异常与质量异常，帮助你快速分派和决策。",
            OrderItems(items), notes, now);
    }

    private async Task<(QualityIncidentWorkbenchResult? Workbench, bool Degraded)> LoadQualitySnapshotAsync(
        string? userName, DateTime now, List<string> notes, CancellationToken ct)
    {
        var incidentsService = Resolve<IQualityIncidentService>();
        if (incidentsService is null)
        {
            return (null, false);
        }

        return await SafeNullableWithStatusAsync(
            () => incidentsService.GetWorkbenchAsync(
                new QualityIncidentWorkbenchQuery { Viewer = userName, Now = now, Take = 20 }, ct),
            notes, "质量异常工作台", ct).ConfigureAwait(false);
    }

    private static IReadOnlyList<WorkbenchTodoItem> OrderItems(IEnumerable<WorkbenchTodoItem> items)
        => items
            .OrderBy(item => item.Count == 0 && !item.IsDegraded ? 1 : 0)
            .ThenBy(item => (int)item.Priority)
            .ToList();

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

    private static async Task<(T Value, bool Degraded)> SafeWithStatusAsync<T>(
        Func<Task<T>> action,
        T fallback,
        List<string> notes,
        string label,
        CancellationToken ct)
    {
        try
        {
            var result = await action().ConfigureAwait(false);
            return (result ?? fallback, false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            notes.Add($"{label}数据暂时无法读取，对应待办数量暂按 0 展示。");
            return (fallback, true);
        }
    }

    private static async Task<(T? Value, bool Degraded)> SafeNullableWithStatusAsync<T>(
        Func<Task<T>> action,
        List<string> notes,
        string label,
        CancellationToken ct) where T : class
    {
        try
        {
            return (await action().ConfigureAwait(false), false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            notes.Add($"{label}数据暂时无法读取，对应待办数量暂按 0 展示。");
            return (null, true);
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
