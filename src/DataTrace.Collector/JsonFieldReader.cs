using System.Globalization;
using System.Text.Json;
using DataTrace.Domain.Validation;

namespace DataTrace.Collector;

/// <summary>
/// 文件源点位的取值口径：从设备写下的 JSON 里按字段路径取一个数或一段文本。
/// </summary>
/// <remarks>
/// <para>
/// 路径兼容两套写法：旧配置的 <c>a.b.c</c> 仍按对象逐层解析；以 <c>/</c> 开头的新配置按
/// RFC 6901 JSON Pointer 解析（如 <c>/Pressure.Value</c>、<c>/items/0/force</c>），
/// 支持特殊字符字段名（<c>~1</c> 表示 <c>/</c>、<c>~0</c> 表示 <c>~</c>）与数组下标。
/// </para>
/// <para>
/// 只认「数字」或「数字串」，<b>不认单位、不套 PLC 缩放系数</b>：
/// 文件里的值已经是工程量，而带单位的文本（"12 kN"）本该是配置错字段，
/// 静默按前缀解析出一个数比直接取不到更危险。
/// </para>
/// </remarks>
public static class JsonFieldReader
{
    /// <summary>
    /// 按字段路径取值；路径写错、中途类型不匹配或目标属性重名（存在歧义）都返回 false。
    /// </summary>
    public static bool TryResolve(JsonElement root, string fieldPath, out JsonElement value)
    {
        value = default;
        if (root.ValueKind != JsonValueKind.Object || string.IsNullOrWhiteSpace(fieldPath))
        {
            return false;
        }

        // 以 / 开头的按 JSON Pointer 解析；不 Trim 原始指针，避免把字段名末尾的空格裁掉。
        var rawPointer = fieldPath.StartsWith('/') ? fieldPath : fieldPath.Trim();
        if (rawPointer.StartsWith('/'))
        {
            if (!JsonFieldRules.TryParsePointer(rawPointer, out var tokens, out _))
            {
                return false;
            }

            var current = root;
            foreach (var token in tokens)
            {
                if (!TryStep(current, token, out var next))
                {
                    return false;
                }

                current = next;
            }

            value = current;
            return true;
        }

        // 旧版点路径：与历史实现完全一致，逐层进入对象。
        var legacy = root;
        foreach (var segment in fieldPath.Trim().Split('.'))
        {
            if (!TryStep(legacy, segment, out var next))
            {
                return false;
            }

            legacy = next;
        }

        value = legacy;
        return true;
    }

    /// <summary>取数值：JSON 数字或数字串都行；其它类型（含 null、bool、对象、数组）一律算取不到。</summary>
    public static bool TryReadNumeric(JsonElement root, string fieldPath, out double value)
    {
        value = 0;
        if (!TryResolve(root, fieldPath, out var element))
        {
            return false;
        }

        return element.ValueKind switch
        {
            JsonValueKind.Number => element.TryGetDouble(out value),
            JsonValueKind.String => double.TryParse(
                element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value),
            _ => false
        };
    }

    /// <summary>取文本：字符串原样返回；数字/布尔按原文返回（避免"读到 12 变成 12.0"）。</summary>
    public static bool TryReadText(JsonElement root, string fieldPath, out string text)
    {
        text = "";
        if (!TryResolve(root, fieldPath, out var element))
        {
            return false;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                text = element.GetString() ?? "";
                return true;
            case JsonValueKind.Number:
            case JsonValueKind.True:
            case JsonValueKind.False:
                text = element.GetRawText();
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// 检测 JSON 任意层级/数组元素中的重复属性名。返回 true 时给出首个重复属性的 JSON Pointer 与属性名。
    /// </summary>
    /// <remarks>
    /// 重复属性名在 RFC 8259 中没有确定取值语义（常见实现取最后一个），会让字段选择与正式采集产生歧义；
    /// 配置期探针与正式采集都先做这项检查。
    /// </remarks>
    public static bool TryFindDuplicateProperty(JsonElement root, out string pointer, out string name)
    {
        pointer = "";
        name = "";
        return FindDuplicate(root, [], out pointer, out name);
    }

    private static bool FindDuplicate(
        JsonElement element,
        List<string> tokens,
        out string pointer,
        out string name)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            // 先查本层重名：同一对象里出现两次同名属性，即使各自还有子节点也已经无法确定取值。
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!seen.Add(property.Name))
                {
                    tokens.Add(property.Name);
                    pointer = JsonFieldRules.BuildPointer(tokens);
                    name = property.Name;
                    tokens.RemoveAt(tokens.Count - 1);
                    return true;
                }
            }

            foreach (var property in element.EnumerateObject())
            {
                tokens.Add(property.Name);
                var found = FindDuplicate(property.Value, tokens, out pointer, out name);
                tokens.RemoveAt(tokens.Count - 1);
                if (found)
                {
                    return true;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var item in element.EnumerateArray())
            {
                tokens.Add(index.ToString(CultureInfo.InvariantCulture));
                var found = FindDuplicate(item, tokens, out pointer, out name);
                tokens.RemoveAt(tokens.Count - 1);
                if (found)
                {
                    return true;
                }

                index++;
            }
        }

        pointer = "";
        name = "";
        return false;
    }

    private static bool TryStep(JsonElement current, string token, out JsonElement next)
    {
        switch (current.ValueKind)
        {
            case JsonValueKind.Object:
                return TryGetUniqueProperty(current, token, out next);
            case JsonValueKind.Array:
                if (TryParseArrayIndex(token, current.GetArrayLength(), out var index))
                {
                    next = current[index];
                    return true;
                }

                break;
        }

        next = default;
        return false;
    }

    /// <summary>对象里同名属性出现多次时拒绝取值：选中的到底是哪一个无法证明。</summary>
    private static bool TryGetUniqueProperty(JsonElement obj, string name, out JsonElement value)
    {
        value = default;
        var found = false;
        foreach (var property in obj.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.Ordinal))
            {
                continue;
            }

            if (found)
            {
                value = default;
                return false;
            }

            found = true;
            value = property.Value;
        }

        return found;
    }

    /// <summary>RFC 6901 数组下标：0 或不带前导零的正整数，且必须在数组范围内。</summary>
    private static bool TryParseArrayIndex(string token, int length, out int index)
    {
        index = -1;
        if (token.Length == 0 || (token.Length > 1 && token[0] == '0'))
        {
            return false;
        }

        foreach (var c in token)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        if (!int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            || parsed < 0
            || parsed >= length)
        {
            return false;
        }

        index = parsed;
        return true;
    }
}
