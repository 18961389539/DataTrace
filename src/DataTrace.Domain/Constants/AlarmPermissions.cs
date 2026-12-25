using DataTrace.Domain.Enums;

namespace DataTrace.Domain.Constants;

/// <summary>报警模块需要授权判断的操作。矩阵只在这里定义一次，菜单、后端、MCP 与帮助文案共用。</summary>
public enum AlarmOperation
{
    /// <summary>查看报警。</summary>
    View = 0,

    /// <summary>接手报警（含开始处理、升级等处置动作的入口权限）。</summary>
    Acknowledge = 1,

    /// <summary>关闭报警。</summary>
    Close = 2,

    /// <summary>抑制报警。</summary>
    Suppress = 3,

    /// <summary>修改报警规则（工站报警条目、报警限值等配置）。</summary>
    ModifyRules = 4,

    /// <summary>删除报警记录。</summary>
    DeleteRecords = 5
}

/// <summary>某角色对某操作的定义级别：禁止 / 受限（满足条件才允许）/ 允许。</summary>
public enum AlarmPermissionLevel
{
    Denied = 0,
    Restricted = 1,
    Allowed = 2
}

/// <summary>
/// 判断受限权限所需的现场事实。角色矩阵之外，受限场景还要检查操作人、当前状态、操作原因与抑制时长。
/// </summary>
public sealed record AlarmPermissionFacts
{
    public string Actor { get; init; } = "";

    /// <summary>报警当前接手人（Takeover owner）。</summary>
    public string? AcknowledgedBy { get; init; }

    public AlarmIncidentState Status { get; init; } = AlarmIncidentState.Raised;

    /// <summary>本次操作是否提供了非空原因。</summary>
    public bool HasReason { get; init; }

    /// <summary>抑制时长；未填写时按尝试抑制处理。</summary>
    public TimeSpan? SuppressFor { get; init; }
}

/// <summary>授权结果；拒绝时带回可展示的原因。</summary>
public sealed record AlarmPermissionDecision(bool Allowed, AlarmPermissionLevel Level, string? DenialReason = null)
{
    public static AlarmPermissionDecision Permit(AlarmPermissionLevel level) => new(true, level);

    public static AlarmPermissionDecision Deny(AlarmPermissionLevel level, string reason) => new(false, level, reason);
}

/// <summary>
/// 报警处置权限矩阵的唯一出处：
/// 查看=操作员/工程师/管理员/访客；接手=操作员/工程师/管理员；
/// 关闭=操作员受限/工程师/管理员；抑制=操作员禁止/工程师受限/管理员；
/// 修改规则=工程师/管理员；删除记录=所有角色禁止。
/// <para>受限说明：操作员只能关闭本人接手且条件已恢复的报警；工程师抑制必须填写原因且不超过 24 小时。</para>
/// </summary>
public static class AlarmPermissions
{
    /// <summary>工程师单次抑制的最长时长。</summary>
    public static readonly TimeSpan EngineerMaxSuppressDuration = TimeSpan.FromHours(24);

    private static readonly IReadOnlyDictionary<AlarmOperation, IReadOnlyDictionary<string, AlarmPermissionLevel>> Matrix =
        new Dictionary<AlarmOperation, IReadOnlyDictionary<string, AlarmPermissionLevel>>
        {
            [AlarmOperation.View] = new Dictionary<string, AlarmPermissionLevel>(StringComparer.Ordinal)
            {
                [AppRoles.Operator] = AlarmPermissionLevel.Allowed,
                [AppRoles.Engineer] = AlarmPermissionLevel.Allowed,
                [AppRoles.Administrator] = AlarmPermissionLevel.Allowed,
                [AppRoles.Viewer] = AlarmPermissionLevel.Allowed
            },
            [AlarmOperation.Acknowledge] = new Dictionary<string, AlarmPermissionLevel>(StringComparer.Ordinal)
            {
                [AppRoles.Operator] = AlarmPermissionLevel.Allowed,
                [AppRoles.Engineer] = AlarmPermissionLevel.Allowed,
                [AppRoles.Administrator] = AlarmPermissionLevel.Allowed,
                [AppRoles.Viewer] = AlarmPermissionLevel.Denied
            },
            [AlarmOperation.Close] = new Dictionary<string, AlarmPermissionLevel>(StringComparer.Ordinal)
            {
                [AppRoles.Operator] = AlarmPermissionLevel.Restricted,
                [AppRoles.Engineer] = AlarmPermissionLevel.Allowed,
                [AppRoles.Administrator] = AlarmPermissionLevel.Allowed,
                [AppRoles.Viewer] = AlarmPermissionLevel.Denied
            },
            [AlarmOperation.Suppress] = new Dictionary<string, AlarmPermissionLevel>(StringComparer.Ordinal)
            {
                [AppRoles.Operator] = AlarmPermissionLevel.Denied,
                [AppRoles.Engineer] = AlarmPermissionLevel.Restricted,
                [AppRoles.Administrator] = AlarmPermissionLevel.Allowed,
                [AppRoles.Viewer] = AlarmPermissionLevel.Denied
            },
            [AlarmOperation.ModifyRules] = new Dictionary<string, AlarmPermissionLevel>(StringComparer.Ordinal)
            {
                [AppRoles.Operator] = AlarmPermissionLevel.Denied,
                [AppRoles.Engineer] = AlarmPermissionLevel.Allowed,
                [AppRoles.Administrator] = AlarmPermissionLevel.Allowed,
                [AppRoles.Viewer] = AlarmPermissionLevel.Denied
            },
            [AlarmOperation.DeleteRecords] = new Dictionary<string, AlarmPermissionLevel>(StringComparer.Ordinal)
            {
                [AppRoles.Operator] = AlarmPermissionLevel.Denied,
                [AppRoles.Engineer] = AlarmPermissionLevel.Denied,
                [AppRoles.Administrator] = AlarmPermissionLevel.Denied,
                [AppRoles.Viewer] = AlarmPermissionLevel.Denied
            }
        };

