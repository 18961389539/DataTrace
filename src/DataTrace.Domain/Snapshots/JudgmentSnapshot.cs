using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.ValueObjects;

namespace DataTrace.Domain.Snapshots;

/// <summary>判定链路上所有会改变历史结论的版本号；任何一个变化都应被视为新判定规则。</summary>
public static class EvaluationVersions
{
    public const string SnapshotSchema = "judgment-snapshot-v1";
    public const string Evaluator = "collect-evaluator-v2";
    public const string CurveFeature = "curve-feature-v1";
    public const string CurveTemplate = "curve-template-v1";
    public const string SpcRules = "spc-nelson-we-5rules-v1";
}

/// <summary>软件版本标识，写入冻结快照以便事后定位当时运行的构建。</summary>
public static class SoftwareVersion
{
    public static string Current => Resolve();

    public static string Resolve(Assembly? assembly = null)
    {
        var target = assembly;
        if (target is null)
        {
            var entry = Assembly.GetEntryAssembly();
            var name = entry?.GetName().Name ?? "";
            target = entry is not null && name.StartsWith("DataTrace", StringComparison.Ordinal)
                ? entry
                : typeof(SoftwareVersion).Assembly;
        }

        var informational = target.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return string.IsNullOrWhiteSpace(informational)
            ? target.GetName().Version?.ToString() ?? "unknown"
            : informational!;
    }
}

/// <summary>冻结快照中的单个质量点位定义（单位、精度、量程、参与范围、上下限、SPC 规则与计算参数）。</summary>
public sealed record JudgmentPointSnapshot
{
    public int TagId { get; init; }
    public int StationId { get; init; }
    public string StationCode { get; init; } = "";
    public string Name { get; init; } = "";
    public string Address { get; init; } = "";
    public PlcDataType DataType { get; init; }
    public int Length { get; init; }
    public double Scale { get; init; } = 1;
    public double Offset { get; init; }
    public string Unit { get; init; } = "";
    public int Decimals { get; init; }
    public double? MinRange { get; init; }
    public double? MaxRange { get; init; }
    public TagPurpose Purpose { get; init; }
    public TagDataSource Source { get; init; }
    public bool Enabled { get; init; } = true;
    public bool IsRequired { get; init; } = true;
    public bool ParticipatesInQuality { get; init; }
    public bool ParticipatesInSpc { get; init; }
    public bool ParticipatesInAlarm { get; init; }

    public double? LowerLimit { get; init; }
    public double? UpperLimit { get; init; }
    public double? WarningLowerLimit { get; init; }
    public double? WarningUpperLimit { get; init; }
    public double? TargetValue { get; init; }

    /// <summary>限值来源（点位默认/型号覆盖/冻结快照）；旧版快照缺少该字段时保持 null，界面标记“历史未记录”。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LimitSource { get; init; }

    /// <summary>判定规则版本；旧版快照缺少该字段时保持 null，界面标记“历史未记录”。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RuleVersion { get; init; }

    /// <summary>判定模式（数值区间 / 离散状态等）；旧版快照缺少该字段时保持 null，界面标记“历史未记录”。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TagEvaluationMode? EvaluationMode { get; init; }

    public int? SpcRuleMask { get; init; }
    public double? ControlCenterLine { get; init; }
    public double? ControlUpperLimit { get; init; }
    public double? ControlLowerLimit { get; init; }
    public int? ControlSampleCount { get; init; }
    public DateTimeOffset? ControlCapturedAtUtc { get; init; }
    public string? ControlCapturedBy { get; init; }
}

/// <summary>冻结快照中的曲线序列定义。</summary>
public sealed record JudgmentCurveSeriesSnapshot
{
    public string Name { get; init; } = "";
    public SeriesRole Role { get; init; }
    public string Unit { get; init; } = "";
}

