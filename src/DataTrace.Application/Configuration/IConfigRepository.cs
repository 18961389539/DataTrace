using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Application.Configuration;

public sealed class AppConfigurationSnapshot
{
    public SystemSettings Settings { get; init; } = new();
    public IReadOnlyList<PlcConnection> PlcConnections { get; init; } = [];
    public IReadOnlyList<Station> Stations { get; init; } = [];

    /// <summary>全部产品型号（含已停用的，界面需要显示）。</summary>
    public IReadOnlyList<Recipe> Recipes { get; init; } = [];

    /// <summary>
    /// 当前生效的型号，由 <see cref="SystemSettings.ActiveRecipeId"/> 解析而来。
    /// 引用的型号不存在或已停用时为 null，此时一律按点位默认限值判定。
    /// </summary>
    public Recipe? ActiveRecipe { get; init; }

    public int Version { get; init; }

    /// <summary>Immutable configuration revision referenced by collection/session snapshots.</summary>
    public long? ConfigurationRevisionId { get; init; }

    /// <summary>当前生效配置修订的操作人（来自最近一次发布的配置修订）。</summary>
    public string? ConfigurationOperator { get; init; }
}

public sealed record ConfigurationRevisionSummary(
    long Id, int ConfigVersion, DateTime CreatedAt, string UserName, string Reason,
    string Action, string EntityType, string? EntityKey, string ValidationResult,
    long? ParentRevisionId, string DiffJson,
    ConfigurationVersionState Status = ConfigurationVersionState.Published,
    string ContentHash = "",
    DateTime? PublishedAt = null,
    int? BaseVersion = null,
    ConfigurationRolloutStage RolloutStage = ConfigurationRolloutStage.None,
    long? SourceDraftId = null,
    string? PilotStationsJson = null,
    ConfigurationVerificationStatus VerificationStatus = ConfigurationVerificationStatus.Pending,
    string? VerificationSummaryJson = null,
    DateTime? VerifiedAt = null,
    string? RollbackRecommendationJson = null);

/// <summary>
/// 单个托盘会话的 MES 出站状态：时序视图的终点要用的那一节。
/// </summary>
public sealed class MesSessionOutbox
{
    public required MesOutboxStatus Status { get; init; }

    /// <summary>已经推过多少次。入队时是 0。</summary>
    public int AttemptCount { get; init; }

    /// <summary>这条上报进入出站队列的时刻。</summary>
    public DateTime CreatedAt { get; init; }

    /// <summary>最近一次推送尝试的时间；一次都没试过时为 null。</summary>
    public DateTime? LastAttemptAt { get; init; }

    /// <summary>最近一次失败的原始原因。</summary>
    public string? LastError { get; init; }

    /// <summary>幂等键（发给 MES 的 Idempotency-Key）。</summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>最近一次 HTTP 响应状态码。</summary>
    public int? LastResponseStatusCode { get; init; }

    /// <summary>客户业务回执号（结构化回执成功/受理）。</summary>
    public string? CustomerReceiptNo { get; init; }

    /// <summary>客户业务码（结构化回执）。</summary>
    public string? BusinessCode { get; init; }

    /// <summary>客户受理时刻（202 等异步受理）。</summary>
    public DateTime? AcceptedAt { get; init; }

    /// <summary>进入最终业务状态（已入账/业务拒收）的时刻。</summary>
    public DateTime? FinalizedAt { get; init; }
}

/// <summary>监控面板按工站 / 消息类型分组的计数。</summary>
public sealed record MesOutboxCountBy(
    string Key,
    int Pending,
    int Sending,
    int RetryWaiting,
    int DeadLetter,
    int Sent,
    int Booked = 0,
    int Accepted = 0,
    int BusinessRejected = 0,
    int ManualReview = 0,
    int ManuallyResolved = 0);

/// <summary>
/// MES 推送积压状态：各状态条数、最近成功/失败、最老消息年龄与分组统计。
/// 传输语义是<b>至少一次</b>：MES 必须按 Idempotency-Key 去重；
/// 网络超时可能导致服务端已处理而客户端未收到响应。
/// </summary>
public sealed class MesOutboxSnapshot
{
    /// <summary>待推送条数（Pending）。</summary>
    public int PendingCount { get; init; }

