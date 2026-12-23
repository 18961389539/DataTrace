using DataTrace.Domain.Enums;

namespace DataTrace.Domain.Entities;

public class TagValue
{
    public long Id { get; set; }
    public long CollectRecordId { get; set; }
    public CollectRecord? CollectRecord { get; set; }

    public int TagId { get; set; }
    public string TagName { get; set; } = "";
    /// <summary>采集当时点位单位的快照；null 表示历史记录中单位未知，不应从当前配置推断。</summary>
    public string? UnitSnapshot { get; set; }
    /// <summary>采集时点位用途快照；null 表示历史用途未知，沿用旧监控行为。</summary>
    public TagPurpose? PurposeSnapshot { get; set; }
    public int PositionIndex { get; set; }
    public PlcDataType DataType { get; set; }
    public double? NumericValue { get; set; }
    public string? TextValue { get; set; }

    /// <summary>解码后的原始值（未应用倍率/偏置）；历史记录 null 表示“历史未记录”。</summary>
    public double? RawValue { get; set; }

    /// <summary>采集时点位的倍率快照；历史记录 null 表示“历史未记录”。</summary>
    public double? Scale { get; set; }

    /// <summary>采集时点位的偏置快照；历史记录 null 表示“历史未记录”。</summary>
    public double? Offset { get; set; }

    /// <summary>换算后的工程值（与 NumericValue 一致，便于明细页同时展示原值和换算值）。</summary>
    public double? ConvertedValue { get; set; }

    /// <summary>限值来源：点位默认 / 型号覆盖 / 冻结快照 / 未配置 / 不适用；历史记录 null 表示“历史未记录”。</summary>
    public string? LimitSource { get; set; }

    /// <summary>命中的判定规则（UpperLimit / LowerLimit / Required / NonFinite / Warning…）；历史记录 null 表示“历史未记录”。</summary>
    public string? MatchedRule { get; set; }

    /// <summary>判定规则版本，用于追溯历史结论所依据的规则口径。</summary>
    public string? RuleVersion { get; set; }

    /// <summary>是否超出规格限。只有它为 true 才判废。</summary>
    public bool IsOutOfLimit { get; set; }

    /// <summary>是否落在预警带（黄区）。预警不判废，只用于早期提示与趋势统计。</summary>
    public bool IsWarning { get; set; }

    /// <summary>
    /// 离散/状态码判定结论快照（OK / NG / Pending / Abnormal / Unknown，见 <see cref="Enums.StatusVerdictRules"/>）。
    /// null = 数值限值判定或历史记录未记。结论按采集时刻快照，映射表后来改了也不影响历史解释。
    /// </summary>
    public string? VerdictSnapshot { get; set; }

    /// <summary>状态码映射的显示颜色快照（如 green/red/orange/gray）；null 表示未映射或历史未记。</summary>
    public string? StatusColorSnapshot { get; set; }

    /// <summary>
    /// 判定这一刻实际生效的四道限值（点位默认值叠加当前型号覆盖后的结果）。
    /// 与 <see cref="CollectRecord.RecipeCode"/> 同一思路：不记下来，事后就无法解释
    /// "当时为什么判废"——限值随时会被工程师改掉。
    /// 历史月份库里的老记录这四列是 null，界面必须区分"没配限值"和"那会儿还没记"。
    /// </summary>
    public double? LowerLimit { get; set; }

    public double? UpperLimit { get; set; }
    public double? WarningLowerLimit { get; set; }
    public double? WarningUpperLimit { get; set; }

    /// <summary>该点位判定解释 JSON（规则、实际值、限值、结论、规则版本），用于现场直接查看判废原因。</summary>
    public string? ExplanationJson { get; set; }

    /// <summary>数据质量标记：正常/超时/无效/替代/过期；历史记录缺省按正常处理。</summary>
    public DataQuality Quality { get; set; } = DataQuality.Normal;

    /// <summary>质量标记原因（如命中无效值 65000~65535、计算表达式除零）。</summary>
    public string? QualityReason { get; set; }
}