/// <summary>冻结快照中的曲线波形判据。</summary>
public sealed record JudgmentCurveCriterionSnapshot
{
    public string SeriesName { get; init; } = "";
    public bool Enabled { get; init; } = true;
    public double? PeakMin { get; init; }
    public double? PeakMax { get; init; }
    public double? MeanMin { get; init; }
    public double? MeanMax { get; init; }
    public double? AreaMin { get; init; }
    public double? AreaMax { get; init; }
    public double? RiseSlopeMin { get; init; }
    public double? RiseSlopeMax { get; init; }
    public double? HoldSlopeMin { get; init; }
    public double? HoldSlopeMax { get; init; }
    public double? FallRatioMax { get; init; }
    public double? MaxStepMax { get; init; }
    public double? StdDevMax { get; init; }
    public int? OscillationMax { get; init; }
}

/// <summary>冻结快照中的曲线判定规则。</summary>
public sealed record JudgmentCurveSnapshot
{
    public int CurveDefinitionId { get; init; }
    public int StationId { get; init; }
    public string StationCode { get; init; } = "";
    public string Code { get; init; } = "";
    public string Name { get; init; } = "";
    public int PointCount { get; init; }
    public int PositionIndex { get; init; }
    public bool Enabled { get; init; } = true;
    public bool HasBaselineTemplate { get; init; }
    public IReadOnlyList<JudgmentCurveSeriesSnapshot> Series { get; init; } = [];
    public IReadOnlyList<JudgmentCurveCriterionSnapshot> Criteria { get; init; } = [];
}

public enum SnapshotParseStatus
{
    Valid = 0,
    Missing = 1,
    Corrupted = 2
}

public sealed record SnapshotParseResult(
    SnapshotParseStatus Status,
    JudgmentSnapshot? Snapshot,
    string? Error);

/// <summary>
/// 完整冻结判定快照：一次采集判定所依赖的全部规则与版本，足以只凭历史数据重演当时的结论。
/// 包含配方版本、点位定义、单位、上下限、算法/曲线模板/SPC 规则版本、计算参数、采集时间与软件版本，
/// 并用规范化 JSON 的 SHA-256 固化内容指纹。
/// </summary>
public sealed record JudgmentSnapshot
{
    private static readonly JsonSerializerOptions HashJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    public string SchemaVersion { get; init; } = EvaluationVersions.SnapshotSchema;

    /// <summary>配方（型号）编码；未选型号时为空串，但版本字段仍明确标识"未选型号"这套规则。</summary>
    public string RecipeCode { get; init; } = "";

    public string RecipeName { get; init; } = "";

    public string? RecipeModel { get; init; }

    /// <summary>配方版本标识：配置版本 + 配置修订 Id（及型号编码），可定位到不可变配置修订。</summary>
    public string RecipeVersion { get; init; } = "";

    public int ConfigVersion { get; init; }

    public long? ConfigurationRevisionId { get; init; }

    /// <summary>点位定义与当时生效的限值/单位/精度/量程/参与标志（按 TagId 排序）。</summary>
    public IReadOnlyList<JudgmentPointSnapshot> Points { get; init; } = [];

    /// <summary>判定算法版本（如 collect-evaluator-v2）。</summary>
    public string AlgorithmVersion { get; init; } = EvaluationVersions.Evaluator;

    /// <summary>曲线模板版本（由冻结基线的刷新时间、模板数与内容摘要派生）。</summary>
    public string CurveTemplateVersion { get; init; } = "none";

    /// <summary>SPC 判异规则版本。</summary>
    public string SpcRuleVersion { get; init; } = EvaluationVersions.SpcRules;

    /// <summary>判定计算参数（算法常量、边界语义、特征提取参数等），不可变字典。</summary>
    public IReadOnlyDictionary<string, string> CalculationParameters { get; init; }
        = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>快照对应的采集时刻（UTC）。</summary>
    public DateTimeOffset CollectedAtUtc { get; init; }

    /// <summary>生成该快照的软件版本（InformationalVersion）。</summary>
    public string SoftwareVersion { get; init; } = "";