    /// <summary>发送中条数（Sending）。</summary>
    public int SendingCount { get; init; }

    /// <summary>退避等待重试条数（RetryWaiting）。</summary>
    public int RetryWaitingCount { get; init; }

    /// <summary>死信条数（DeadLetter）。</summary>
    public int DeadLetterCount { get; init; }

    /// <summary>人工已处理条数（ManuallyResolved）。</summary>
    public int ManuallyResolvedCount { get; init; }

    /// <summary>客户已受理、等待回查/回调条数（Accepted）。</summary>
    public int AcceptedCount { get; init; }

    /// <summary>旧接口 2xx 完成条数（Sent）。</summary>
    public int SentCount { get; init; }

    /// <summary>客户业务已入账条数（Booked）。</summary>
    public int BookedCount { get; init; }

    /// <summary>客户业务拒收条数（BusinessRejected）。</summary>
    public int BusinessRejectedCount { get; init; }

    /// <summary>待人工核对条数（ManualReview）。</summary>
    public int ManualReviewCount { get; init; }

    /// <summary>已受理但超过回查/回调时限的条数（逾期告警口径）。</summary>
    public int AcceptedOverdueCount { get; init; }

    /// <summary>最久未推出去的那条进入队列的时间；没有积压时为 null。</summary>
    public DateTime? OldestPendingAt { get; init; }

    /// <summary>最老未完成消息的年龄；没有积压时为 null。</summary>
    public TimeSpan? OldestMessageAge { get; init; }

    /// <summary>最近一次推送尝试的时间与结果。</summary>
    public DateTime? LastAttemptAt { get; init; }

    public bool? LastAttemptSucceeded { get; init; }

    public string? LastError { get; init; }

    /// <summary>最近一次成功推送的时间。</summary>
    public DateTime? LastSuccessAt { get; init; }

    /// <summary>最近一次失败的时间。</summary>
    public DateTime? LastFailureAt { get; init; }

    /// <summary>未完成消息总数：待推送 + 发送中 + 退避重试 + 已受理 + 待人工核对。</summary>
    public int OpenBacklogCount => PendingCount + SendingCount + RetryWaitingCount + AcceptedCount + ManualReviewCount;

    /// <summary>未完成消息中未锁定完整接口配置快照的旧版本消息数（配置变更时会回退使用新配置）。</summary>
    public int UnboundBacklogCount { get; init; }

    /// <summary>按工站统计。</summary>
    public IReadOnlyList<MesOutboxCountBy> ByStation { get; init; } = [];

    /// <summary>按消息类型统计。</summary>
    public IReadOnlyList<MesOutboxCountBy> ByMessageType { get; init; } = [];
}

