namespace DataTrace.Application.Reporting;

/// <summary>模板化报表的固定区段与顺序。PDF、页面与测试共用这一份顺序定义。</summary>
public static class ReportTemplateSections
{
    public const string Title = "标题区";
    public const string Query = "查询条件";
    public const string Kpi = "KPI 区";
    public const string Trend = "趋势区";
    public const string Anomaly = "异常区";
    public const string Detail = "明细区";
    public const string Audit = "审计区";

    public static IReadOnlyList<string> Ordered { get; } =
    [
        Title,
        Query,
        Kpi,
        Trend,
        Anomaly,
        Detail,
        Audit
    ];
}

/// <summary>
/// 报告模板：支持客户 Logo、工厂名称、设备名称与自定义页脚；其余区段顺序由 <see cref="ReportTemplateSections"/> 固定。
/// </summary>
public sealed record ReportTemplate
{
    public string ReportTitle { get; init; } = "质检报告";

    /// <summary>客户 Logo 的原始字节；为空时标题区只显示文字标识。</summary>
    public byte[]? CustomerLogo { get; init; }

    /// <summary>Logo 的替代文本（无 Logo 或无法显示时使用）。</summary>
    public string CustomerName { get; init; } = "";

    public string FactoryName { get; init; } = "";

    public string EquipmentName { get; init; } = "";

    public string FooterText { get; init; } = "";

    public bool HasLogo => CustomerLogo is { Length: > 0 };

    public string EffectiveTitle => string.IsNullOrWhiteSpace(ReportTitle) ? "质检报告" : ReportTitle.Trim();

    /// <summary>标题区主体（工厂/站点名）；空则退回 DataTrace。</summary>
    public string EffectiveFactory => string.IsNullOrWhiteSpace(FactoryName) ? "DataTrace" : FactoryName.Trim();

    /// <summary>设备/产线名称；未填写时明确写出，避免标题区看起来像少了字段。</summary>
    public string EffectiveEquipment => string.IsNullOrWhiteSpace(EquipmentName) ? "未填写设备" : EquipmentName.Trim();

    public string EffectiveFooter => string.IsNullOrWhiteSpace(FooterText)
        ? "DataTrace 报表"
        : FooterText.Trim();

    /// <summary>标题区主标题：工厂名 + 报告标题，默认与旧版一致（DataTrace 质检报告）。</summary>
    public string EffectiveHeading => $"{EffectiveFactory} {EffectiveTitle}";

    public static ReportTemplate Default { get; } = new();
}