    /// <summary>曲线判定规则快照；旧版快照缺少该字段时保持 null。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<JudgmentCurveSnapshot>? Curves { get; init; }

    /// <summary>快照生成时间（UTC）；旧版快照缺少该字段时回退到 CollectedAtUtc。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? GeneratedAtUtc { get; init; }

    /// <summary>快照生成/配置操作人；旧版快照缺少该字段时保持 null。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Operator { get; init; }

    /// <summary>规范化 JSON 的 SHA-256（十六进制小写），用于校验快照未被篡改。</summary>
    public string ContentHash { get; init; } = "";

    [JsonIgnore]
    public bool IsNoRecipe => Recipe.IsNoRecipe(RecipeCode);

    [JsonIgnore]
    public string EffectiveRecipeDisplay
        => IsNoRecipe
            ? Recipe.NoRecipeDisplayName
            : string.IsNullOrWhiteSpace(RecipeName) ? RecipeCode : $"{RecipeCode} · {RecipeName}";

    [JsonIgnore]
    public DateTimeOffset EffectiveGeneratedAtUtc => GeneratedAtUtc ?? CollectedAtUtc;

    public static JudgmentSnapshot Create(
        string recipeCode,
        string recipeName,
        string? recipeModel,
        string recipeVersion,
        int configVersion,
        long? configurationRevisionId,
        IReadOnlyList<JudgmentPointSnapshot> points,
        IReadOnlyDictionary<string, string> calculationParameters,
        DateTimeOffset collectedAtUtc,
        string? softwareVersion = null,
        string curveTemplateVersion = "none",
        string algorithmVersion = EvaluationVersions.Evaluator,
        string spcRuleVersion = EvaluationVersions.SpcRules,
        string schemaVersion = EvaluationVersions.SnapshotSchema,
        IReadOnlyList<JudgmentCurveSnapshot>? curves = null,
        string? generatedBy = null,
        DateTimeOffset? generatedAtUtc = null)
    {
        ArgumentNullException.ThrowIfNull(points);
        ArgumentNullException.ThrowIfNull(calculationParameters);

        var normalizedCode = (recipeCode ?? "").Trim();
        var normalizedName = (recipeName ?? "").Trim();
        if (Recipe.IsNoRecipe(normalizedCode) && string.IsNullOrEmpty(normalizedName))
        {
            normalizedName = Recipe.NoRecipeDisplayName;
        }

        var orderedPoints = points.OrderBy(point => point.TagId).ToList();
        var orderedCurves = curves?
            .OrderBy(curve => curve.StationId)
            .ThenBy(curve => curve.CurveDefinitionId)
            .ToList();
        var orderedParameters = calculationParameters
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        var normalizedCollectedAt = collectedAtUtc.ToUniversalTime();

        var draft = new JudgmentSnapshot
        {
            SchemaVersion = (schemaVersion ?? "").Trim(),
            RecipeCode = normalizedCode,
            RecipeName = normalizedName,
            RecipeModel = string.IsNullOrWhiteSpace(recipeModel) ? null : recipeModel.Trim(),
            RecipeVersion = (recipeVersion ?? "").Trim(),
            ConfigVersion = configVersion,
            ConfigurationRevisionId = configurationRevisionId,
            Points = orderedPoints,
            Curves = orderedCurves,
            AlgorithmVersion = (algorithmVersion ?? "").Trim(),
            CurveTemplateVersion = (curveTemplateVersion ?? "").Trim(),
            SpcRuleVersion = (spcRuleVersion ?? "").Trim(),
            CalculationParameters = orderedParameters,
            CollectedAtUtc = normalizedCollectedAt,
            GeneratedAtUtc = (generatedAtUtc ?? normalizedCollectedAt).ToUniversalTime(),
            Operator = generatedBy is null ? null : (string.IsNullOrWhiteSpace(generatedBy) ? "system" : generatedBy.Trim()),
            SoftwareVersion = string.IsNullOrWhiteSpace(softwareVersion) ? global::DataTrace.Domain.Snapshots.SoftwareVersion.Current : softwareVersion.Trim()
        };

        if (draft.TryValidate(verifyHash: false, out var error))
        {
            return draft with { ContentHash = ComputeHashFor(draft) };
        }

        throw new ValueObjectException($"判定快照无效：{error}");
    }

