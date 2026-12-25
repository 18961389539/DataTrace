using System.Globalization;
using System.Text;
using DataTrace.Application.Configuration;
using DataTrace.Application.Realtime;
using DataTrace.Collector;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Domain.Validation;
using DataTrace.Globalization;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Codec;
using DataTrace.Plc.Compatibility;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.JSInterop;
using MudBlazor;

namespace DataTrace.Web.Components.Dialogs;

public partial class TagEditDialog
{
    /// <summary>连续读取的默认周期（毫秒）：兼顾刷新速度与 PLC 轮询压力。</summary>
    internal const int DefaultPeriodMs = 500;

    /// <summary>自定义周期的下拉值：其余下拉值本身就是毫秒数。</summary>
    internal const int CustomPeriodChoice = -1;

    internal const int MinPeriodMs = 50;
    internal const int MaxPeriodMs = 60000;

    /// <summary>小型趋势图的滚动窗口。</summary>
    internal const int TrendWindowSeconds = 60;

    internal const double TrendViewWidth = 600;
    internal const double TrendViewHeight = 120;
    internal const double TrendPadX = 8;
    internal const double TrendPadY = 12;

    [CascadingParameter] private MudDialogInstance? MudDialog { get; set; }

    /// <summary>待编辑的点位。页面传进来的是克隆体：取消时不能在跟踪上下文里留下脏实体。</summary>
    [Parameter] public TagDefinition Tag { get; set; } = new();

    [Parameter] public bool IsNew { get; set; }

    /// <summary>所属 PLC 的品牌；为 null 表示还没选 PLC，此时页面已另有报错，这里不再叠加地址错。</summary>
    [Parameter] public PlcBrand? Brand { get; set; }

    /// <summary>工站已配置的数据文件路径（空串表示没配）：选了 JSON 来源但没有它就得先补路径。</summary>
    [Parameter] public string DataFilePath { get; set; } = "";

    /// <summary>工站数据文件的格式。决定文件源点位的地址是 JSON 字段还是 CSV 列名。</summary>
    [Parameter] public DataFileFormat FileFormat { get; set; } = DataFileFormat.Json;

    /// <summary>同工站的其它点位，用于编码查重与地址冲突检测。</summary>
    [Parameter] public IReadOnlyList<TagDefinition> Siblings { get; set; } = [];

    /// <summary>同一 PLC 下其他工站：用于跨工站点位/曲线/固定地址的冲突检测。</summary>
    [Parameter] public IReadOnlyList<Station> PeerStations { get; set; } = [];

    /// <summary>当前工站（含未保存的表单值）：上下文条显示工站编码/名称，并给文件试读提供路径与格式。</summary>
    [Parameter] public Station? Station { get; set; }

    /// <summary>所属 PLC 连接：上下文条显示连接/品牌/IP/在线状态，并用于单点试读。</summary>
    [Parameter] public PlcConnection? Connection { get; set; }

    /// <summary>全部型号（含限值覆盖行）：用于「型号限值覆盖」面板。</summary>
    [Parameter] public IReadOnlyList<Recipe> Recipes { get; set; } = [];

    /// <summary>当前生产型号（配置快照的 ActiveRecipe）：用于型号限值预览默认展示当前型号。</summary>
    [Parameter] public Recipe? ActiveRecipe { get; set; }

    /// <summary>当前编辑中的点位。复制/恢复时整个替换，绑定自动跟随。</summary>
    internal TagDefinition _tag = new();

    /// <summary>型号限值预览当前选中的型号 Id；0 表示没有可预览的型号。</summary>
    internal int _previewRecipeId;

    /// <summary>是否展开「所有覆盖型号」列表（含覆盖字段、生效规格与合法性检查）。</summary>
    internal bool _showAllOverrides;

    /// <summary>打开对话框时的快照，用于「配置变更详情」与「恢复原值」。</summary>
    internal TagDefinition? _original;

    /// <summary>是否处于新增语义：打开时就是新增，或在编辑中点过「复制点位」。</summary>
    internal bool _creating;

