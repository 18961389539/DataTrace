namespace DataTrace.Application.Configuration;

/// <summary>配置变更影响级别：显示名/备注可直接保存，其余影响采集或判定的变更需要确认或双人审核。</summary>
public enum ConfigurationChangeImpactLevel
{
    Direct = 0,
    Review = 1
}

/// <summary>
/// 一次配置变更的影响评估：级别、原因、受影响工站、在制件数、生效时机与逐项前后值。
/// 页面确认框、常规保存入口和发布校验共用同一口径。
/// </summary>
public sealed record ConfigurationChangeAssessment(
    ConfigurationChangeImpactLevel Level,
    bool RequiresDualReview,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<string> AffectedStations,
    int InProgressCount,
    string EffectiveTiming,
    IReadOnlyList<ConfigurationChangeItem> Changes)
{
    public bool IsDirect => Level == ConfigurationChangeImpactLevel.Direct;

    public string LevelText => RequiresDualReview ? "高影响变更（需双人审核）" : IsDirect ? "低影响变更（可直接保存）" : "高影响变更（需确认）";

    public string DescribeChanges()
    {
        if (Changes.Count == 0)
        {
            return "无配置差异";
        }

        return string.Join("；", Changes.Take(8).Select(change =>
        {
            var before = string.IsNullOrWhiteSpace(change.Before) ? "—" : change.Before;
            var after = string.IsNullOrWhiteSpace(change.After) ? "—" : change.After;
            return change.ChangeKind == ConfigurationChangeItem.Modified
                ? $"{change.DisplayName}（{change.Path}）：{before} → {after}"
                : $"{change.DisplayName}（{change.Path}）：{(change.ChangeKind == ConfigurationChangeItem.Added ? "新增" : "删除")} {after ?? before}";
        }));
    }
}

/// <summary>按变更内容分级：只有显示名和备注允许直接保存，其余结构、地址、限值和删除动作均需确认。</summary>
public static class ConfigurationChangeClassifier
{
    private static readonly HashSet<string> DirectFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "name",
        "remark",
        "description"
    };

    public static ConfigurationChangeAssessment Classify(
        ConfigurationPreview preview,
        ConfigurationDualReviewPolicy? policy = null)
    {
        ArgumentNullException.ThrowIfNull(preview);
        policy ??= ConfigurationDualReviewPolicy.Production;
        var changes = preview.Changes;
        var reasons = new List<string>();
        var highImpact = false;

        if (changes.Count == 0)
        {
            return new ConfigurationChangeAssessment(
                ConfigurationChangeImpactLevel.Direct,
                false,
                [],
                preview.Impact.AffectedStations,
                preview.Impact.ActivePallets.Count,
                EffectiveTiming(preview),
                changes);
        }

        foreach (var change in changes)
        {
            var field = FieldOf(change.Path);
            var isDirectField = change.ChangeKind == ConfigurationChangeItem.Modified
                && DirectFields.Contains(field)
                && change.EntityType is not "SystemSettings";
            if (isDirectField)
            {
                continue;
            }

            highImpact = true;
            var reason = DescribeReason(change, field);
            if (!reasons.Contains(reason, StringComparer.Ordinal))
            {
                reasons.Add(reason);
            }
        }

        if (!highImpact)
        {
            return new ConfigurationChangeAssessment(
                ConfigurationChangeImpactLevel.Direct,
                false,
                [],
                preview.Impact.AffectedStations,
                preview.Impact.ActivePallets.Count,
                EffectiveTiming(preview),
                changes);
        }

        var level = ConfigurationChangeImpactLevel.Review;
        var requiresDualReview = policy.Enabled;
        return new ConfigurationChangeAssessment(
            level,
            requiresDualReview,
            reasons,
            preview.Impact.AffectedStations,
            preview.Impact.ActivePallets.Count,
            EffectiveTiming(preview),
            changes);
    }

    public static string EffectiveTiming(ConfigurationPreview preview)
    {
        if (preview.RequiresCollectionStop)
        {
            return "需先停用采集，发布后生效";
        }

        if (preview.Impact.AffectsInProgressPallets)
        {
            return "保存后下发，新件/下一次采集生效；在制件继续沿用首站冻结快照";
        }

        return "保存后热更新，下一轮采集生效";
    }

    private static string FieldOf(string path)
    {
        var last = path.Split('.', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? path;
        var bracket = last.IndexOf('[');
        if (bracket > 0)
        {
            last = last[..bracket];
        }

        return last;
    }

    private static string DescribeReason(ConfigurationChangeItem change, string field)
    {
        if (change.ChangeKind == ConfigurationChangeItem.Removed)
        {
            return change.EntityType == "TagDefinition" ? "删除点位" : $"删除{change.EntityType}";
        }

        if (change.ChangeKind == ConfigurationChangeItem.Added)
        {
            return change.EntityType == "TagDefinition" ? "新增点位" : $"新增{change.EntityType}";
        }

        if (change.EntityType == "PlcConnection")
        {
            return "PLC 连接变更";
        }

        if (field.Equals("isFirstStation", StringComparison.OrdinalIgnoreCase)
            || field.Equals("isLastStation", StringComparison.OrdinalIgnoreCase))
        {
            return "首末站角色变更";
        }

        if (field.Contains("Limit", StringComparison.OrdinalIgnoreCase)
            || field.Equals("targetValue", StringComparison.OrdinalIgnoreCase)
            || change.EntityType is "RecipeLimit" or "TagDefaultLimit" or "EffectiveLimit")
        {
            return "上下限/判定限值变更";
        }

        if (field.Equals("address", StringComparison.OrdinalIgnoreCase)
            || field.EndsWith("Address", StringComparison.OrdinalIgnoreCase)
            || field.Equals("triggerValue", StringComparison.OrdinalIgnoreCase)
            || field.Equals("plcConnectionId", StringComparison.OrdinalIgnoreCase))
        {
            return "握手/点位地址变更";
        }

        if (change.EntityType is "Station" or "StationSettings")
        {
            return "工站拓扑/采集配置变更";
        }

        if (change.EntityType is "Recipe" or "RecipeLimit" or "EffectiveLimit")
        {
            return "型号/限值变更";
        }

        return $"{change.EntityType} 变更";
    }
}

/// <summary>高影响变更未经过双人审核时阻止直接发布，并携带完整影响明细供界面提示。</summary>
public sealed class ConfigurationReviewRequiredException : ConfigurationReviewException
{
    public ConfigurationReviewRequiredException(ConfigurationChangeAssessment assessment, string? message = null)
        : base(message ?? BuildMessage(assessment))
    {
        Assessment = assessment;
    }

    public ConfigurationChangeAssessment Assessment { get; }

    private static string BuildMessage(ConfigurationChangeAssessment assessment)
    {
        var reasons = assessment.Reasons.Count == 0 ? "高影响配置变更" : string.Join("、", assessment.Reasons);
        var stations = assessment.AffectedStations.Count == 0 ? "无" : string.Join("、", assessment.AffectedStations);
        return $"该变更需要双人审核后才能发布：{reasons}；受影响工站：{stations}；在制件数：{assessment.InProgressCount}；" +
               $"生效时机：{assessment.EffectiveTiming}；变更明细：{assessment.DescribeChanges()}";
    }
}