    public string ComputeContentHash() => ComputeHashFor(this);

    public static string ComputeHashFor(JudgmentSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return snapshot.ComputeHashCore();
    }

    public bool TryValidate(out string? error) => TryValidate(verifyHash: true, out error);

    public bool TryValidate(bool verifyHash, out string? error)
    {
        if (string.IsNullOrWhiteSpace(SchemaVersion))
        {
            error = "缺少快照结构版本";
            return false;
        }

        if (string.IsNullOrWhiteSpace(RecipeVersion))
        {
            error = "缺少配方版本";
            return false;
        }

        if (string.IsNullOrWhiteSpace(AlgorithmVersion))
        {
            error = "缺少判定算法版本";
            return false;
        }

        if (string.IsNullOrWhiteSpace(CurveTemplateVersion))
        {
            error = "缺少曲线模板版本";
            return false;
        }

        if (string.IsNullOrWhiteSpace(SpcRuleVersion))
        {
            error = "缺少 SPC 规则版本";
            return false;
        }

        if (string.IsNullOrWhiteSpace(SoftwareVersion))
        {
            error = "缺少软件版本";
            return false;
        }

        if (CollectedAtUtc == default)
        {
            error = "缺少采集时间";
            return false;
        }

        if (Points is null)
        {
            error = "缺少点位定义";
            return false;
        }

        if (Points.Any(point => point is null))
        {
            error = "点位定义包含空项";
            return false;
        }

        if (Points.Select(point => point.TagId).Distinct().Count() != Points.Count)
        {
            error = "点位定义包含重复 TagId";
            return false;
        }

        if (Points.Any(point => point.TagId < 0 || string.IsNullOrWhiteSpace(point.Name) || string.IsNullOrWhiteSpace(point.StationCode)))
        {
            error = "点位定义缺少 TagId / 名称 / 工站编码";
            return false;
        }

        if (Points.Any(point => point.Decimals is < 0 or > 9
                                || point.MinRange is { } min && !double.IsFinite(min)
                                || point.MaxRange is { } max && !double.IsFinite(max)
                                || point.MinRange is { } lo && point.MaxRange is { } hi && hi < lo))
        {
            error = "点位精度或量程无效";
            return false;
        }

        if (CalculationParameters is null)
        {
            error = "缺少计算参数";
            return false;
        }

        if (verifyHash)
        {
            var expected = ComputeHashCore();
            if (!string.Equals(expected, ContentHash, StringComparison.Ordinal))
            {
                error = "快照内容指纹不一致";
                return false;
            }
        }

        error = null;
        return true;
    }

    public string ToCanonicalJson() => JsonSerializer.Serialize(this, HashJsonOptions);

    /// <summary>旧版快照缺少的新字段清单；缺字段不阻止加载，但明细必须显示“历史未记录”。</summary>
    public IReadOnlyList<string> GetUnrecordedFields()
    {
        var fields = new List<string>();
        if (Points is not null && Points.Any(point => point.LimitSource is null))
        {
            fields.Add("限值来源");
        }

        if (Points is not null && Points.Any(point => point.RuleVersion is null))
        {
            fields.Add("规则版本");
        }

        if (Points is not null && Points.Any(point => point.EvaluationMode is null))
        {
            fields.Add("判定模式");
        }

        if (Curves is null)
        {
            fields.Add("曲线判定规则");
        }

        if (Operator is null)
        {
            fields.Add("操作人");
        }

        return fields;
    }