    /// <summary>复制来源名称；非 null 表示当前这份是刚复制出来的新增点位。</summary>
    internal string? _copySourceName;

    /// <summary>数据文件解析结果（配置期字段选择）；null 表示还没点「解析文件」或已收起。</summary>
    internal FileSchemaProbeResult? _probeResult;

    /// <summary>最近一次字段选择后用正式采集解析器复核的结果；改动地址/类型后清空。</summary>
    internal FileFieldSelectionVerification? _selectionVerification;

    /// <summary>是否正在解析文件（按钮禁用态）。</summary>
    internal bool _probing;

    /// <summary>是否正在用正式采集解析器复核所选字段。</summary>
    internal bool _verifying;

    /// <summary>文件解析或字段复核是否正在进行（期间禁用再次解析/选择并显示取消按钮）。</summary>
    internal bool FileProbeBusy => _probing || _verifying;

    /// <summary>当前文件解析/复核操作的取消源；关闭、切换来源或修改字段时用于及时取消。</summary>
    internal CancellationTokenSource? _fileOperationCts;

    /// <summary>操作版本号：上下文变化后让旧操作的迟到结果自动作废。</summary>
    internal int _fileOperationVersion;

    internal string? _nameError;
    internal string? _addressError;
    internal string? _lengthError;

    /// <summary>用户是否已确认地址冲突（完全相同/部分重叠/写入区域）。地址、类型或长度改动后重置。</summary>
    internal bool _conflictConfirmed;

    /// <summary>用户是否已点击过保存但尚未确认冲突：用于在复选框下方给出明确提示。</summary>
    internal bool _conflictSubmitAttempted;

    /// <summary>当前登录账号是否为管理员：与 PLC 写入区域重叠属于高风险，仅管理员可确认。</summary>
    internal bool _canOverrideWriteRegion;

    /// <summary>是否展开「地址占用清单」面板。</summary>
    internal bool _showAddressUsage;

    /// <summary>最近一次「推荐地址」的结果说明；地址/类型/长度/来源改动后清空。</summary>
    internal string? _recommendNote;

    /// <summary>推荐失败时用错误色提示。</summary>
    internal bool _recommendFailed;

    /// <summary>手动模拟输入的原始值：不依赖 PLC 连接或试读结果，用于实时验证倍率/偏移换算。</summary>
    internal double? _simulatedRaw;

    /// <summary>限值判定预览的自定义输入值：留空只显示按当前限值生成的典型输入值。</summary>
    internal double? _previewInput;

    /// <summary>公差模式：按图纸标称值与偏差换算规格上下限（仅作为规格限的输入方式，不新增持久化字段）。</summary>
    internal ToleranceMode _toleranceMode = ToleranceMode.None;

    internal double? _toleranceNominal;

    /// <summary>上偏差；对称公差模式下复用为「± 偏差」。</summary>
    internal double? _toleranceUpperDeviation;

    internal double? _toleranceLowerDeviation;

    /// <summary>预警限自动生成：相对规格范围的内缩百分比，默认 10%。</summary>
    internal double? _warningInsetPercent = 10;

    /// <summary>是否已按当前规格限生成待确认的预警限；规格限、比例或用途变化后作废，需要重新生成。</summary>
    internal bool _warningGenerated;

    /// <summary>常用模拟验证点（原始值 0 / 100 / 500 / 1000），按当前参数实时换算供快速对照。</summary>
    internal static readonly double[] SimulationPresets = [0, 100, 500, 1000];

    /// <summary>常用倍率快捷选择：一键填入常见缩放系数。</summary>
    internal static readonly double[] ScalePresets = [1, 0.1, 0.01, 0.001, 10, 100];

    /// <summary>换算参数校验中阻断保存的错误（NaN/Infinity、转换结果溢出）；无错误时为 null。</summary>
    internal string? _conversionError;

    /// <summary>保存时对"不再参与计算的已填配置"的确认；切换用途/数据类型后需重新确认。</summary>
    internal bool _ignoredAcknowledged;

