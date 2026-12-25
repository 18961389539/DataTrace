using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Addresses;
using Microsoft.JSInterop;

namespace DataTrace.Web.Services;

public enum MappingConfidence
{
    High = 0,
    Medium = 1,
    Low = 2
}

public sealed record TagColumnMapping(
    string RawHeader,
    string CanonicalField,
    string DisplayLabel,
    MappingConfidence Confidence,
    string Reason,
    bool RequiresConfirmation);

public sealed class TagImportOptions
{
    public string? SheetName { get; init; }
    public PlcBrand? Brand { get; init; }
    public IReadOnlyDictionary<string, string>? ColumnOverrides { get; init; }
    public bool AutoInferMetadata { get; init; } = true;
    public bool ConfirmLowConfidence { get; init; }
}

public sealed record TagMappingTemplate(
    string Name,
    Dictionary<string, string> ColumnMappings,
    DateTime UpdatedAt);

public interface ITagMappingTemplateStore
{
    Task<IReadOnlyList<TagMappingTemplate>> ListAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(TagMappingTemplate template, CancellationToken cancellationToken = default);
    Task DeleteAsync(string name, CancellationToken cancellationToken = default);
}

public sealed class BrowserTagMappingTemplateStore : ITagMappingTemplateStore
{
    private const string StorageKey = "datatrace.tag-mapping-templates";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IJSRuntime _js;

    public BrowserTagMappingTemplateStore(IJSRuntime js) => _js = js;

    public async Task<IReadOnlyList<TagMappingTemplate>> ListAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var raw = await _js.InvokeAsync<string?>("localStorage.getItem", cancellationToken, StorageKey);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return [];
            }

            return JsonSerializer.Deserialize<List<TagMappingTemplate>>(raw, JsonOptions) ?? [];
        }
        catch (Exception)
        {
            return [];
        }
    }

    public async Task SaveAsync(TagMappingTemplate template, CancellationToken cancellationToken = default)
    {
        var list = (await ListAsync(cancellationToken)).ToList();
        list.RemoveAll(t => string.Equals(t.Name, template.Name, StringComparison.OrdinalIgnoreCase));
        list.Insert(0, template);
        await _js.InvokeVoidAsync("localStorage.setItem", cancellationToken, StorageKey,
            JsonSerializer.Serialize(list, JsonOptions));
    }

    public async Task DeleteAsync(string name, CancellationToken cancellationToken = default)
    {
        var list = (await ListAsync(cancellationToken)).ToList();
        list.RemoveAll(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
        await _js.InvokeVoidAsync("localStorage.setItem", cancellationToken, StorageKey,
            JsonSerializer.Serialize(list, JsonOptions));
    }
}