    public string DescribeUnrecordedFields()
        => GetUnrecordedFields() is { Count: > 0 } fields ? string.Join("、", fields) : "";

    /// <summary>
    /// 解析并校验会期冻结快照（支持 SessionRecipe 包装格式与直接 JudgmentSnapshot JSON）。
    /// 缺失返回 Missing，格式错误/哈希不匹配/关键字段无效返回 Corrupted，绝不静默回退当前配置。
    /// </summary>
    public static SnapshotParseResult ParseSessionSnapshot(string? recipeSnapshotJson)
    {
        if (string.IsNullOrWhiteSpace(recipeSnapshotJson))
        {
            return new SnapshotParseResult(SnapshotParseStatus.Missing, null, "会话未记录配方与判定规则快照");
        }

        try
        {
            using var document = JsonDocument.Parse(recipeSnapshotJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new SnapshotParseResult(SnapshotParseStatus.Corrupted, null, "快照 JSON 根节点必须是对象");
            }

            if (document.RootElement.TryGetProperty("kind", out var kindProp))
            {
                if (!document.RootElement.TryGetProperty("schemaVersion", out var schemaProp)
                    || schemaProp.ValueKind != JsonValueKind.Number
                    || !schemaProp.TryGetInt32(out var schemaVersion)
                    || schemaVersion is < 4 or > 6)
                {
                    return new SnapshotParseResult(SnapshotParseStatus.Corrupted, null, "快照 schemaVersion 缺失或不受支持");
                }

                if (!document.RootElement.TryGetProperty("judgment", out var judgmentProp)
                    || judgmentProp.ValueKind != JsonValueKind.Object)
                {
                    return new SnapshotParseResult(SnapshotParseStatus.Corrupted, null, "快照缺少 judgment 节点");
                }

                var judgment = JsonSerializer.Deserialize<JudgmentSnapshot>(judgmentProp.GetRawText(), HashJsonOptions);
                if (judgment is null)
                {
                    return new SnapshotParseResult(SnapshotParseStatus.Corrupted, null, "judgment 节点反序列化失败");
                }

                if (!judgment.TryValidate(verifyHash: true, out var error))
                {
                    return new SnapshotParseResult(SnapshotParseStatus.Corrupted, null, error ?? "快照校验失败");
                }

                var kind = kindProp.ValueKind == JsonValueKind.String ? kindProp.GetString() : null;
                if (kind is not ("None" or "Recipe"))
                {
                    return new SnapshotParseResult(SnapshotParseStatus.Corrupted, null, $"未知快照类型「{kind}」");
                }

                var code = document.RootElement.TryGetProperty("code", out var codeProp) && codeProp.ValueKind == JsonValueKind.String
                    ? codeProp.GetString() ?? ""
                    : "";
                if (!string.Equals(code.Trim(), judgment.RecipeCode, StringComparison.Ordinal))
                {
                    return new SnapshotParseResult(SnapshotParseStatus.Corrupted, null, "快照配方编码与判定快照不一致");
                }

                if (kind == "None" && !judgment.IsNoRecipe)
                {
                    return new SnapshotParseResult(SnapshotParseStatus.Corrupted, null, "无型号快照却包含配方编码");
                }

                if (kind == "Recipe" && judgment.IsNoRecipe)
                {
                    return new SnapshotParseResult(SnapshotParseStatus.Corrupted, null, "型号快照缺少配方编码");
                }

                return new SnapshotParseResult(SnapshotParseStatus.Valid, judgment, null);
            }

            var direct = JsonSerializer.Deserialize<JudgmentSnapshot>(recipeSnapshotJson, HashJsonOptions);
            if (direct is null)
            {
                return new SnapshotParseResult(SnapshotParseStatus.Corrupted, null, "快照反序列化为空");
            }

            if (!direct.TryValidate(verifyHash: true, out var directError))
            {
                return new SnapshotParseResult(SnapshotParseStatus.Corrupted, null, directError ?? "快照校验失败");
            }

            return new SnapshotParseResult(SnapshotParseStatus.Valid, direct, null);
        }
        catch (JsonException ex)
        {
            return new SnapshotParseResult(SnapshotParseStatus.Corrupted, null, $"快照 JSON 解析失败：{ex.Message}");
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return new SnapshotParseResult(SnapshotParseStatus.Corrupted, null, $"快照结构异常：{ex.Message}");
        }
    }