    /// <summary>未勾选确认就点保存时，在提示面板显示错误文案。</summary>
    internal bool _ignoredSubmitAttempted;

    /// <summary>两点线性标定：标定点 1 的原始值与工程值。</summary>
    internal double? _calibrationRaw1;

    internal double? _calibrationEng1;

    /// <summary>两点线性标定：标定点 2 的原始值与工程值。</summary>
    internal double? _calibrationRaw2;

    internal double? _calibrationEng2;

    internal string RecommendNoteClass => _recommendFailed
        ? "dt-tag-editor-recommend dt-tag-editor-recommend--error"
        : "dt-tag-editor-recommend";

    internal ReadSample? _lastSample;

    /// <summary>上次读取结果是否因地址/数据类型修改而失效：保留展示但明确标记为已过期。</summary>
    internal bool _sampleStale;

    /// <summary>结果过期的原因（地址已修改 / 数据类型已修改）。</summary>
    internal string? _staleReason;

    /// <summary>连续读取周期下拉值：100/200/500/1000 或 <see cref="CustomPeriodChoice"/>。</summary>
    internal int _periodChoice = DefaultPeriodMs;

    /// <summary>自定义周期输入（毫秒）；仅当选择「自定义周期」时生效。</summary>
    internal int? _customPeriodMs = DefaultPeriodMs;

    /// <summary>当前连续读取实际使用的周期；读取途中修改合法周期会从下一轮生效。</summary>
    internal int _continuousPeriodMs = DefaultPeriodMs;

    /// <summary>本次连续读取会话的累计统计；未开始过连续读取时为 null，停止后保留供查看。</summary>
    internal ReadingStatistics? _stats;

    /// <summary>最近 60 秒内成功读取的工程值，供小型趋势图绘制。</summary>
    internal readonly List<TrendPoint> _trend = [];

    internal CancellationTokenSource? _continuousCts;
    internal bool _continuous;
    internal bool _reading;
    internal int _readVersion;
    internal bool _disposed;
    internal string? _appliedTitle;

    /// <summary>保存被限值错误拦下后待聚焦的字段键（交给前端 dtFocusValidation 滚动并聚焦）。</summary>
    internal string? _pendingFocusField;

    /// <summary>聚焦重试计数：对话框刚重渲染时 DOM 可能尚未就绪，最多重试一次。</summary>
    internal int _focusAttempts;

    /// <summary>该点位是否取自本工站的数据文件。由点位自己的来源决定，不是工站级的。</summary>
    internal bool IsFileSource => _tag.Source == TagDataSource.JsonFile;

    /// <summary>该点位是否为计算点位（不直接读 PLC/文件，由数学表达式计算）。</summary>
    internal bool IsComputed => _tag.Source == TagDataSource.Computed;

    internal bool IsCsv => IsFileSource && EffectiveFileFormat == DataFileFormat.Csv;

    internal string EffectiveDataFilePath
        => Station is { } station ? station.DataFilePath ?? "" : DataFilePath;

    internal DataFileFormat EffectiveFileFormat
        => Station is { } station ? station.DataFileFormat : FileFormat;

    internal bool StationHasFilePath => !string.IsNullOrWhiteSpace(EffectiveDataFilePath);

    internal bool TagIsString => _tag.DataType == PlcDataType.String;

    /// <summary>数据类型是否为数值（Int16/Int32/Float/Double）：决定换算、限值与判定相关配置是否适用。</summary>
    internal bool IsNumeric => _tag.DataType is not (PlcDataType.Bool or PlcDataType.String);

    /// <summary>单位输入框：布尔无单位；身份与追溯字段只记录原值，不展示单位。</summary>
    internal bool TagShowsUnit => _tag.DataType is not PlcDataType.Bool && _tag.Purpose != TagPurpose.Identity;

