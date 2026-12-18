using System.Text.Json;
using DataTrace.Domain.ValueObjects;

namespace DataTrace.Domain.StateMachines;

/// <summary>状态流转被领域规则拒绝。应用层（UI / MCP / 后台任务）必须让这个异常冒泡为失败。</summary>
public sealed class StateTransitionException : InvalidOperationException
{
    public StateTransitionException(string entityType, string? from, string trigger, string message)
        : base(message)
    {
        EntityType = entityType;
        From = from;
        Trigger = trigger;
    }

    public string EntityType { get; }

    public string? From { get; }

    public string Trigger { get; }
}

/// <summary>
/// 一次状态流转的上下文：谁、什么时候（UTC）、为什么、有什么证据、关联哪条采集记录。
/// 任何字段缺失时由具体流转规则决定是否拒绝。
/// </summary>
public sealed record StateTransitionContext
{
    /// <summary>操作人（登录名、系统服务名或 MCP 调用身份）。必填。</summary>
    public required string Actor { get; init; }

    /// <summary>流转发生时刻。内部统一换算为 UTC 保存。</summary>
    public required DateTimeOffset OccurredAtUtc { get; init; }

    /// <summary>操作人当前角色；规则配置了允许角色时至少命中一个。</summary>
    public IReadOnlyCollection<string> Roles { get; init; } = [];

    /// <summary>流转原因；规则要求时不能为空。</summary>
    public string? Reason { get; init; }

    /// <summary>证据标识或摘要（文件、测量记录、外部回执等）；规则要求时不能为空。</summary>
    public string? Evidence { get; init; }

    /// <summary>关联采集记录所在的月库键；规则要求关联采集记录时必填。</summary>
    public string? CollectRecordMonthKey { get; init; }

    /// <summary>关联采集记录主键；规则要求关联采集记录时必须大于 0。</summary>
    public long? CollectRecordId { get; init; }

    /// <summary>触发来源（页面、MCP、采集器、后台任务）。</summary>
    public string Source { get; init; } = "";

    /// <summary>可选链路追踪号，写入流转记录与审计日志。</summary>
    public TraceId? Trace { get; init; }
}

/// <summary>一条状态流转规则的声明。</summary>
public sealed record StateTransitionRule<TState>(
    TState From,
    string Trigger,
    TState To,
    IReadOnlyCollection<string>? AllowedRoles = null,
    bool RequireReason = false,
    bool RequireEvidence = false,
    bool RequireCollectRecord = false)
    where TState : struct, Enum
{
    public bool IsStateChanging => !EqualityComparer<TState>.Default.Equals(From, To);
}

/// <summary>通过校验后生成的状态流转事实：操作人、时间、原因、前后状态、证据、关联记录、追踪号。</summary>
public sealed record StateTransitionRecord<TState>(
    string EntityType,
    string? EntityKey,
    string Trigger,
    TState From,
    TState To,
    string Actor,
    DateTimeOffset OccurredAtUtc,
    string? Reason,
    string? Evidence,
    string? CollectRecordMonthKey,
    long? CollectRecordId,
    string Source,
    TraceId? Trace)
    where TState : struct, Enum
{
    public string? CollectRecordKey
        => CollectRecordMonthKey is { Length: > 0 } monthKey && CollectRecordId is > 0
            ? $"{monthKey}:{CollectRecordId.Value}"
            : null;

    /// <summary>可直接追加到审计日志 NewValue 的稳定 JSON 形状。</summary>
    public string ToAuditJson() => JsonSerializer.Serialize(new
    {
        entityType = EntityType,
        entityKey = EntityKey,
        trigger = Trigger,
        from = From.ToString(),
        to = To.ToString(),
        actor = Actor,
        occurredAtUtc = OccurredAtUtc.UtcDateTime.ToString("O"),
        reason = Reason,
        evidence = Evidence,
        collectRecord = CollectRecordKey,
        source = Source,
        traceId = Trace?.ToString()
    });
}

