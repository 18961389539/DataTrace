namespace DataTrace.Domain.Validation;

/// <summary>
/// JSON 字段路径的写法约定。文件源工站用点位现成的「地址」列存字段路径。
/// </summary>
/// <remarks>
/// 同时支持两种写法，老配置无需迁移：
/// <list type="bullet">
/// <item><description>旧版点路径 <c>a.b.c</c>：逐层进入对象，字段名里不能有点、空白或方括号；</description></item>
/// <item><description>新版 JSON Pointer（RFC 6901）<c>/a/b</c>：以 <c>/</c> 开头，用 <c>~1</c> 转义 <c>/</c>、
/// 用 <c>~0</c> 转义 <c>~</c>，支持特殊字符字段名和数组下标（如 <c>/items/0/force</c>）。</description></item>
/// </list>
/// 只做形状校验，不校验字段是否真的存在 —— 文件由设备一件一覆写，
/// 配错的字段名只会在采集时暴露，界面能做的只是把明显写歪的拦住。
/// </remarks>
public static class JsonFieldRules
{
    /// <summary>字段路径的层数上限，防止把一整串无关的东西填进来。</summary>
    public const int MaxDepth = 8;

    /// <summary>路径长度上限（字符）。</summary>
    public const int MaxLength = 128;

    /// <summary>路径是否采用新版 JSON Pointer 写法（以 <c>/</c> 开头）。</summary>
    public static bool IsPointer(string? path)
        => !string.IsNullOrWhiteSpace(path) && path.Trim().StartsWith('/');

    /// <summary>
    /// 解析 JSON Pointer（RFC 6901）为未转义的路径段。返回 false 时 <paramref name="error"/> 说明写法问题。
    /// </summary>
    public static bool TryParsePointer(string? pointer, out IReadOnlyList<string> tokens, out string? error)
    {
        tokens = [];
        error = null;
        if (string.IsNullOrWhiteSpace(pointer))
        {
            error = "JSON 字段不能为空";
            return false;
        }

        if (!pointer.StartsWith('/'))
        {
            error = "JSON Pointer 必须以 / 开头";
            return false;
        }

        var rawTokens = pointer[1..].Split('/');
        var parsed = new List<string>(rawTokens.Length);
        foreach (var raw in rawTokens)
        {
            if (!TryUnescapeToken(raw, out var token))
            {
                error = "JSON Pointer 的 ~ 转义无效：~ 后只能是 0（~0 表示 ~）或 1（~1 表示 /）";
                return false;
            }

            parsed.Add(token);
        }

        if (parsed.Count > MaxDepth)
        {
            error = $"JSON 字段最多 {MaxDepth} 层（JSON Pointer 最多 {MaxDepth} 段）";
            return false;
        }

        tokens = parsed;
        return true;
    }

    /// <summary>转义单个 JSON Pointer 路径段：先转义 <c>~</c> 再转义 <c>/</c>。</summary>
    public static string EscapePointerToken(string? token)
        => (token ?? "").Replace("~", "~0", StringComparison.Ordinal)
            .Replace("/", "~1", StringComparison.Ordinal);

    /// <summary>把若干未转义的路径段拼成标准 JSON Pointer（如 <c>/items/0/force</c>）。</summary>
    public static string BuildPointer(IEnumerable<string> tokens)
        => "/" + string.Join('/', tokens.Select(EscapePointerToken));

    private static bool TryUnescapeToken(string raw, out string token)
    {
        if (!raw.Contains('~'))
        {
            token = raw;
            return true;
        }

        var builder = new System.Text.StringBuilder(raw.Length);
        for (var i = 0; i < raw.Length; i++)
        {
            var c = raw[i];
            if (c != '~')
            {
                builder.Append(c);
                continue;
            }

            if (i + 1 >= raw.Length)
            {
                token = "";
                return false;
            }

            var escaped = raw[++i];
            if (escaped == '0')
            {
                builder.Append('~');
            }
            else if (escaped == '1')
            {
                builder.Append('/');
            }
            else
            {
                token = "";
                return false;
            }
        }

        token = builder.ToString();
        return true;
    }

    /// <summary>
    /// 字段路径校验。返回 null 表示可用。
    /// </summary>
    /// <remarks>
    /// 大小写敏感（JSON 属性名本来就大小写敏感）。旧版 <c>a.b.c</c> 继续按对象逐层解析；
    /// 需要数组下标或字段名含点、斜杠、空白、方括号等特殊字符时，用 JSON Pointer（如 <c>/items/0/force</c>）。
    /// </remarks>
    public static string? Error(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "JSON 字段不能为空";
        }

        var text = path.Trim();
        if (text.Length > MaxLength)
        {
            return $"JSON 字段不能超过 {MaxLength} 个字符";
        }

        if (text.StartsWith('/'))
        {
            return TryParsePointer(text, out _, out var pointerError) ? null : pointerError;
        }

        if (text.Contains('[') || text.Contains(']'))
        {
            return "JSON 字段不支持数组下标，只能逐层写对象里的字段名（如 force.peak）；数组请用 JSON Pointer（如 /items/0/force）";
        }

        if (text.StartsWith('.') || text.EndsWith('.'))
        {
            return "JSON 字段的层级分隔符 . 不能出现在开头或结尾";
        }

        var segments = text.Split('.');
        if (segments.Length > MaxDepth)
        {
            return $"JSON 字段最多 {MaxDepth} 层（{MaxDepth} 个用 . 分隔的字段名）";
        }

        if (segments.Any(s => s.Length == 0))
        {
            return "JSON 字段里不能出现连续的两个 .";
        }

        if (segments.Any(s => s.Any(char.IsWhiteSpace)))
        {
            return "JSON 字段名不能包含空白字符；含空白或特殊字符的字段请用 JSON Pointer（如 /a b）";
        }

        return null;
    }
}