    /// <summary>
    /// 规格上下限：数值类型且用途为「质量测量」或「离散结果」时显示并参与判定；
    /// 身份追溯、诊断状态字段只记录，不配置规格限。
    /// 判定模式非「数值范围」时限值不参与判定（改走离散规则/状态码映射），按草稿保留并提示。
    /// </summary>
    internal bool UsesNumericLimits => _tag.EvaluationMode == TagEvaluationMode.NumericRange;

    internal bool ShowSpecLimits => IsNumeric
        && UsesNumericLimits
        && _tag.Purpose is TagPurpose.QualityMeasurement or TagPurpose.DiscreteResult;

    /// <summary>SPC 判异规则与预警上下限、目标值只适用于连续质量测量，且只在数值范围模式下生效。</summary>
    internal bool ShowSpcRules => IsNumeric && UsesNumericLimits && _tag.Purpose == TagPurpose.QualityMeasurement;

    /// <summary>预警上下限与目标值跟随 SPC 判异规则：仅连续质量测量可用。</summary>
    internal bool ShowWarningLimits => ShowSpcRules;

    /// <summary>质量判定区是否判定当前值：只有参与限值判定的用途才有判定结果。</summary>
    internal bool CanJudgeLimits => ShowSpecLimits;

    internal static bool IsNumericType(PlcDataType dataType) => dataType is not (PlcDataType.Bool or PlcDataType.String);

    internal static string YesNo(bool value) => value ? "是" : "否";

    internal static string SourceText(TagDefinition tag)
        => tag.Source switch
        {
            TagDataSource.Plc => "PLC 寄存器",
            TagDataSource.Computed => "计算点位",
            _ => "数据文件"
        };

    internal static string DataTypeText(TagDefinition tag)
        => tag.Source == TagDataSource.JsonFile
            ? (tag.DataType == PlcDataType.String ? "文本" : "数值")
            : tag.Source == TagDataSource.Computed
                ? "数值（表达式结果）"
                : DisplayLabels.DataType(tag.DataType);

    internal static string SpcRuleSummary(int? mask)
    {
        var total = SpcRuleMask.AllRules.Count;
        var disabled = SpcRuleMask.AllRules
            .Where(rule => !SpcRuleMask.IsEnabled(mask, rule))
            .Select(rule => DisplayLabels.SpcRuleText(rule))
            .ToList();
        return disabled.Count == 0
            ? "全部启用"
            : $"已启用 {total - disabled.Count}/{total}（关闭：{string.Join("、", disabled)}）";
    }

    internal static string OverrideLimitText(RecipeLimit limit)
    {
        var parts = new List<string>();
        if (limit.LowerLimit is { } lower) parts.Add($"规格下限 {FormatNumber(lower)}");
        if (limit.WarningLowerLimit is { } warningLower) parts.Add($"预警下限 {FormatNumber(warningLower)}");
        if (limit.TargetValue is { } target) parts.Add($"目标值 {FormatNumber(target)}");
        if (limit.WarningUpperLimit is { } warningUpper) parts.Add($"预警上限 {FormatNumber(warningUpper)}");
        if (limit.UpperLimit is { } upper) parts.Add($"规格上限 {FormatNumber(upper)}");
        return parts.Count == 0 ? "无覆盖字段" : string.Join("，", parts);
    }

    internal static string FormatRange(double? low, double? high)
        => low is null && high is null ? "—"
            : low is null ? $"≤ {FormatNumber(high!.Value)}"
            : high is null ? $"≥ {FormatNumber(low.Value)}"
            : $"{FormatNumber(low.Value)} ~ {FormatNumber(high.Value)}";

    internal static string FormatNumber(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    internal static string CalibrationSummary(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return "未启用（线性倍率/偏移）";
        }

        return TagCalibration.TryParse(json, out var config, out _) && config is not null
            ? $"{config.Mode} · {config.Points.Count} 点"
            : "配置错误";
    }

    /// <summary>毫秒显示：整数不补小数，有小数时保留 1 位（如 3 ms / 3.2 ms）。</summary>
    internal static string FormatMs(double milliseconds)
        => milliseconds.ToString("0.#", CultureInfo.InvariantCulture) + " ms";