public static partial class TagSmartMapper
{
    private static readonly HashSet<string> RiskyFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "lowerlimit", "upperlimit", "warninglowerlimit", "warningupperlimit", "scale", "evaluationmode"
    };

    public static IReadOnlyList<(string Field, string Label)> AvailableFields { get; } =
    [
        ("", "忽略此列"),
        ("name", "点位名称"),
        ("address", "PLC 地址"),
        ("description", "点位描述"),
        ("datatype", "数据类型"),
        ("scale", "倍率"),
        ("offset", "偏移"),
        ("unit", "单位"),
        ("purpose", "字段用途"),
        ("evaluationmode", "判定模式"),
        ("lowerlimit", "规格下限"),
        ("upperlimit", "规格上限"),
        ("warninglowerlimit", "预警下限"),
        ("warningupperlimit", "预警上限"),
        ("targetvalue", "目标值"),
        ("length", "长度"),
        ("isrequired", "必填"),
        ("enabled", "启用"),
        ("source", "数据来源"),
        ("expression", "数学表达式"),
        ("conditionexpression", "条件采集"),
        ("calibrationjson", "多点标定"),
        ("invalidvalues", "无效值规则"),
        ("rawprecision", "原始精度"),
        ("storageprecision", "存储精度"),
        ("displayprecision", "显示精度"),
        ("stablekey", "稳定标识"),
        ("action", "操作")
    ];

    public static string FieldLabel(string canonicalField)
        => AvailableFields.FirstOrDefault(f => string.Equals(f.Field, canonicalField, StringComparison.OrdinalIgnoreCase)).Label
           ?? canonicalField;

    public static string ConfidenceLabel(MappingConfidence confidence) => confidence switch
    {
        MappingConfidence.High => "高",
        MappingConfidence.Medium => "中",
        _ => "低"
    };

    private static readonly Dictionary<string, (string Field, MappingConfidence Confidence)> AliasTable =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["名称"] = ("name", MappingConfidence.High),
            ["点位名称"] = ("name", MappingConfidence.High),
            ["变量"] = ("name", MappingConfidence.High),
            ["变量名"] = ("name", MappingConfidence.High),
            ["变量名称"] = ("name", MappingConfidence.High),
            ["信号名称"] = ("name", MappingConfidence.High),
            ["信号名"] = ("name", MappingConfidence.High),
            ["标签名"] = ("name", MappingConfidence.High),
            ["标签名称"] = ("name", MappingConfidence.High),
            ["name"] = ("name", MappingConfidence.High),
            ["tag"] = ("name", MappingConfidence.High),
            ["tagname"] = ("name", MappingConfidence.High),
            ["symbol"] = ("name", MappingConfidence.Medium),
            ["符号"] = ("name", MappingConfidence.Medium),

            ["地址"] = ("address", MappingConfidence.High),
            ["plc地址"] = ("address", MappingConfidence.High),
            ["plc 地址"] = ("address", MappingConfidence.High),
            ["软元件"] = ("address", MappingConfidence.High),
            ["软元件名"] = ("address", MappingConfidence.High),
            ["寄存器"] = ("address", MappingConfidence.High),
            ["寄存器地址"] = ("address", MappingConfidence.High),
            ["字段"] = ("address", MappingConfidence.High),
            ["地址/字段"] = ("address", MappingConfidence.High),
            ["address"] = ("address", MappingConfidence.High),
            ["addr"] = ("address", MappingConfidence.Medium),

            ["注释"] = ("description", MappingConfidence.High),
            ["中文注释"] = ("description", MappingConfidence.High),
            ["点位描述"] = ("description", MappingConfidence.High),
            ["描述"] = ("description", MappingConfidence.High),
            ["说明"] = ("description", MappingConfidence.High),
            ["点位说明"] = ("description", MappingConfidence.High),
            ["功能描述"] = ("description", MappingConfidence.High),
            ["备注"] = ("description", MappingConfidence.Medium),
            ["comment"] = ("description", MappingConfidence.High),
            ["description"] = ("description", MappingConfidence.High),
            ["desc"] = ("description", MappingConfidence.Medium),

            ["数据类型"] = ("datatype", MappingConfidence.High),
            ["数据格式"] = ("datatype", MappingConfidence.High),
            ["格式"] = ("datatype", MappingConfidence.High),
            ["类型"] = ("datatype", MappingConfidence.High),
            ["datatype"] = ("datatype", MappingConfidence.High),
            ["data type"] = ("datatype", MappingConfidence.High),
            ["type"] = ("datatype", MappingConfidence.Medium),

            ["长度"] = ("length", MappingConfidence.High),
            ["字节长度"] = ("length", MappingConfidence.Medium),
            ["length"] = ("length", MappingConfidence.High),
            ["len"] = ("length", MappingConfidence.Medium),

            ["倍率"] = ("scale", MappingConfidence.High),
            ["系数"] = ("scale", MappingConfidence.High),
            ["缩放系数"] = ("scale", MappingConfidence.High),
            ["转换系数"] = ("scale", MappingConfidence.High),
            ["比例系数"] = ("scale", MappingConfidence.Medium),
            ["缩放"] = ("scale", MappingConfidence.Medium),
            ["比例"] = ("scale", MappingConfidence.Medium),
            ["scale"] = ("scale", MappingConfidence.High),
            ["factor"] = ("scale", MappingConfidence.Medium),

            ["偏移"] = ("offset", MappingConfidence.High),
            ["偏移量"] = ("offset", MappingConfidence.High),
            ["offset"] = ("offset", MappingConfidence.High),

            ["单位"] = ("unit", MappingConfidence.High),
            ["工程单位"] = ("unit", MappingConfidence.High),
            ["单位名称"] = ("unit", MappingConfidence.High),
            ["unit"] = ("unit", MappingConfidence.High),

            ["用途"] = ("purpose", MappingConfidence.High),
            ["字段用途"] = ("purpose", MappingConfidence.High),
            ["点位用途"] = ("purpose", MappingConfidence.High),
            ["业务用途"] = ("purpose", MappingConfidence.Medium),
            ["purpose"] = ("purpose", MappingConfidence.High),

            ["判定模式"] = ("evaluationmode", MappingConfidence.High),
            ["判定方式"] = ("evaluationmode", MappingConfidence.Medium),
            ["判定类型"] = ("evaluationmode", MappingConfidence.Medium),
            ["evaluationmode"] = ("evaluationmode", MappingConfidence.High),

            ["规格下限"] = ("lowerlimit", MappingConfidence.High),
            ["下限"] = ("lowerlimit", MappingConfidence.Medium),
            ["下限值"] = ("lowerlimit", MappingConfidence.Medium),
            ["最小值"] = ("lowerlimit", MappingConfidence.Medium),
            ["lowerlimit"] = ("lowerlimit", MappingConfidence.High),
            ["min"] = ("lowerlimit", MappingConfidence.Medium),
            ["minvalue"] = ("lowerlimit", MappingConfidence.Medium),
            ["lsl"] = ("lowerlimit", MappingConfidence.Medium),

            ["规格上限"] = ("upperlimit", MappingConfidence.High),
            ["上限"] = ("upperlimit", MappingConfidence.Medium),
            ["上限值"] = ("upperlimit", MappingConfidence.Medium),
            ["最大值"] = ("upperlimit", MappingConfidence.Medium),
            ["upperlimit"] = ("upperlimit", MappingConfidence.High),
            ["max"] = ("upperlimit", MappingConfidence.Medium),
            ["maxvalue"] = ("upperlimit", MappingConfidence.Medium),
            ["usl"] = ("upperlimit", MappingConfidence.Medium),

            ["预警下限"] = ("warninglowerlimit", MappingConfidence.High),
            ["报警下限"] = ("warninglowerlimit", MappingConfidence.Medium),
            ["告警下限"] = ("warninglowerlimit", MappingConfidence.Medium),
            ["warninglowerlimit"] = ("warninglowerlimit", MappingConfidence.High),
            ["预警上限"] = ("warningupperlimit", MappingConfidence.High),
            ["报警上限"] = ("warningupperlimit", MappingConfidence.Medium),
            ["告警上限"] = ("warningupperlimit", MappingConfidence.Medium),
            ["warningupperlimit"] = ("warningupperlimit", MappingConfidence.High),
            ["目标值"] = ("targetvalue", MappingConfidence.High),
            ["标准值"] = ("targetvalue", MappingConfidence.Medium),
            ["设定值"] = ("targetvalue", MappingConfidence.Medium),
            ["targetvalue"] = ("targetvalue", MappingConfidence.High),
            ["必填"] = ("isrequired", MappingConfidence.High),
            ["是否必填"] = ("isrequired", MappingConfidence.High),
            ["isrequired"] = ("isrequired", MappingConfidence.High),
            ["启用"] = ("enabled", MappingConfidence.High),
            ["是否启用"] = ("enabled", MappingConfidence.High),
            ["enabled"] = ("enabled", MappingConfidence.High),
            ["来源"] = ("source", MappingConfidence.High),
            ["数据来源"] = ("source", MappingConfidence.High),
            ["source"] = ("source", MappingConfidence.High),
            ["表达式"] = ("expression", MappingConfidence.High),
            ["数学表达式"] = ("expression", MappingConfidence.High),
            ["公式"] = ("expression", MappingConfidence.Medium),
            ["expression"] = ("expression", MappingConfidence.High),
            ["条件采集"] = ("conditionexpression", MappingConfidence.High),
            ["条件表达式"] = ("conditionexpression", MappingConfidence.High),
            ["采集条件"] = ("conditionexpression", MappingConfidence.High),
            ["conditionexpression"] = ("conditionexpression", MappingConfidence.High),
            ["多点标定"] = ("calibrationjson", MappingConfidence.High),
            ["标定"] = ("calibrationjson", MappingConfidence.High),
            ["calibrationjson"] = ("calibrationjson", MappingConfidence.High),
            ["无效值"] = ("invalidvalues", MappingConfidence.High),
            ["无效值规则"] = ("invalidvalues", MappingConfidence.High),
            ["异常值"] = ("invalidvalues", MappingConfidence.Medium),
            ["invalidvalues"] = ("invalidvalues", MappingConfidence.High),
            ["原始精度"] = ("rawprecision", MappingConfidence.High),
            ["rawprecision"] = ("rawprecision", MappingConfidence.High),
            ["存储精度"] = ("storageprecision", MappingConfidence.High),
            ["storageprecision"] = ("storageprecision", MappingConfidence.High),
            ["显示精度"] = ("displayprecision", MappingConfidence.High),
            ["小数位数"] = ("displayprecision", MappingConfidence.High),
            ["小数位"] = ("displayprecision", MappingConfidence.High),
            ["精度"] = ("displayprecision", MappingConfidence.Medium),
            ["displayprecision"] = ("displayprecision", MappingConfidence.High),
            ["稳定标识"] = ("stablekey", MappingConfidence.High),
            ["点位编码"] = ("stablekey", MappingConfidence.Medium),
            ["点位编号"] = ("stablekey", MappingConfidence.Medium),
            ["tagcode"] = ("stablekey", MappingConfidence.Medium),
            ["id"] = ("stablekey", MappingConfidence.Low),
            ["tagid"] = ("stablekey", MappingConfidence.High),
            ["stablekey"] = ("stablekey", MappingConfidence.High),
            ["操作"] = ("action", MappingConfidence.High),
            ["动作"] = ("action", MappingConfidence.High),
            ["action"] = ("action", MappingConfidence.High)
        };

    private static readonly Dictionary<string, (string Field, MappingConfidence Confidence)> NormalizedAliasTable =
        BuildNormalizedAliasTable();

    private static Dictionary<string, (string Field, MappingConfidence Confidence)> BuildNormalizedAliasTable()
    {
        var map = new Dictionary<string, (string Field, MappingConfidence Confidence)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in AliasTable)
        {
            var normalized = NormalizeHeader(key);
            if (normalized.Length > 0 && !map.ContainsKey(normalized))
            {
                map[normalized] = value;
            }
        }

        return map;
    }

    private static string NormalizeHeader(string raw)
    {
        var builder = new StringBuilder(raw.Length);
        foreach (var ch in raw.Trim().TrimStart('\uFEFF'))
        {
            if (char.IsWhiteSpace(ch) || ch is '_' or '-' or '（' or '）' or '(' or ')' or '[' or ']' or '【' or '】')
            {
                continue;
            }

            builder.Append(char.ToLowerInvariant(ch));
        }

        return builder.ToString();
    }

    private static bool TryMatchAlias(string cell, out string field, out MappingConfidence confidence, out bool normalized)
    {
        var raw = cell.Trim().TrimStart('\uFEFF');
        if (AliasTable.TryGetValue(raw, out var hit))
        {
            field = hit.Field;
            confidence = hit.Confidence;
            normalized = false;
            return true;
        }

        var key = NormalizeHeader(raw);
        if (key.Length > 0 && NormalizedAliasTable.TryGetValue(key, out hit))
        {
            field = hit.Field;
            confidence = hit.Confidence;
            normalized = true;
            return true;
        }

        field = "";
        confidence = MappingConfidence.Low;
        normalized = false;
        return false;
    }

    /// <summary>评估一行作为表头候选的得分；只有识别出至少两个字段才视为有效表头。</summary>
    public static int EvaluateHeaderRow(IReadOnlyList<string> row, out bool hasNameField)
    {
        hasNameField = false;
        var distinctNonEmpty = row
            .Select(c => (c ?? "").Trim().TrimStart('\uFEFF'))
            .Where(c => c.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // 整行合并的大标题行只有 1 个有效值，跳过不作为表头。
        if (distinctNonEmpty.Count <= 1)
        {
            return 0;
        }

        var score = 0;
        var recognized = 0;
        foreach (var cell in distinctNonEmpty)
        {
            if (TryMatchAlias(cell, out var field, out var confidence, out _))
            {
                recognized++;
                score += confidence == MappingConfidence.High ? 3 : 2;
                if (field is "name" or "address")
                {
                    score += 2;
                }

                if (field == "name")
                {
                    hasNameField = true;
                }
            }
        }

        return recognized >= 2 ? score : 0;
    }

    public static int DetectHeaderRowIndex(IReadOnlyList<IReadOnlyList<string>> grid)
    {
        if (grid.Count <= 1)
        {
            return 0;
        }

        var bestRow = 0;
        var bestScore = 0;
        var firstMultiColumnRow = 0;
        var hasMultiColumnRow = false;
        var scanLimit = Math.Min(grid.Count, 20);
        for (var r = 0; r < scanLimit; r++)
        {
            var distinctCount = grid[r]
                .Select(c => (c ?? "").Trim())
                .Where(c => c.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();
            if (!hasMultiColumnRow && distinctCount >= 2)
            {
                hasMultiColumnRow = true;
                firstMultiColumnRow = r;
            }

            var score = EvaluateHeaderRow(grid[r], out _);
            if (score > bestScore)
            {
                bestScore = score;
                bestRow = r;
            }
        }

        // 没有任何已知表头别名时，退回到第一行包含多列内容的行（再由工程师手工映射列）。
        return bestScore > 0 ? bestRow : hasMultiColumnRow ? firstMultiColumnRow : 0;
    }

    private static bool TryGetOverride(
        IReadOnlyDictionary<string, string>? overrides,
        string rawHeader,
        out string field)
    {
        field = "";
        if (overrides is null || overrides.Count == 0)
        {
            return false;
        }

        if (overrides.TryGetValue(rawHeader, out var direct))
        {
            field = direct ?? "";
            return true;
        }

        foreach (var (key, value) in overrides)
        {
            if (string.Equals(key?.Trim().TrimStart('\uFEFF'), rawHeader, StringComparison.OrdinalIgnoreCase))
            {
                field = value ?? "";
                return true;
            }
        }

        return false;
    }

    private static readonly HashSet<string> KnownFields =
        AvailableFields.Select(f => f.Field).Where(f => f.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<TagColumnMapping> MapColumns(
        IReadOnlyList<string> headers,
        IReadOnlyList<IReadOnlyList<string>> rows,
        IReadOnlyDictionary<string, string>? overrides = null)
    {
        var mappings = new List<TagColumnMapping>(headers.Count);
        var usedFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var col = 0; col < headers.Count; col++)
        {
            var raw = headers[col].Trim().TrimStart('\uFEFF');
            if (TryGetOverride(overrides, raw, out var forcedField))
            {
                var cleanForced = forcedField.Trim().ToLowerInvariant();
                if (cleanForced.Length > 0 && !KnownFields.Contains(cleanForced))
                {
                    cleanForced = "";
                }

                mappings.Add(new TagColumnMapping(
                    raw,
                    cleanForced,
                    cleanForced.Length == 0 ? "忽略此列" : FieldLabel(cleanForced),
                    MappingConfidence.High,
                    "人工/模板指定映射",
                    false));
                if (!string.IsNullOrEmpty(cleanForced))
                {
                    usedFields.Add(cleanForced);
                }

                continue;
            }

            if (TryMatchAlias(raw, out var aliasField, out var aliasConfidence, out var normalized)
                && !usedFields.Contains(aliasField))
            {
                // 低置信度字段一律需要工程师确认；中置信度的上下限/倍率/判定模式同样必须确认。
                var requiresConfirm = aliasConfidence == MappingConfidence.Low
                                      || (aliasConfidence != MappingConfidence.High && RiskyFields.Contains(aliasField));
                var reason = normalized
                    ? "表头规范化匹配（忽略空格/符号）"
                    : aliasConfidence == MappingConfidence.High
                        ? "表头精确匹配"
                        : "表头缩写/模糊匹配";
                mappings.Add(new TagColumnMapping(
                    raw,
                    aliasField,
                    FieldLabel(aliasField),
                    aliasConfidence,
                    reason,
                    requiresConfirm));
                usedFields.Add(aliasField);
                continue;
            }

            // 按样本数据特征兜底推断（低置信度）
            var samples = rows.Take(20)
                .Select(r => col < r.Count ? (r[col] ?? "").Trim() : "")
                .Where(v => v.Length > 0)
                .ToList();

            var inferred = InferFromSamples(samples, usedFields);
            if (inferred is not null)
            {
                mappings.Add(new TagColumnMapping(
                    raw,
                    inferred,
                    FieldLabel(inferred),
                    MappingConfidence.Low,
                    "按列样本值模式推断（需确认）",
                    true));
                usedFields.Add(inferred);
            }
            else
            {
                mappings.Add(new TagColumnMapping(
                    raw,
                    "",
                    "未映射（忽略）",
                    MappingConfidence.Low,
                    "未识别列名",
                    false));
            }
        }

        return mappings;
    }

    private static string? InferFromSamples(IReadOnlyList<string> samples, HashSet<string> usedFields)
    {
        if (samples.Count == 0)
        {
            return null;
        }

        if (!usedFields.Contains("address") && samples.All(s => AddressSampleRegex().IsMatch(s)))
        {
            return "address";
        }

        if (!usedFields.Contains("datatype") && samples.All(s => TryParseDataType(s, out _)))
        {
            return "datatype";
        }

        return null;
    }

    /// <summary>识别常用 PLC / IEC 61131-3 数据类型写法（含 ST、三菱/西门子/欧姆龙常见简写）。</summary>
    public static bool TryParseDataType(string? text, out PlcDataType dataType)
    {
        var normalized = text?.Trim().ToLowerInvariant().Replace(" ", "") ?? "";
        if (normalized.Length == 0)
        {
            dataType = (PlcDataType)(-1);
            return false;
        }

        // 字符串长度写法：STRING[20] / STRING(20) / STRING20 / WSTRING[16]
        if (normalized.StartsWith("string", StringComparison.Ordinal)
            || normalized.StartsWith("wstring", StringComparison.Ordinal)
            || normalized.StartsWith("char[", StringComparison.Ordinal)
            || normalized.StartsWith("char(", StringComparison.Ordinal))
        {
            dataType = PlcDataType.String;
            return true;
        }

        dataType = normalized switch
        {
            "bool" or "boolean" or "bit" or "x" or "m" or "布尔" or "开关" or "开关量" or "位" => PlcDataType.Bool,
            "int16" or "int" or "short" or "word" or "sint" or "usint" or "uint16" or "uint" or "byte"
                or "int8" or "uint8" or "s8" or "u8" or "s16" or "u16" or "unsignedshort" or "unsignedint"
                or "16位整数" or "16位无符号" or "8位整数" or "整数" or "单字" or "字" => PlcDataType.Int16,
            "int32" or "dint" or "udint" or "dword" or "long" or "lint" or "ulint" or "uint32"
                or "s32" or "u32" or "32位整数" or "32位无符号" or "双字整数" or "双字" => PlcDataType.Int32,
            "float" or "float32" or "real" or "real32" or "f32" or "single" or "浮点" or "单精度" or "浮点数" => PlcDataType.Float,
            "double" or "float64" or "lreal" or "real64" or "f64" or "双精度" or "数值" => PlcDataType.Double,
            "string" or "str" or "ascii" or "wstring" or "char[]" or "字符串" or "文本" => PlcDataType.String,
            _ => (PlcDataType)(-1)
        };
        return dataType != (PlcDataType)(-1);
    }

    public static void InferMetadata(TagDefinition tag, string? description, string? scaleText, string? lowerText, string? upperText)
    {
        var combined = $"{tag.Name} {description}".Trim();

        if (string.IsNullOrWhiteSpace(tag.Unit))
        {
            tag.Unit = InferUnit(combined);
        }

        if (tag.DisplayPrecision is null)
        {
            tag.DisplayPrecision = InferPrecision(tag.DataType, scaleText, lowerText, upperText);
        }

        if (tag.Purpose == TagPurpose.QualityMeasurement)
        {
            tag.Purpose = RecommendPurpose(combined, tag.DataType);
        }
    }

    public static string? InferUnit(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var bracketMatch = UnitBracketRegex().Match(text);
        if (bracketMatch.Success)
        {
            return bracketMatch.Groups[1].Value.Trim();
        }

        var lower = text.ToLowerInvariant();
        if (lower.Contains("扭矩") || lower.Contains("torque")) return "N·m";
        if (lower.Contains("压力") || lower.Contains("pressure")) return "kN";
        if (lower.Contains("位移") || lower.Contains("距离") || lower.Contains("distance") || lower.Contains("position")) return "mm";
        if (lower.Contains("角度") || lower.Contains("angle")) return "°";
        if (lower.Contains("温度") || lower.Contains("temp")) return "°C";
        if (lower.Contains("电流") || lower.Contains("current")) return "A";
        if (lower.Contains("电压") || lower.Contains("voltage")) return "V";
        if (lower.Contains("转速") || lower.Contains("rpm") || lower.Contains("speed")) return "rpm";
        if (lower.Contains("泄漏") || lower.Contains("leak")) return "Pa";
        if (lower.Contains("真空") || lower.Contains("vacuum")) return "kPa";
        if (lower.Contains("频率") || lower.Contains("frequency")) return "Hz";
        if (lower.Contains("流量") || lower.Contains("flow")) return "L/min";
        if (lower.Contains("重量") || lower.Contains("称重") || lower.Contains("weight")) return "kg";
        if (lower.Contains("时间") || lower.Contains("耗时") || lower.Contains("duration")) return "ms";
        if (lower.Contains("力") || lower.Contains("force")) return "N";
        return null;
    }

    public static int? InferPrecision(PlcDataType dataType, string? scaleText, string? lowerText, string? upperText)
    {
        if (dataType is PlcDataType.Bool or PlcDataType.Int16 or PlcDataType.Int32 or PlcDataType.String)
        {
            var scaleDecimals = CountDecimals(scaleText);
            return scaleDecimals > 0 ? scaleDecimals : null;
        }

        var maxDecimals = Math.Max(CountDecimals(scaleText), Math.Max(CountDecimals(lowerText), CountDecimals(upperText)));
        return maxDecimals > 0 ? Math.Clamp(maxDecimals, 1, 6) : 2;
    }

    private static int CountDecimals(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return 0;
        }

        var trimmed = text.Trim();
        var dot = trimmed.IndexOf('.');
        if (dot < 0 || dot == trimmed.Length - 1)
        {
            return 0;
        }

        return trimmed[(dot + 1)..].TakeWhile(char.IsDigit).Count();
    }

    public static TagPurpose RecommendPurpose(string text, PlcDataType dataType)
    {
        var lower = (text ?? "").ToLowerInvariant();
        if (dataType == PlcDataType.String
            || lower.Contains("托盘") || lower.Contains("条码") || lower.Contains("二维码") || lower.Contains("序列号")
            || lower.Contains("产品编号") || lower.Contains("批次") || lower.Contains("追溯")
            || HasPurposeToken(lower, IdentityTokens))
        {
            return TagPurpose.Identity;
        }

        if (lower.Contains("结果") || lower.Contains("判定") || lower.Contains("结论") || lower.Contains("合格")
            || HasPurposeToken(lower, ResultTokens))
        {
            return TagPurpose.DiscreteResult;
        }

        if (lower.Contains("心跳") || lower.Contains("故障") || lower.Contains("报警") || lower.Contains("告警")
            || lower.Contains("就绪") || lower.Contains("在位") || lower.Contains("运行状态") || lower.Contains("诊断")
            || HasPurposeToken(lower, DiagnosticTokens))
        {
            return TagPurpose.Diagnostic;
        }

        return TagPurpose.QualityMeasurement;
    }

    private static readonly string[] IdentityTokens = ["sn", "barcode", "pallet", "serial", "trace", "identity"];
    private static readonly string[] ResultTokens = ["result", "verdict", "judge", "pass", "fail", "ok", "ng"];
    private static readonly string[] DiagnosticTokens = ["status", "alarm", "fault", "error", "warn", "heartbeat", "ready", "running", "diagnostic"];

    private static bool HasPurposeToken(string lower, string[] tokens)
    {
        foreach (var token in tokens)
        {
            if (Regex.IsMatch(lower, $@"(?<![a-z0-9]){Regex.Escape(token)}(?![a-z0-9])"))
            {
                return true;
            }
        }

        return false;
    }

    public static void DetectMemoryOverlaps(
        PlcBrand brand,
        IReadOnlyList<TagDefinition> allCandidates,
        Dictionary<TagDefinition, List<string>> conflictMap)
    {
        var entries = new List<(TagDefinition Tag, PlcAddressOccupancy Occupancy)>();
        foreach (var tag in allCandidates.Where(t => t.Source == TagDataSource.Plc && !string.IsNullOrWhiteSpace(t.Address)))
        {
            if (PlcAddressOccupancy.TryCompute(brand, tag.Address, tag.DataType, tag.Length, out var occ))
            {
                entries.Add((tag, occ));
            }
        }

        for (var i = 0; i < entries.Count; i++)
        {
            for (var j = i + 1; j < entries.Count; j++)
            {
                if (entries[i].Occupancy.Overlaps(entries[j].Occupancy))
                {
                    if (!conflictMap.TryGetValue(entries[i].Tag, out var listA))
                    {
                        listA = [];
                        conflictMap[entries[i].Tag] = listA;
                    }
                    listA.Add($"内存地址与点位「{entries[j].Tag.Name}」({entries[j].Occupancy.RangeText}) 重叠");

                    if (!conflictMap.TryGetValue(entries[j].Tag, out var listB))
                    {
                        listB = [];
                        conflictMap[entries[j].Tag] = listB;
                    }
                    listB.Add($"内存地址与点位「{entries[i].Tag.Name}」({entries[i].Occupancy.RangeText}) 重叠");
                }
            }
        }
    }

    /// <summary>
    /// 针对格式不规范、重复或内存重叠的 PLC 地址给出自动修复建议：
    /// 优先规范化空白/大小写；若仍重复或重叠，则在同品牌地址空间向后顺延寻找首个空闲不重叠地址。
    /// </summary>
    public static bool TrySuggestAddressFix(
        PlcBrand brand,
        TagDefinition tag,
        IReadOnlyList<TagDefinition> allCandidates,
        out string? suggestedAddress)
    {
        suggestedAddress = null;
        if (tag.Source != TagDataSource.Plc || string.IsNullOrWhiteSpace(tag.Address))
        {
            return false;
        }

        var raw = tag.Address.Trim();
        var compact = Regex.Replace(raw, @"\s+", "").ToUpperInvariant();
        var parser = AddressParsers.For(brand);

        var occupied = new List<PlcAddressOccupancy>();
        foreach (var other in allCandidates)
        {
            if (ReferenceEquals(other, tag) || other.Source != TagDataSource.Plc || string.IsNullOrWhiteSpace(other.Address))
            {
                continue;
            }

            if (PlcAddressOccupancy.TryCompute(brand, other.Address.Trim(), other.DataType, other.Length, out var occ))
            {
                occupied.Add(occ);
            }
        }

        if (!string.Equals(compact, raw, StringComparison.Ordinal)
            && parser.TryParse(compact, out _)
            && PlcAddressOccupancy.TryCompute(brand, compact, tag.DataType, tag.Length, out var compactOcc)
            && !occupied.Any(o => o.Overlaps(compactOcc)))
        {
            suggestedAddress = compact;
            return true;
        }

        if (!parser.TryParse(compact, out var parsed) || parsed.IsBit)
        {
            return false;
        }

        var step = parsed.OffsetUnit == DataTrace.Plc.Addresses.OffsetUnit.Byte ? 2 : 1;
        var baseOffset = parsed.Offset;
        for (var i = 1; i <= 512; i++)
        {
            var nextOffset = baseOffset + i * step;
            var candidateText = brand == PlcBrand.SiemensS7 && parsed.Area.StartsWith("DB", StringComparison.OrdinalIgnoreCase)
                ? $"{parsed.Area}.DBW{nextOffset}"
                : $"{parsed.Area}{nextOffset}";
            if (parser.TryParse(candidateText, out _)
                && PlcAddressOccupancy.TryCompute(brand, candidateText, tag.DataType, tag.Length, out var candOcc)
                && !occupied.Any(o => o.Overlaps(candOcc)))
            {
                suggestedAddress = candidateText;
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex(@"^(D|DM|EM|W|M|X|Y|B|V|ZR|R|MW|MD|DB\d+\.DB[BWDX]\d+|3\d{4}|4\d{4})\d*(\.\d+)?$", RegexOptions.IgnoreCase)]
    private static partial Regex AddressSampleRegex();

    [GeneratedRegex(@"[\(\[（【]\s*(kN|N·m|Nm|N|MPa|kPa|Pa|bar|mm|μm|um|cm|m|mA|A|mV|V|kW|W|rpm|°C|℃|℉|%RH|%|ms|min|s|h|Hz|kHz|L/min|L|mL|kg|g|dB\(A\))\s*[\)\]）】]", RegexOptions.IgnoreCase)]
    private static partial Regex UnitBracketRegex();
}
