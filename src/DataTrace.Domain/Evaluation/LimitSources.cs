namespace DataTrace.Domain.Evaluation;

/// <summary>判定时生效限值的来源标识，落库到 TagValue.LimitSource 供历史明细解释。</summary>
public static class LimitSources
{
    public const string TagDefault = "点位默认";
    public const string RecipeOverride = "型号覆盖";
    public const string FrozenSnapshot = "冻结快照";
    public const string None = "未配置";
    public const string NotApplicable = "不适用";
    public const string HistoricalUnrecorded = "历史未记录";

    public static string Display(string? source)
        => string.IsNullOrWhiteSpace(source) ? HistoricalUnrecorded : source;
}
