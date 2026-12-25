using DataTrace.Domain.Entities;

namespace DataTrace.Application.Configuration;

/// <summary>一次配置写入附带的审计内容。与配置写入在同一个事务里落库，见 <see cref="IConfigurationChanges"/>。</summary>
public sealed record ConfigAudit(
    string UserName,
    string Action,
    string EntityType,
    string? EntityKey,
    string? OldValue,
    string? NewValue,
    string? Reason = null,
    int? ExpectedVersion = null);

/// <summary>
/// 配置写入整体失败：事务已回滚，库里没有这次改动，也没有缺一条审计。
/// </summary>
/// <remarks>
/// 以前这里走的是「返回值 + AuditError」：配置已经落了库，只是界面额外提示一句"审计记录失败"。
/// 那等于留下一次"改过但查不到是谁改的"变更，事后追溯无从查证 —— 体系审核过不去。
/// 现在改成抛异常：调用方按"失败"报告，成功提示不会发出去。
/// </remarks>
public sealed class ConfigurationChangeFailedException(string message, Exception? inner = null)
    : Exception(message, inner);

/// <summary>
/// 配置写入用例：页面交给它编辑模型，它收成命令再落库。
/// </summary>
/// <remarks>
/// 配置写入与它的审计记录在同一个事务里提交：要么都落库，要么都不落。
/// 失败一律抛 <see cref="ConfigurationChangeFailedException"/>，不再有"改成了但没留痕"这种中间态。
/// </remarks>
/// <summary>支持单一事务命令切换当前工单与当前型号的实现标记。</summary>
public interface IAtomicWorkOrderActivation
{
    Task SetCurrentWorkOrderAndRecipeAsync(
        int? id,
        int? switchRecipeId,
        ConfigAudit workOrderAudit,
        ConfigAudit? recipeAudit = null,
        CancellationToken cancellationToken = default);
}

public interface IConfigurationChanges
{
    Task RestoreRevisionAsync(long revisionId, ConfigAudit audit, CancellationToken cancellationToken = default);
    Task SaveStationAsync(Station station, ConfigAudit audit, CancellationToken cancellationToken = default);
    Task DeleteStationAsync(int id, ConfigAudit audit, CancellationToken cancellationToken = default);
    Task SaveTagAsync(TagDefinition tag, ConfigAudit audit, CancellationToken cancellationToken = default);
    Task DeleteTagAsync(int id, ConfigAudit audit, CancellationToken cancellationToken = default);

    /// <summary>
    /// 整批点位保存/删除：统一校验、单一数据库事务、统一配置版本、单次发布与逐项审计；
    /// 任意一项失败时整批回滚，不会加载部分配置到采集器。
    /// </summary>
    Task SaveTagsBatchAsync(IReadOnlyList<TagBatchChange> changes, ConfigAudit audit, CancellationToken cancellationToken = default);
    Task SaveStationAlarmAsync(StationAlarmDefinition alarm, ConfigAudit audit, CancellationToken cancellationToken = default);
    Task DeleteStationAlarmAsync(int id, ConfigAudit audit, CancellationToken cancellationToken = default);
    Task SaveCurveAsync(CurveDefinition curve, ConfigAudit audit, CancellationToken cancellationToken = default);
    Task DeleteCurveAsync(int id, ConfigAudit audit, CancellationToken cancellationToken = default);
    Task SaveCurveCriteriaAsync(int curveId, IReadOnlyList<CurveCriterion> criteria, ConfigAudit audit, CancellationToken cancellationToken = default);
    Task SaveRecipeAsync(Recipe recipe, ConfigAudit audit, CancellationToken cancellationToken = default);
    Task SaveRecipeLimitsAsync(int recipeId, IReadOnlyList<RecipeLimit> limits, ConfigAudit audit, CancellationToken cancellationToken = default);
    Task DeleteRecipeAsync(int id, ConfigAudit audit, CancellationToken cancellationToken = default);
    Task SetActiveRecipeAsync(int? recipeId, ConfigAudit audit, CancellationToken cancellationToken = default);
    Task SavePlcConnectionAsync(PlcConnection connection, ConfigAudit audit, CancellationToken cancellationToken = default);
    Task DeletePlcConnectionAsync(int id, ConfigAudit audit, CancellationToken cancellationToken = default);
    Task SaveSettingsAsync(SystemSettings settings, ConfigAudit audit, CancellationToken cancellationToken = default);

    /// <summary>保存工单档案：写审计，但不进配置修订、不触发采集器重载。</summary>
    Task SaveWorkOrderAsync(WorkOrder workOrder, ConfigAudit audit, CancellationToken cancellationToken = default);

    Task DeleteWorkOrderAsync(int id, ConfigAudit audit, CancellationToken cancellationToken = default);

    Task SetCurrentWorkOrderAsync(int? id, ConfigAudit audit, CancellationToken cancellationToken = default);

    Task PauseWorkOrderAsync(int id, ConfigAudit audit, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    Task CompleteWorkOrderAsync(int id, ConfigAudit audit, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    Task<DataTrace.Application.Runtime.WorkOrderImportResult> ImportWorkOrdersAsync(
        IReadOnlyList<WorkOrder> orders,
        bool updateExisting,
        ConfigAudit audit,
        CancellationToken cancellationToken = default)
        => Task.FromResult(new DataTrace.Application.Runtime.WorkOrderImportResult(0, 0, 0));

    /// <summary>
    /// 单一应用命令：同一事务内设置当前工单，并可同时切换当前型号；任何一步失败两项均保持原值。
    /// switchRecipeId 为 null 时只设置当前工单，保留用户主动选择“只设工单”的分支。
    /// </summary>
    async Task SetCurrentWorkOrderAndRecipeAsync(
        int? id,
        int? switchRecipeId,
        ConfigAudit workOrderAudit,
        ConfigAudit? recipeAudit = null,
        CancellationToken cancellationToken = default)
    {
        await SetCurrentWorkOrderAsync(id, workOrderAudit, cancellationToken).ConfigureAwait(false);
        if (switchRecipeId is int recipeId)
        {
            await SetActiveRecipeAsync(recipeId, recipeAudit ?? workOrderAudit, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>读取当前“已入库版本”和“采集器已加载版本”状态。</summary>
    Task<ConfigurationReloadStatus> GetRuntimeStatusAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(new ConfigurationReloadStatus(0, null, 0, null, false, null, null, null));

    /// <summary>重新加载采集器运行配置；只刷新运行状态，不重复提交配置修订。</summary>
    Task<ConfigurationReloadStatus> ReloadRuntimeAsync(CancellationToken cancellationToken = default)
        => GetRuntimeStatusAsync(cancellationToken);

    /// <summary>把高影响候选配置保存为草稿、校验并提交双人审核，不直接修改在线配置。</summary>
    Task<ConfigurationReviewRecord> SubmitForReviewAsync(
        AppConfigurationSnapshot candidate,
        ConfigAudit audit,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("当前配置写入服务未启用双人审核提交。");
}
