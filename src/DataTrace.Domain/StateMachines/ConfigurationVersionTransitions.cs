using DataTrace.Domain.Enums;

namespace DataTrace.Domain.StateMachines;

/// <summary>
/// 配置版本生命周期流转表：
/// Draft → Validated → Published → Deprecated；Published / Deprecated → RolledBack。
/// 发布必须由 Draft 先经过校验；已发布版本被新版本取代进入 Deprecated；回滚时目标版本进入 RolledBack。
/// 每次流转强制记录操作人、UTC 时间与原因（Rollback/Deprecate 必须填写原因）。
/// </summary>
public static class ConfigurationVersionTransitions
{
    public const string EntityType = "ConfigurationVersion";
    public const string TriggerValidate = "Validate";
    public const string TriggerPublish = "Publish";
    public const string TriggerDeprecate = "Deprecate";
    public const string TriggerRollback = "Rollback";

    public static StateMachine<ConfigurationVersionState> Machine { get; } = new(EntityType,
    [
        new StateTransitionRule<ConfigurationVersionState>(
            ConfigurationVersionState.Draft, TriggerValidate, ConfigurationVersionState.Validated),
        new StateTransitionRule<ConfigurationVersionState>(
            ConfigurationVersionState.Validated, TriggerPublish, ConfigurationVersionState.Published),
        new StateTransitionRule<ConfigurationVersionState>(
            ConfigurationVersionState.Published, TriggerDeprecate, ConfigurationVersionState.Deprecated,
            RequireReason: true),
        new StateTransitionRule<ConfigurationVersionState>(
            ConfigurationVersionState.Published, TriggerRollback, ConfigurationVersionState.RolledBack,
            RequireReason: true),
        new StateTransitionRule<ConfigurationVersionState>(
            ConfigurationVersionState.Deprecated, TriggerRollback, ConfigurationVersionState.RolledBack,
            RequireReason: true)
    ]);

    public static StateTransitionRecord<ConfigurationVersionState> Transition(
        ConfigurationVersionState from,
        string trigger,
        StateTransitionContext context,
        string? entityKey = null)
        => Machine.Transition(from, trigger, context, entityKey);

    public static bool IsEffective(ConfigurationVersionState state)
        => state == ConfigurationVersionState.Published;
}