/// <summary>
/// 通用状态机：唯一职责是按流转表校验非法转换、角色、原因、证据、时间和采集记录关联。
/// 状态机本身不执行 IO，也不修改实体；应用层拿到 <see cref="StateTransitionRecord{TState}"/> 后再落库与审计。
/// </summary>
public sealed class StateMachine<TState>
    where TState : struct, Enum
{
    private readonly Dictionary<(TState From, string Trigger), StateTransitionRule<TState>> _rules;
    private readonly IReadOnlyList<StateTransitionRule<TState>> _ordered;

    public StateMachine(string entityType, IEnumerable<StateTransitionRule<TState>> rules)
    {
        if (string.IsNullOrWhiteSpace(entityType))
        {
            throw new ArgumentException("状态机必须声明实体类型。", nameof(entityType));
        }

        EntityType = entityType.Trim();
        _ordered = rules.ToList();
        _rules = new Dictionary<(TState, string), StateTransitionRule<TState>>();
        foreach (var rule in _ordered)
        {
            if (!Enum.IsDefined(rule.From) || !Enum.IsDefined(rule.To))
            {
                throw new ArgumentException($"状态流转规则引用了未定义状态：{rule.From} → {rule.To}");
            }

            if (string.IsNullOrWhiteSpace(rule.Trigger))
            {
                throw new ArgumentException("状态流转规则必须声明 trigger。");
            }

            var key = (rule.From, NormalizeTrigger(rule.Trigger));
            if (!_rules.TryAdd(key, rule))
            {
                throw new ArgumentException($"状态流转规则重复：{rule.From} / {rule.Trigger}");
            }
        }
    }

    public string EntityType { get; }

    public IReadOnlyList<StateTransitionRule<TState>> Rules => _ordered;

    public IReadOnlyList<TState> States
        => _ordered.SelectMany(rule => new[] { rule.From, rule.To }).Distinct().ToList();

    public bool CanTransition(TState from, string trigger)
        => _rules.ContainsKey((from, NormalizeTrigger(trigger)));

    /// <summary>
    /// 按流转表校验并返回流转事实；任何非法转换 / 缺失必填项都会抛 <see cref="StateTransitionException"/>。
    /// </summary>
    public StateTransitionRecord<TState> Transition(TState from, string trigger, StateTransitionContext context)
        => Transition(from, trigger, context, entityKey: null);

    public StateTransitionRecord<TState> Transition(
        TState from,
        string trigger,
        StateTransitionContext context,
        string? entityKey)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!Enum.IsDefined(from))
        {
            throw new StateTransitionException(EntityType, from.ToString(), trigger, $"{EntityType} 当前状态无效：{from}。");
        }

        var normalizedTrigger = NormalizeTrigger(trigger);
        if (normalizedTrigger.Length == 0)
        {
            throw new StateTransitionException(EntityType, from.ToString(), trigger, $"{EntityType} 状态流转必须声明 trigger。");
        }

        if (!_rules.TryGetValue((from, normalizedTrigger), out var rule))
        {
            var allowed = _ordered
                .Where(item => EqualityComparer<TState>.Default.Equals(item.From, from))
                .Select(item => $"{item.Trigger}→{item.To}")
                .ToList();
            var hint = allowed.Count == 0
                ? "该状态没有任何允许的后续流转"
                : $"允许的流转：{string.Join("、", allowed)}";
            throw new StateTransitionException(
                EntityType,
                from.ToString(),
                trigger,
                $"{EntityType} 不允许从 {from} 执行 {trigger}（{hint}）。");
        }

        var actor = context.Actor?.Trim() ?? "";
        if (actor.Length == 0)
        {
            throw new StateTransitionException(EntityType, from.ToString(), rule.Trigger, $"{EntityType} 状态流转必须记录操作人。");
        }

        if (actor.Length > 128)
        {
            throw new StateTransitionException(EntityType, from.ToString(), rule.Trigger, $"{EntityType} 操作人名称不能超过 128 个字符。");
        }

        if (context.OccurredAtUtc == default)
        {
            throw new StateTransitionException(EntityType, from.ToString(), rule.Trigger, $"{EntityType} 状态流转必须记录有效时间。");
        }

        if (rule.AllowedRoles is { Count: > 0 } allowedRoles)
        {
            var roles = context.Roles ?? [];
            var permitted = roles.Any(role => allowedRoles.Contains(role, StringComparer.OrdinalIgnoreCase));
            if (!permitted)
            {
                throw new StateTransitionException(
                    EntityType,
                    from.ToString(),
                    rule.Trigger,
                    $"{EntityType} 执行 {rule.Trigger} 需要角色：{string.Join(" / ", allowedRoles)}。");
            }
        }

        var reason = string.IsNullOrWhiteSpace(context.Reason) ? null : context.Reason.Trim();
        if (rule.RequireReason && reason is null)
        {
            throw new StateTransitionException(EntityType, from.ToString(), rule.Trigger, $"{EntityType} 执行 {rule.Trigger} 必须填写原因。");
        }

        var evidence = string.IsNullOrWhiteSpace(context.Evidence) ? null : context.Evidence.Trim();
        if (rule.RequireEvidence && evidence is null)
        {
            throw new StateTransitionException(EntityType, from.ToString(), rule.Trigger, $"{EntityType} 执行 {rule.Trigger} 必须提供证据或证据标识。");
        }

        var monthKey = string.IsNullOrWhiteSpace(context.CollectRecordMonthKey) ? null : context.CollectRecordMonthKey.Trim();
        if (rule.RequireCollectRecord && (monthKey is null || context.CollectRecordId is not > 0))
        {
            throw new StateTransitionException(EntityType, from.ToString(), rule.Trigger, $"{EntityType} 执行 {rule.Trigger} 必须关联采集记录（月库键 + 记录 Id）。");
        }

        if (reason?.Length > 2000 || evidence?.Length > 2000)
        {
            throw new StateTransitionException(EntityType, from.ToString(), rule.Trigger, $"{EntityType} 原因与证据说明不能超过 2000 个字符。");
        }

        var key = string.IsNullOrWhiteSpace(entityKey) ? null : entityKey.Trim();
        return new StateTransitionRecord<TState>(
            EntityType,
            key,
            rule.Trigger,
            from,
            rule.To,
            actor,
            context.OccurredAtUtc.ToUniversalTime(),
            reason,
            evidence,
            monthKey,
            context.CollectRecordId,
            context.Source?.Trim() ?? "",
            context.Trace);
    }

    private static string NormalizeTrigger(string? trigger) => trigger?.Trim() ?? "";
}
