namespace DataTrace.Application.Storage;

/// <summary>
/// 跨平台文件名清洗：Linux 上只把 '/' 和 NUL 视为非法字符，但数据目录可能随备份或安装包
/// 在 Windows 与 Linux 之间迁移，因此这里始终按 Windows 的最严格字符集处理。
/// </summary>
public static class FileNameSanitizer
{
    public static string ReplaceInvalid(string? value, char replacement = '_')
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var chars = value.Select(ch =>
            ch is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*'
                or '\0' || char.IsControl(ch)
                ? replacement
                : ch).ToArray();
        return new string(chars);
    }

    public static string Clean(string? value, string fallback = "", int maxLength = 0)
    {
        var cleaned = ReplaceInvalid(value).Trim();
        if (maxLength > 0 && cleaned.Length > maxLength)
        {
            cleaned = cleaned[..maxLength];
        }

        return cleaned.Length == 0 ? fallback : cleaned;
    }
}
