using System.Globalization;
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
        ("rawprecision", "原始精度"),
        ("storageprecision", "存储精度"),
        ("displayprecision", "显示精度"),
        ("stablekey", "稳定标识"),
        ("action", "操作")
    ];

    public static string FieldLabel(string canonicalField)
        => AvailableFields.FirstOrDefault(f => string.Equals(f.Field, canonicalField, StringComparison.OrdinalIgnoreCase)).Label
           ?? canonicalField;

    private static readonly Dictionary<string, (string Field, MappingConfidence Confidence)> AliasTable =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["名称"] = ("name", MappingConfidence.High),
            ["点位名称"] = ("name", MappingConfidence.High),
            ["变量名"] = ("name", MappingConfidence.High),
            ["变量名称"] = ("name", MappingConfidence.High),
            ["信号名称"] = ("name", MappingConfidence.High),
            ["name"] = ("name", MappingConfidence.High),
            ["tag"] = ("name", MappingConfidence.High),
            ["tagname"] = ("name", MappingConfidence.High),
            ["symbol"] = ("name", MappingConfidence.Medium),

            ["地址"] = ("address", MappingConfidence.High),
            ["plc地址"] = ("address", MappingConfidence.High),
            ["plc 地址"] = ("address", MappingConfidence.High),
            ["软元件"] = ("address", MappingConfidence.High),
            ["寄存器"] = ("address", MappingConfidence.High),
            ["寄存器地址"] = ("address", MappingConfidence.High),
            ["字段"] = ("address", MappingConfidence.High),
            ["地址/字段"] = ("address", MappingConfidence.High),
            ["address"] = ("address", MappingConfidence.High),
            ["addr"] = ("address", MappingConfidence.Medium),

            ["注释"] = ("description", MappingConfidence.High),
            ["点位描述"] = ("description", MappingConfidence.High),
            ["描述"] = ("description", MappingConfidence.High),
            ["说明"] = ("description", MappingConfidence.High),
            ["备注"] = ("description", MappingConfidence.Medium),
            ["comment"] = ("description", MappingConfidence.High),
            ["description"] = ("description", MappingConfidence.High),
            ["desc"] = ("description", MappingConfidence.Medium),

            ["数据类型"] = ("datatype", MappingConfidence.High),
            ["格式"] = ("datatype", MappingConfidence.High),
            ["类型"] = ("datatype", MappingConfidence.High),
            ["datatype"] = ("datatype", MappingConfidence.High),
            ["type"] = ("datatype", MappingConfidence.Medium),

            ["长度"] = ("length", MappingConfidence.High),
            ["length"] = ("length", MappingConfidence.High),
            ["len"] = ("length", MappingConfidence.Medium),

            ["倍率"] = ("scale", MappingConfidence.High),
            ["系数"] = ("scale", MappingConfidence.High),
            ["缩放"] = ("scale", MappingConfidence.Medium),
            ["比例"] = ("scale", MappingConfidence.Medium),
            ["scale"] = ("scale", MappingConfidence.High),
            ["factor"] = ("scale", MappingConfidence.Medium),

            ["偏移"] = ("offset", MappingConfidence.High),
            ["offset"] = ("offset", MappingConfidence.High),

            ["单位"] = ("unit", MappingConfidence.High),
            ["工程单位"] = ("unit", MappingConfidence.High),
            ["unit"] = ("unit", MappingConfidence.High),

            ["用途"] = ("purpose", MappingConfidence.High),
            ["字段用途"] = ("purpose", MappingConfidence.High),
            ["purpose"] = ("purpose", MappingConfidence.High),

            ["判定模式"] = ("evaluationmode", MappingConfidence.High),
            ["判定方式"] = ("evaluationmode", MappingConfidence.Medium),
            ["evaluationmode"] = ("evaluationmode", MappingConfidence.High),

            ["规格下限"] = ("lowerlimit", MappingConfidence.High),
            ["下限"] = ("lowerlimit", MappingConfidence.Medium),
            ["最小值"] = ("lowerlimit", MappingConfidence.Medium),
            ["lowerlimit"] = ("lowerlimit", MappingConfidence.High),
            ["min"] = ("lowerlimit", MappingConfidence.Medium),
            ["lsl"] = ("lowerlimit", MappingConfidence.Medium),

            ["规格上限"] = ("upperlimit", MappingConfidence.High),
            ["上限"] = ("upperlimit", MappingConfidence.Medium),
            ["最大值"] = ("upperlimit", MappingConfidence.Medium),
            ["upperlimit"] = ("upperlimit", MappingConfidence.High),
            ["max"] = ("upperlimit", MappingConfidence.Medium),
            ["usl"] = ("upperlimit", MappingConfidence.Medium),

            ["预警下限"] = ("warninglowerlimit", MappingConfidence.High),
            ["warninglowerlimit"] = ("warninglowerlimit", MappingConfidence.High),
            ["预警上限"] = ("warningupperlimit", MappingConfidence.High),
            ["warningupperlimit"] = ("warningupperlimit", MappingConfidence.High),
            ["目标值"] = ("targetvalue", MappingConfidence.High),
            ["targetvalue"] = ("targetvalue", MappingConfidence.High),
            ["必填"] = ("isrequired", MappingConfidence.High),
            ["isrequired"] = ("isrequired", MappingConfidence.High),
            ["启用"] = ("enabled", MappingConfidence.High),
            ["enabled"] = ("enabled", MappingConfidence.High),
            ["来源"] = ("source", MappingConfidence.High),
            ["数据来源"] = ("source", MappingConfidence.High),
            ["source"] = ("source", MappingConfidence.High),
            ["表达式"] = ("expression", MappingConfidence.High),
            ["数学表达式"] = ("expression", MappingConfidence.High),
            ["expression"] = ("expression", MappingConfidence.High),
            ["条件采集"] = ("conditionexpression", MappingConfidence.High),
            ["条件表达式"] = ("conditionexpression", MappingConfidence.High),
            ["conditionexpression"] = ("conditionexpression", MappingConfidence.High),
            ["多点标定"] = ("calibrationjson", MappingConfidence.High),
            ["标定"] = ("calibrationjson", MappingConfidence.High),
            ["calibrationjson"] = ("calibrationjson", MappingConfidence.High),
            ["无效值"] = ("invalidvalues", MappingConfidence.High),
            ["无效值规则"] = ("invalidvalues", MappingConfidence.High),
            ["invalidvalues"] = ("invalidvalues", MappingConfidence.High),
            ["原始精度"] = ("rawprecision", MappingConfidence.High),
            ["rawprecision"] = ("rawprecision", MappingConfidence.High),
            ["存储精度"] = ("storageprecision", MappingConfidence.High),
            ["storageprecision"] = ("storageprecision", MappingConfidence.High),
            ["显示精度"] = ("displayprecision", MappingConfidence.High),
            ["displayprecision"] = ("displayprecision", MappingConfidence.High),
            ["稳定标识"] = ("stablekey", MappingConfidence.High),
            ["点位编码"] = ("stablekey", MappingConfidence.Medium),
            ["id"] = ("stablekey", MappingConfidence.Low),
            ["tagid"] = ("stablekey", MappingConfidence.High),
            ["stablekey"] = ("stablekey", MappingConfidence.High),
            ["操作"] = ("action", MappingConfidence.High),
            ["动作"] = ("action", MappingConfidence.High),
            ["action"] = ("action", MappingConfidence.High)
        };

    public static int DetectHeaderRowIndex(IReadOnlyList<IReadOnlyList<string>> grid)
    {
        if (grid.Count <= 1)
        {
            return 0;
        }

        var bestRow = 0;
        var bestScore = -1;
        var scanLimit = Math.Min(grid.Count, 20);
        for (var r = 0; r < scanLimit; r++)
        {
            var row = grid[r];
            var distinctNonEmpty = row
                .Select(c => c?.Trim() ?? "")
                .Where(c => c.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            // 整行合并的大标题行只有 1 个有效值，跳过不作为表头。
            if (distinctNonEmpty.Count <= 1)
            {
                continue;
            }

            var score = 0;
            var recognized = 0;
            foreach (var cell in distinctNonEmpty)
            {
                var normalized = cell.TrimStart('\uFEFF');
                if (AliasTable.TryGetValue(normalized, out var hit))
                {
                    recognized++;
                    score += hit.Confidence == MappingConfidence.High ? 3 : 2;
                    if (hit.Field is "name" or "address")
                    {
                        score += 2;
                    }
                }
            }

            if (recognized >= 2 && score > bestScore)
            {
                bestScore = score;
                bestRow = r;
            }
        }

        return bestRow;
    }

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
            if (overrides is not null && overrides.TryGetValue(raw, out var forcedField))
            {
                var cleanForced = forcedField.Trim().ToLowerInvariant();
                mappings.Add(new TagColumnMapping(
                    raw,
                    cleanForced,
                    FieldLabel(cleanForced),
                    MappingConfidence.High,
                    "人工/模板指定映射",
                    false));
                if (!string.IsNullOrEmpty(cleanForced))
                {
                    usedFields.Add(cleanForced);
                }
                continue;
            }

            if (AliasTable.TryGetValue(raw, out var alias) && !usedFields.Contains(alias.Field))
            {
                var requiresConfirm = alias.Confidence != MappingConfidence.High && RiskyFields.Contains(alias.Field);
                mappings.Add(new TagColumnMapping(
                    raw,
                    alias.Field,
                    FieldLabel(alias.Field),
                    alias.Confidence,
                    alias.Confidence == MappingConfidence.High ? "表头精确匹配" : "表头缩写/模糊匹配",
                    requiresConfirm));
                usedFields.Add(alias.Field);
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

        if (!usedFields.Contains("datatype") && samples.All(s =>
                s.Equals("REAL", StringComparison.OrdinalIgnoreCase)
                || s.Equals("DINT", StringComparison.OrdinalIgnoreCase)
                || s.Equals("INT", StringComparison.OrdinalIgnoreCase)
                || s.Equals("BOOL", StringComparison.OrdinalIgnoreCase)
                || s.Equals("FLOAT", StringComparison.OrdinalIgnoreCase)
                || s.Equals("STRING", StringComparison.OrdinalIgnoreCase)))
        {
            return "datatype";
        }

        return null;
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
        var lower = text.ToLowerInvariant();
        if (lower.Contains("托盘") || lower.Contains("条码") || lower.Contains("sn")
            || lower.Contains("barcode") || lower.Contains("pallet") || dataType == PlcDataType.String)
        {
            return TagPurpose.Identity;
        }

        if (lower.Contains("结果") || lower.Contains("判定") || lower.Contains("result")
            || lower.Contains("pass") || lower.Contains("ok") || lower.Contains("ng"))
        {
            return TagPurpose.DiscreteResult;
        }

        if (lower.Contains("心跳") || lower.Contains("故障") || lower.Contains("报警")
            || lower.Contains("就绪") || lower.Contains("在位") || lower.Contains("status")
            || lower.Contains("alarm") || lower.Contains("fault") || lower.Contains("heartbeat"))
        {
            return TagPurpose.Diagnostic;
        }

        return TagPurpose.QualityMeasurement;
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

    [GeneratedRegex(@"^(D|DM|EM|W|M|X|Y|MW|MD|DB\d+\.DB[BWDX]\d+|4\d{4})\d*$", RegexOptions.IgnoreCase)]
    private static partial Regex AddressSampleRegex();

    [GeneratedRegex(@"[\(\[（](kN|N·m|Nm|MPa|kPa|Pa|mm|cm|mA|A|V|W|rpm|°C|℃|%|ms|s|dB\(A\))[\)\]）]", RegexOptions.IgnoreCase)]
    private static partial Regex UnitBracketRegex();
}