public interface IConfigRepository
{
    /// <summary>
    /// 取整份配置视图：设置 + PLC + 工站(点位/曲线/序列/判据) + 型号(限值)。
    /// </summary>
    /// <remarks>
    /// 结果按配置版本号缓存（缓存在本仓储实例内，即一个电路/一次作用域，配置一改就自然失效），
    /// 因此返回值是<b>只读共享实例</b>：调用方不得就地修改（保存前要打补丁请先
    /// <c>SystemSettings.Clone()</c>），也不要把它交给 EF 跟踪。
    /// </remarks>
    Task<AppConfigurationSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default);
    Task<int> GetVersionAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ConfigurationRevisionSummary>> GetRevisionHistoryAsync(int skip = 0, int take = 50, CancellationToken cancellationToken = default);
    Task<ConfigurationRevision?> GetRevisionAsync(long revisionId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PlcConnection>> GetPlcConnectionsAsync(CancellationToken cancellationToken = default);
    Task<PlcConnection?> GetPlcConnectionAsync(int id, CancellationToken cancellationToken = default);
    Task<int> SavePlcConnectionAsync(SavePlcConnectionCommand connection, CancellationToken cancellationToken = default);
    Task DeletePlcConnectionAsync(int id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Station>> GetStationsAsync(CancellationToken cancellationToken = default);
    Task<Station?> GetStationAsync(int id, CancellationToken cancellationToken = default);
    Task<int> SaveStationAsync(SaveStationCommand station, CancellationToken cancellationToken = default);
    Task DeleteStationAsync(int id, CancellationToken cancellationToken = default);

    Task<int> SaveTagAsync(SaveTagCommand tag, CancellationToken cancellationToken = default);
    Task DeleteTagAsync(int id, CancellationToken cancellationToken = default);

    /// <summary>
    /// 在一个数据库事务内整批校验并保存/删除点位，只递增一次配置版本；
    /// 任意一项校验或写入失败时整批回滚并返回保存后的点位 Id（按 upserts 顺序）。
    /// </summary>
    Task<IReadOnlyList<int>> SaveTagsBatchAsync(IReadOnlyList<TagBatchChange> changes, CancellationToken cancellationToken = default);
    Task<int> SaveStationAlarmAsync(SaveStationAlarmCommand alarm, CancellationToken cancellationToken = default);
    Task DeleteStationAlarmAsync(int id, CancellationToken cancellationToken = default);
    Task<int> SaveCurveAsync(SaveCurveCommand curve, CancellationToken cancellationToken = default);
    Task DeleteCurveAsync(int id, CancellationToken cancellationToken = default);

    /// <summary>
    /// 单独保存某条曲线的波形判据：传入的集合即最终状态（按主键增量增删改）。
    /// 与 <see cref="SaveCurveAsync"/> 分开，是为了让编辑器不必改动被跟踪实体的导航集合。
    /// </summary>
    Task SaveCurveCriteriaAsync(int curveId, IReadOnlyList<SaveCurveCriterionCommand> criteria, CancellationToken cancellationToken = default);

    Task SaveHeartbeatAsync(SaveHeartbeatCommand heartbeat, CancellationToken cancellationToken = default);

    /// <summary>
    /// 保存系统设置。越界的取值（如保留年数为 0）会被拒绝并抛出 <see cref="InvalidOperationException"/>：
    /// 界面上的 Min/Max 只是输入框行为，脚本与历史脏数据可以直接写库，而这类值会删数据或压垮 PLC 通讯。
    /// </summary>
    Task SaveSettingsAsync(SaveSettingsCommand settings, CancellationToken cancellationToken = default);

    /// <summary>MES 推送积压与最近一次推送结果，供设置页显示对接健康状态。</summary>
    Task<MesOutboxSnapshot> GetMesOutboxStatusAsync(CancellationToken cancellationToken = default);
    Task<bool> HasPendingMesOutboxForMonthAsync(string monthKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// 某个托盘会话的 MES 出站记录：推没推出去、试了几次、上次为什么没成。
    /// </summary>
    /// <remarks>
    /// 返回 null 表示这个会话在出站表里没有行 —— 可能是 MES 没开，也可能是这件的上报还没入队。
    /// 两者在界面上都必须说成"没有记录"，不能当成"推送成功"。
    /// </remarks>
    Task<MesSessionOutbox?> FindMesOutboxAsync(string monthKey, long sessionId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Recipe>> GetRecipesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 保存型号：先按主键增量同步限值覆盖行，再写入型号本身。
    /// 传入的 <see cref="Recipe.Limits"/> 即最终状态（空字段 = 沿用点位默认值）。
    /// </summary>
    Task<SavedRecipe> SaveRecipeAsync(SaveRecipeCommand recipe, CancellationToken cancellationToken = default);

    /// <summary>
    /// 只保存型号的限值覆盖行：传入的集合即最终状态，名称/启用状态/备注一律不动。
    /// 限值编辑器用它，免得把可能已过期的整份型号写回去。
    /// </summary>
    Task SaveRecipeLimitsAsync(int recipeId, IReadOnlyList<SaveRecipeLimitCommand> limits, CancellationToken cancellationToken = default);

    Task DeleteRecipeAsync(int id, CancellationToken cancellationToken = default);

    /// <summary>
    /// 切换当前生效型号。传 null 表示回到"全部使用点位默认限值"。
    /// 型号不存在或已停用时抛 <see cref="InvalidOperationException"/>，避免静默切错。
    /// </summary>
    Task SetActiveRecipeAsync(int? recipeId, CancellationToken cancellationToken = default);

    /// <summary>
    /// 全部工单档案（含已完成/已取消），按状态与创建时间排序。
    /// 工单不参与采集配置快照：修改它不会下发采集器，也不会生成配置修订。
    /// </summary>
    Task<IReadOnlyList<WorkOrder>> GetWorkOrdersAsync(CancellationToken cancellationToken = default);

    Task<WorkOrder?> GetWorkOrderAsync(int id, CancellationToken cancellationToken = default);

    /// <summary>保存工单：工单号唯一（忽略大小写），型号可为空；ID 为 0 时新增。</summary>
    Task SaveWorkOrderAsync(WorkOrder workOrder, CancellationToken cancellationToken = default);

    Task DeleteWorkOrderAsync(int id, CancellationToken cancellationToken = default);

    /// <summary>设置当前工单（null = 取消）；最多一张，设为当前会同时把状态改为生产中。</summary>
    Task SetCurrentWorkOrderAsync(int? id, CancellationToken cancellationToken = default);

    /// <summary>暂停生产中的工单；若为当前工单则自动取消当前标记。</summary>
    Task PauseWorkOrderAsync(int id, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("当前仓储未实现工单暂停");

    /// <summary>完成工单；完成后不可再直接修改或删除，若为当前工单则自动取消当前标记。</summary>
    Task CompleteWorkOrderAsync(int id, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("当前仓储未实现工单完成");

    /// <summary>批量导入工单；拒绝覆盖已完成工单。</summary>
    Task<DataTrace.Application.Runtime.WorkOrderImportResult> ImportWorkOrdersAsync(
        IReadOnlyList<WorkOrder> orders,
        bool updateExisting = false,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("当前仓储未实现工单导入");

    /// <summary>
    /// 单一事务写入：设置当前工单并可选同时切换当前型号。第二步失败时两项都保持原值。
    /// 默认实现仅用于兼容旧替身，真实仓储必须原子实现。
    /// </summary>
    async Task SetCurrentWorkOrderWithRecipeAsync(int? id, int? recipeId, CancellationToken cancellationToken = default)
    {
        await SetCurrentWorkOrderAsync(id, cancellationToken).ConfigureAwait(false);
        if (recipeId is int recipe)
        {
            await SetActiveRecipeAsync(recipe, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>工单进度（计划件、完工件、一次合格、返工、最终合格、报废、在制）。</summary>
    Task<DataTrace.Application.Runtime.WorkOrderProgress> GetWorkOrderProgressAsync(
        WorkOrder order,
        CancellationToken cancellationToken = default)
        => Task.FromResult(new DataTrace.Application.Runtime.WorkOrderProgress(
            order.PlannedQuantity, 0, 0, 0, 0, 0, 0));

    Task BumpVersionAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 在同一个事务里执行一段配置库写入（配置变更 + 它的审计记录）。
    /// </summary>
    /// <remarks>
    /// 配置与审计必须同生共死：分两次提交时，审计写失败只会留下一条界面提示，
    /// 库里已经有了一次"改过但查不到是谁改的"变更。工作块内抛异常即整笔回滚。
    /// </remarks>
    Task<T> InTransactionAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken = default);

    /// <summary>Records a full immutable configuration snapshot inside the caller's transaction.</summary>
    Task AppendRevisionAsync(ConfigAudit audit, CancellationToken cancellationToken = default);

    /// <summary>Restores a prior full snapshot; the caller appends a new revision in the same transaction.</summary>
    Task RestoreRevisionAsync(long revisionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// 校验当前配置版本仍等于调用方读取时的版本；不一致抛 <see cref="ConfigurationConcurrencyException"/>。
    /// 必须在写入事务内调用，避免两个编辑会话互相覆盖。
    /// </summary>
    Task EnsureCurrentVersionAsync(int expectedVersion, CancellationToken cancellationToken = default);

    /// <summary>校验候选配置快照（设置边界、外键、唯一性、地址、限值），供预览在保存前展示问题。</summary>
    Task<IReadOnlyList<string>> ValidateSnapshotAsync(AppConfigurationSnapshot snapshot, CancellationToken cancellationToken = default);

    /// <summary>在制托盘摘要，供保存前预览判断配置变更是否影响正在进行的托盘。</summary>
    Task<IReadOnlyList<ActiveSessionSummary>> GetActiveSessionSummariesAsync(CancellationToken cancellationToken = default);

    /// <summary>读取指定修订的不可变版本快照（含拆分组件、摘要哈希与影响范围）。</summary>
    Task<ConfigurationVersionSnapshot?> GetVersionSnapshotAsync(long revisionId, CancellationToken cancellationToken = default);

    /// <summary>按配置版本号读取不可变版本快照。</summary>
    Task<ConfigurationVersionSnapshot?> GetVersionSnapshotByConfigVersionAsync(int configVersion, CancellationToken cancellationToken = default);

    /// <summary>读取持久化的配置双人审核记录。</summary>
    Task<ConfigurationReviewRecord?> GetConfigurationReviewAsync(long reviewId, CancellationToken cancellationToken = default)
        => Task.FromResult<ConfigurationReviewRecord?>(null);

    /// <summary>读取审核记录关联的待审内容快照 JSON。</summary>
    Task<string?> GetConfigurationReviewDraftJsonAsync(long reviewId, CancellationToken cancellationToken = default)
        => Task.FromResult<string?>(null);

    /// <summary>按草稿 Id 查询审核记录，供发布前校验是否已通过审核。</summary>
    Task<IReadOnlyList<ConfigurationReviewRecord>> GetConfigurationReviewsByDraftAsync(long draftId, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<ConfigurationReviewRecord>>([]);

    /// <summary>待审核的配置双人审核记录，供工作台待办中心汇总。</summary>
    Task<IReadOnlyList<ConfigurationReviewRecord>> GetPendingConfigurationReviewsAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<ConfigurationReviewRecord>>([]);

    /// <summary>持久化新增或更新配置双人审核记录。</summary>
    Task<ConfigurationReviewRecord> SaveConfigurationReviewAsync(
        ConfigurationReviewRecord record,
        string? draftSnapshotJson = null,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("当前配置仓储未实现双人审核持久化。");

    /// <summary>保存独立的配方历史样本重算结果，不修改历史采集记录或 MES 原文。</summary>
    Task<RecipeRecalculationRun> SaveRecipeRecalculationAsync(
        RecipeRecalculationRun run,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("当前配置仓储未实现重算结果持久化。");

    /// <summary>读取指定草稿最近一次重算结果。</summary>
    Task<RecipeRecalculationRun?> GetLatestRecipeRecalculationAsync(
        long draftId,
        CancellationToken cancellationToken = default)
        => Task.FromResult<RecipeRecalculationRun?>(null);

    /// <summary>写入配置草稿（Draft）：不修改在线配置、不增加配置版本号。</summary>
    Task<ConfigurationVersionSnapshot> CreateDraftRevisionAsync(CreateConfigurationDraftCommand command, CancellationToken cancellationToken = default);

    /// <summary>校验草稿并流转为 Validated；非法快照被拒绝，状态保持 Draft。</summary>
    Task<ConfigurationVersionSnapshot> ValidateDraftRevisionAsync(ValidateConfigurationDraftCommand command, CancellationToken cancellationToken = default);

    /// <summary>
    /// 在同一事务内发布已校验草稿：校验版本并发、替换完整配置图、生成新配置版本号、
    /// 记录发布元数据与差异影响，并把旧版本标记为 Deprecated。
    /// </summary>
    Task<ConfigurationVersionSnapshot> PublishDraftRevisionAsync(PublishConfigurationDraftCommand command, CancellationToken cancellationToken = default);

    /// <summary>
    /// 在同一事务内执行小范围工站试运行发布：仅将草稿中选定试点工站的变更合并到当前在线配置，
    /// 生成独立不可变版本号与内容哈希，并保留原草稿供后续全线发布。
    /// </summary>
    Task<ConfigurationVersionSnapshot> PublishPilotDraftRevisionAsync(PublishPilotConfigurationDraftCommand command, CancellationToken cancellationToken = default);

    /// <summary>写入发布后自动验证状态、验证结果明细与异常回滚建议。</summary>
    Task<ConfigurationVersionSnapshot> UpdateRevisionVerificationAsync(UpdateConfigurationVerificationCommand command, CancellationToken cancellationToken = default);

    /// <summary>将已发布版本标记为 Deprecated（不改变在线配置内容）。</summary>
    Task<ConfigurationVersionSnapshot> DeprecateVersionAsync(DeprecateConfigurationVersionCommand command, CancellationToken cancellationToken = default);
}

public interface IAuditLogger
{
    Task WriteAsync(
        string userName,
        string action,
        string entityType,
        string? entityKey,
        string? oldValue,
        string? newValue,
        CancellationToken cancellationToken = default,
        string outcome = "Success",
        string source = "Blazor Server UI",
        string? sourceIp = null,
        string? correlationId = null);

    /// <summary>
    /// 服务端筛选 + 分页。keyword 在用户/动作码/对象码/键/变更内容及追溯元数据上做 Contains；
    /// 中文标签匹配请由调用方把命中的动作码/对象码传入 keywordMatched*。
    /// </summary>
    /// <param name="toInclusive">截止时刻（含），用于准确圈定某一天或某个班次。</param>
    /// <param name="newestFirst">true 为最新在前；审计溯源也可按最早在前查看。</param>
    /// <param name="idAtMost">仅查询此 ID 及更早的日志，用于固定长时间导出的数据边界。</param>
    Task<(IReadOnlyList<AuditLog> Items, int Total)> QueryAsync(
        string? keyword = null,
        string? action = null,
        DateTime? fromInclusive = null,
        int skip = 0,
        int take = 50,
        IReadOnlyList<string>? keywordMatchedActions = null,
        IReadOnlyList<string>? keywordMatchedEntityTypes = null,
        DateTime? toInclusive = null,
        string? user = null,
        string? entityType = null,
        string? outcome = null,
        string? source = null,
        string? correlationId = null,
        long? idAtMost = null,
        bool newestFirst = true,
        string? serialNumber = null,
        string? station = null,
        CancellationToken cancellationToken = default);

    /// <summary>当前审计日志最大 ID，供分页导出固定快照边界。</summary>
    Task<long> GetLatestIdAsync(CancellationToken cancellationToken = default);

    /// <summary>读取最早一条审计记录的时间；空库返回 null。</summary>
    Task<DateTime?> GetOldestTimeAsync(CancellationToken cancellationToken = default);

    /// <summary>删除指定时间范围内的审计记录，结束时间不包含在内。</summary>
    Task<int> DeleteRangeAsync(
        DateTime fromInclusive,
        DateTime toExclusive,
        long idAtMost,
        CancellationToken cancellationToken = default);

    /// <summary>读取时间范围及 ID 上界内记录的数量和 ID 边界，用于验证待恢复的归档批次。</summary>
    Task<(int Count, long? MinId, long? MaxId)> GetRangeStatsAsync(
        DateTime fromInclusive,
        DateTime toExclusive,
        long idAtMost,
        CancellationToken cancellationToken = default);

    /// <summary>库中已出现过的动作码（下拉用），按字母序。</summary>
    Task<IReadOnlyList<string>> ListActionsAsync(CancellationToken cancellationToken = default);

    /// <summary>库中已出现过的用户名（下拉用），按字母序。</summary>
    Task<IReadOnlyList<string>> ListUsersAsync(CancellationToken cancellationToken = default);

    /// <summary>库中已出现过的对象类型码（下拉用），按字母序。</summary>
    Task<IReadOnlyList<string>> ListEntityTypesAsync(CancellationToken cancellationToken = default);
}