    public static JudgmentSnapshot? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<JudgmentSnapshot>(json, HashJsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private string ComputeHashCore()
    {
        var canonical = JsonSerializer.Serialize(NormalizeForHash(), HashJsonOptions);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private JudgmentSnapshot NormalizeForHash()
    {
        var orderedPoints = Points is null
            ? new List<JudgmentPointSnapshot>()
            : Points.OrderBy(point => point.TagId).Select(point => point with { }).ToList();
        var orderedCurves = Curves?
            .OrderBy(curve => curve.StationId)
            .ThenBy(curve => curve.CurveDefinitionId)
            .Select(curve => curve with
            {
                Series = curve.Series?.ToList() ?? [],
                Criteria = curve.Criteria?.ToList() ?? []
            })
            .ToList();
        var parameters = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (CalculationParameters is not null)
        {
            foreach (var pair in CalculationParameters)
            {
                parameters[pair.Key] = pair.Value ?? "";
            }
        }

        return this with
        {
            RecipeCode = RecipeCode ?? "",
            RecipeName = RecipeName ?? "",
            RecipeVersion = RecipeVersion ?? "",
            AlgorithmVersion = AlgorithmVersion ?? "",
            CurveTemplateVersion = CurveTemplateVersion ?? "",
            SpcRuleVersion = SpcRuleVersion ?? "",
            SoftwareVersion = SoftwareVersion ?? "",
            SchemaVersion = SchemaVersion ?? "",
            Points = orderedPoints,
            Curves = orderedCurves,
            CalculationParameters = parameters,
            ContentHash = ""
        };
    }
}

/// <summary>判定计算参数的默认集合：让快照里的参数与算法常量同源，不在快照侧再写一份数字。</summary>
public static class EvaluationParameterDefaults
{
    public static IReadOnlyDictionary<string, string> Create()
        => new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["curve.feature.version"] = EvaluationVersions.CurveFeature,
            ["curve.feature.riseThresholdRatio"] = Evaluation.CurveFeatureExtractor.RiseThresholdRatio.ToString(CultureInfo.InvariantCulture),
            ["curve.template.version"] = EvaluationVersions.CurveTemplate,
            ["curve.template.outlierSigma"] = Evaluation.CurveTemplateBuilder.OutlierSigma.ToString(CultureInfo.InvariantCulture),
            ["curve.template.abnormalZ"] = Evaluation.CurveTemplateMatcher.AbnormalZ.ToString(CultureInfo.InvariantCulture),
            ["curve.template.abnormalMaxZ"] = Evaluation.CurveTemplateMatcher.AbnormalMaxZ.ToString(CultureInfo.InvariantCulture),
            ["curve.template.suspiciousZ"] = Evaluation.CurveTemplateMatcher.SuspiciousZ.ToString(CultureInfo.InvariantCulture),
            ["limits.boundary"] = "closed",
            ["spc.rules.version"] = EvaluationVersions.SpcRules,
            ["spc.rules.controlSigma"] = "3",
            ["spc.capability.minimumSamples"] = Evaluation.SpcCalculator.MinimumSamplesForVerdict.ToString(CultureInfo.InvariantCulture),
            ["spc.capability.capableThreshold"] = Evaluation.SpcCalculator.CapableThreshold.ToString(CultureInfo.InvariantCulture),
            ["spc.capability.marginalThreshold"] = Evaluation.SpcCalculator.MarginalThreshold.ToString(CultureInfo.InvariantCulture)
        };
}
