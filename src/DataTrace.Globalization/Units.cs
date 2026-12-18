namespace DataTrace.Globalization;

/// <summary>
/// 界面与导出共用的单位文案。单位本身保持英文缩写或统一中文名，避免页面里散落裸字符串。
/// </summary>
public static class Units
{
    public const string Label = "单位";
    public const string Unknown = "单位未知";
    public const string Milliseconds = "ms";
    public const string Seconds = "秒";
    public const string Minutes = "分钟";
    public const string Hours = "小时";
    public const string Bytes = "B";
    public const string Kilobytes = "KB";
    public const string Megabytes = "MB";
    public const string Gigabytes = "GB";
    public const string Pieces = "件";
    public const string Percent = "%";
    public const string Millimeter = "mm";

    /// <summary>“单位 MPa”这类前缀写法，统一中间留一个空格。</summary>
    public static string Prefix(string unit) => $"{Label} {unit}";

    public static string Parenthesized(string unit) => $"（{Label} {unit}）";
}