    /// <summary>仅按角色判断原始档位，不评估受限条件；用于菜单显示与界面入口提示。</summary>
    public static AlarmPermissionLevel LevelFor(AlarmOperation operation, IReadOnlyCollection<string>? roles)
    {
        if (roles is null || roles.Count == 0 || !Matrix.TryGetValue(operation, out var byRole))
        {
            return AlarmPermissionLevel.Denied;
        }

        var best = AlarmPermissionLevel.Denied;
        foreach (var role in roles)
        {
            if (role is null) continue;
            if (byRole.TryGetValue(role.Trim(), out var level) && level > best)
            {
                best = level;
            }
        }

        return best;
    }

    /// <summary>角色是否至少具备尝试该操作的资格（允许或受限）。菜单/按钮显隐只调用这一入口。</summary>
    public static bool MayAttempt(AlarmOperation operation, IReadOnlyCollection<string>? roles)
        => LevelFor(operation, roles) != AlarmPermissionLevel.Denied;

    /// <summary>该操作至少需要哪些角色（允许或受限），供后端身份复核复用。</summary>
    public static IReadOnlyList<string> RolesFor(AlarmOperation operation)
        => Matrix.TryGetValue(operation, out var byRole)
            ? byRole.Where(pair => pair.Value != AlarmPermissionLevel.Denied)
                .Select(pair => pair.Key)
                .ToArray()
            : [];

    /// <summary>完整权限判定：角色档位 + 受限条件。后端写入、MCP 调用与界面按钮禁用必须调用它。</summary>
    public static AlarmPermissionDecision Evaluate(
        AlarmOperation operation,
        IReadOnlyCollection<string>? roles,
        AlarmPermissionFacts? facts = null)
    {
        var level = LevelFor(operation, roles);
        if (level == AlarmPermissionLevel.Denied)
        {
            return AlarmPermissionDecision.Deny(level, DenyReason(operation));
        }

        if (level == AlarmPermissionLevel.Allowed)
        {
            if (operation == AlarmOperation.Suppress && facts is not null)
            {
                if (!facts.HasReason)
                {
                    return AlarmPermissionDecision.Deny(level, "暂挂/抑制报警必须填写原因。");
                }

                if (facts.SuppressFor is not { } duration || duration <= TimeSpan.Zero)
                {
                    return AlarmPermissionDecision.Deny(level, "暂挂/抑制报警必须指定有效的失效时间。");
                }
            }

            return AlarmPermissionDecision.Permit(level);
        }

        facts ??= new AlarmPermissionFacts();
        return operation switch
        {
            AlarmOperation.Close => EvaluateRestrictedClose(facts),
            AlarmOperation.Suppress => EvaluateRestrictedSuppress(facts),
            _ => AlarmPermissionDecision.Deny(AlarmPermissionLevel.Restricted, $"操作 {operation} 需要补充授权条件。")
        };
    }