    /// <summary>原始字十六进制串（如 020B 0000）加 0x 前缀，便于与 PLC 监控表逐字核对。</summary>
    internal static string FormatRawHex(string rawWords)
    {
        var tokens = rawWords.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
        {
            return "—";
        }

        return string.Join(' ', tokens.Select(token =>
            token is "…" or "..."
                ? "…"
                : token.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                    ? token
                    : "0x" + token));
    }

    internal static string BrandText(PlcBrand brand) => brand switch
    {
        PlcBrand.Simulator => "模拟器",
        PlcBrand.MitsubishiMc3E => "三菱 MC 3E",
        PlcBrand.SiemensS7 => "西门子 S7",
        PlcBrand.ModbusTcp => "Modbus TCP",
        PlcBrand.InovanceH5U => "汇川 H5U (Modbus TCP)",
        PlcBrand.XinjeModbusTcp => "信捷网口 (Modbus TCP)",
        PlcBrand.OmronFins => "欧姆龙 FINS",
        PlcBrand.KeyenceKv => "基恩士 KV 上位链路",
        _ => brand.ToString()
    };

    /// <summary>单次试读的结果快照；成败都保留耗时与读取时刻，便于界面展示完整试读表。</summary>
    internal sealed record ReadSample(
        bool Ok,
        string? Error,
        double? RawNumeric,
        string? Text,
        bool ApplyScale,
        double ElapsedMs,
        string RawWords,
        string ByteOrder,
        string BlockBoundary,
        bool? UsedCollectorQueue,
        DateTime At)
    {
        public static ReadSample Fail(string error, double elapsedMs, DateTime at)
            => new(false, error, null, null, false, elapsedMs, "", "", "", null, at);
    }

    /// <summary>连续读取会话的累计统计：次数与耗时覆盖所有尝试，数值统计只取成功读到的工程值。</summary>
    internal sealed class ReadingStatistics
    {
        public int Total { get; private set; }
        public int Failures { get; private set; }
        public double SumElapsedMs { get; private set; }
        public double MaxElapsedMs { get; private set; }
        public double? Current { get; private set; }
        public double? Max { get; private set; }
        public double? Min { get; private set; }
        public double SumValues { get; private set; }
        public int ValueCount { get; private set; }

        public double? Average => ValueCount > 0 ? SumValues / ValueCount : null;

        public double? AverageElapsedMs => Total > 0 ? SumElapsedMs / Total : null;

        public void Record(ReadSample sample, double? value)
        {
            Total++;
            SumElapsedMs += sample.ElapsedMs;
            if (sample.ElapsedMs > MaxElapsedMs)
            {
                MaxElapsedMs = sample.ElapsedMs;
            }

            if (!sample.Ok)
            {
                Failures++;
                return;
            }

            if (value is not double numeric || !double.IsFinite(numeric))
            {
                return;
            }

            ValueCount++;
            SumValues += numeric;
            Current = numeric;
            Max = Max is double max ? Math.Max(max, numeric) : numeric;
            Min = Min is double min ? Math.Min(min, numeric) : numeric;
        }
    }

    internal readonly record struct TrendPoint(DateTime At, double Value);

    internal sealed record TrendGeometry(
        string Polyline,
        double LastX,
        double LastY,
        double Min,
        double Max,
        int Count)
    {
        public static TrendGeometry Empty { get; } = new("", 0, 0, 0, 0, 0);
    }

    internal sealed record FieldChange(string Label, string Before, string After);

    internal sealed record LimitAxisBand(double Left, double Width, string CssClass);

    internal sealed record LimitAxisTick(string Label, double Left, string CssClass);

    internal sealed record LimitAxisView(
        IReadOnlyList<LimitAxisBand> Bands,
        IReadOnlyList<LimitAxisTick> Ticks,
        double? CurrentLeft,
        string CurrentLabel);

    internal sealed record JudgementPreviewRow(
        double Input,
        string StatusText,
        string StatusClass,
        string Reason,
        bool IsCustom);
}