    /// <summary>受限关闭（操作员）：仅限本人接手且已恢复的报警，并且必须填写关闭原因。</summary>
    private static AlarmPermissionDecision EvaluateRestrictedClose(AlarmPermissionFacts facts)
    {
        if (string.IsNullOrWhiteSpace(facts.Actor)
            || !string.Equals(facts.AcknowledgedBy, facts.Actor, StringComparison.OrdinalIgnoreCase))
        {
            return AlarmPermissionDecision.Deny(AlarmPermissionLevel.Restricted,
                "操作员只能关闭本人接手的报警，不能关闭他人接手或尚未接手的报警。");
        }

        if (facts.Status != AlarmIncidentState.Recovered)
        {
            return AlarmPermissionDecision.Deny(AlarmPermissionLevel.Restricted,
                "操作员只能关闭条件已恢复的报警；仍在发生的报警需先解除或由工程师/管理员处理。");
        }

        if (!facts.HasReason)
        {
            return AlarmPermissionDecision.Deny(AlarmPermissionLevel.Restricted, "关闭报警必须填写关闭原因。");
        }

        return AlarmPermissionDecision.Permit(AlarmPermissionLevel.Restricted);
    }

    /// <summary>受限抑制（工程师）：必须填写原因，且单次抑制不超过 24 小时。</summary>
    private static AlarmPermissionDecision EvaluateRestrictedSuppress(AlarmPermissionFacts facts)
    {
        if (!facts.HasReason)
        {
            return AlarmPermissionDecision.Deny(AlarmPermissionLevel.Restricted, "工程师抑制报警必须填写原因。");
        }

        if (facts.SuppressFor is not { } duration || duration <= TimeSpan.Zero)
        {
            return AlarmPermissionDecision.Deny(AlarmPermissionLevel.Restricted, "工程师抑制报警必须指定有效时长。");
        }

        if (duration > EngineerMaxSuppressDuration)
        {
            return AlarmPermissionDecision.Deny(AlarmPermissionLevel.Restricted,
                $"工程师单次抑制不能超过 {EngineerMaxSuppressDuration.TotalHours:0} 小时；更长时间请由管理员操作。");
        }

        return AlarmPermissionDecision.Permit(AlarmPermissionLevel.Restricted);
    }

    private static string DenyReason(AlarmOperation operation) => operation switch
    {
        AlarmOperation.View => "当前账号没有查看报警的权限。",
        AlarmOperation.Acknowledge => "当前账号是访客或未分配角色，只能查看，不能接手报警。",
        AlarmOperation.Close => "当前账号没有关闭报警的权限。",
        AlarmOperation.Suppress => "当前账号没有抑制报警的权限。",
        AlarmOperation.ModifyRules => "只有工程师或管理员可以修改报警规则。",
        AlarmOperation.DeleteRecords => "系统不允许删除报警记录；报警只能恢复并关闭以保留追溯。",
        _ => "当前账号没有执行该报警操作的权限。"
    };

    /// <summary>
    /// 帮助文案使用的同一份矩阵摘要。界面帮助、角色说明与测试都从这里取字，避免另写一份权限表。
    /// </summary>
    public static string DescribeForHelp()
        => "查看：操作员/工程师/管理员/访客；接手：操作员/工程师/管理员；"
           + "关闭：工程师/管理员，操作员受限（仅本人已接手且已恢复并填写原因）；"
           + "抑制：管理员，工程师受限（须填写原因且不超过 24 小时），操作员不可；"
           + "修改报警规则：工程师/管理员；删除报警记录：所有角色均不可。";

    /// <summary>单个角色在报警模块的权限摘要，供角色提示与帮助复用。</summary>
    public static string DescribeRole(string? role)
    {
        var roles = string.IsNullOrWhiteSpace(role) ? Array.Empty<string>() : new[] { role };
        var parts = new List<string>();
        if (MayAttempt(AlarmOperation.View, roles)) parts.Add("查看");
        if (MayAttempt(AlarmOperation.Acknowledge, roles)) parts.Add("接手");
        var close = LevelFor(AlarmOperation.Close, roles);
        if (close == AlarmPermissionLevel.Allowed) parts.Add("关闭");
        else if (close == AlarmPermissionLevel.Restricted) parts.Add("关闭（受限）");
        var suppress = LevelFor(AlarmOperation.Suppress, roles);
        if (suppress == AlarmPermissionLevel.Allowed) parts.Add("抑制");
        else if (suppress == AlarmPermissionLevel.Restricted) parts.Add("抑制（受限）");
        if (MayAttempt(AlarmOperation.ModifyRules, roles)) parts.Add("修改报警规则");
        return parts.Count == 0 ? "无报警操作权限" : string.Join("、", parts);
    }
}
