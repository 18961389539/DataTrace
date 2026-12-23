using System.ComponentModel.DataAnnotations.Schema;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Domain.Entities;

public class TagDefinition
{
    public int Id { get; set; }
    public int StationId { get; set; }
    public Station? Station { get; set; }

    /// <summary>同一工站内唯一的名称。采集、限值与趋势按数字主键关联，名称只负责给人看。</summary>
    public string Name { get; set; } = "";
    public string Address { get; set; } = "";
    public PlcDataType DataType { get; set; }
    public int Length { get; set; }
    public double Scale { get; set; } = 1;
    public double Offset { get; set; }
    public string? Unit { get; set; }

    /// <summary>点位业务用途；旧配置缺少该字段时按连续质量测量兼容。</summary>
    public TagPurpose Purpose { get; set; } = TagPurpose.QualityMeasurement;

    /// <summary>规格下限（红线）。超出即判废。</summary>
    public double? LowerLimit { get; set; }

    /// <summary>规格上限（红线）。超出即判废。</summary>
    public double? UpperLimit { get; set; }

    /// <summary>
    /// 预警下限（黄线）。应不严于 <see cref="LowerLimit"/>；落在预警带只提示，不判废。
    /// </summary>
    public double? WarningLowerLimit { get; set; }

    /// <summary>
    /// 预警上限（黄线）。应不宽于 <see cref="UpperLimit"/>；落在预警带只提示，不判废。
    /// </summary>
    public double? WarningUpperLimit { get; set; }

    /// <summary>目标值。仅用于报表与偏移分析，不参与判定。</summary>
    public double? TargetValue { get; set; }

    /// <summary>
    /// 判定模式：数值范围（默认）/ 等于指定值 / 不等于指定值 / 允许值集合 / 禁止值集合 / 状态码映射 / 仅记录。
    /// </summary>
    /// <remarks>
    /// 0 = 数值范围，旧配置行为不变。非数值范围模式不再读取数值限值，
    /// 改由 <see cref="MatchValue"/> / <see cref="MatchSetJson"/> / <see cref="StatusCodeMapJson"/> 判定，
    /// 口径见 <see cref="Evaluation.DiscreteEvaluator"/>。
    /// </remarks>
    public TagEvaluationMode EvaluationMode { get; set; } = TagEvaluationMode.NumericRange;

    /// <summary>等于/不等于模式的指定值（按离散码归一比较，见 <see cref="Evaluation.DiscreteCode"/>）。</summary>
    public string? MatchValue { get; set; }

    /// <summary>允许/禁止值集合模式的集合（JSON 字符串数组，如 ["1","2"]）。</summary>
    public string? MatchSetJson { get; set; }

    /// <summary>状态码映射表（JSON 数组：Code / DisplayName / Verdict / Color），形状见 <see cref="Evaluation.StatusCodeEntry"/>。</summary>
    public string? StatusCodeMapJson { get; set; }

    public bool IsRequired { get; set; } = true;

    /// <summary>固定为 1：点位属于托盘上的这一件。保存时由仓储写成 1。</summary>
    public int PositionIndex { get; set; }
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// 该点位的取值来源：PLC 寄存器，或本工站那一个 JSON 文件里的字段。
    /// </summary>
    /// <remarks>
    /// 按点位而不是按工站选：一个工站同时有"PLC 报的保压时间"和"智能传感器导出的力值"是常态。
    /// 文件路径仍然是工站级的（一台设备每件覆写一个文件），所以文件源点位都读
    /// <see cref="Station.DataFilePath"/> 指向的那一份；选 JSON 时
    /// <see cref="Address"/> 按文件里的字段名解释。
    /// </remarks>
    public TagDataSource Source { get; set; } = TagDataSource.Plc;

    /// <summary>
    /// 计算点位的数学表达式（仅 Source = Computed 时生效）。
    /// 只允许同工站点位名称与白名单函数，依赖关系由 <see cref="Evaluation.CalculatedTagGraph"/> 校验。
    /// </summary>
    public string? Expression { get; set; }

    /// <summary>
    /// 条件采集表达式：非空时仅在表达式为真时记录该点位；条件不满足时不判必填、不参与判定。
    /// </summary>
    public string? ConditionExpression { get; set; }

    /// <summary>
    /// 多点标定 JSON（模式 + 标定点）；为空时使用线性倍率/偏移。
    /// 形状见 <see cref="Evaluation.TagCalibration"/>。
    /// </summary>
    public string? CalibrationJson { get; set; }

    /// <summary>
    /// 无效值/传感器故障码规则，如 <c>-9999, 9999, 65000~65535</c>。
    /// 原始值或换算值命中时标记数据无效，不按产品超限判废。
    /// </summary>
    public string? InvalidValues { get; set; }

    /// <summary>原始值小数精度（0~12 位）；null 表示不取整。</summary>
    public int? RawPrecision { get; set; }

    /// <summary>存储精度：换算/计算后工程值落库前的小数位（0~12 位）；null 表示不取整。</summary>
    public int? StoragePrecision { get; set; }

    /// <summary>显示精度：界面展示工程值的小数位（0~12 位）；null 表示使用紧凑格式。</summary>
    public int? DisplayPrecision { get; set; }

    /// <summary>
    /// 点位配置版本号：每保存一次发生实质变化的配置递增，用于追溯表达式/标定/限值等配置版本。
    /// 新点位从 1 开始。
    /// </summary>
    public int ConfigVersion { get; set; } = 1;

    /// <summary>
    /// 该点位的判异规则开关（按位，见 <see cref="Evaluation.SpcRuleMask"/>）。null = 全套规则。
    /// </summary>
    /// <remarks>
    /// 有些点位天然带周期性（往复动作的位移之类），交替/趋势规则会长期误报；
    /// 按点位关掉误报的那一条，比整个点位停用更精确 —— 停用会把超限这类真问题一起丢掉。
    /// </remarks>
    public int? SpcRuleMask { get; set; }

    /// <summary>冻结控制限的中心线；与上下限一起构成一套冻结基线。</summary>
    public double? ControlCenterLine { get; set; }

    /// <summary>冻结控制限的上限（UCL）。</summary>
    public double? ControlUpperLimit { get; set; }

    /// <summary>冻结控制限的下限（LCL）。</summary>
    public double? ControlLowerLimit { get; set; }

    /// <summary>冻结这套控制限时用到的样本数。</summary>
    public int? ControlSampleCount { get; set; }

    /// <summary>冻结时间。</summary>
    public DateTime? ControlCapturedAt { get; set; }

    /// <summary>冻结人（登录名）。体系审核问"这条控制限是谁定的"时得有答案。</summary>
    public string? ControlCapturedBy { get; set; }

    /// <summary>
    /// 点位冻结的控制限；三个关键值缺一即视为没冻结（老库补列后就是全空）。
    /// </summary>
    /// <remarks>计算属性，不进库：库里存的是上面三个数值列与来源信息。</remarks>
    [NotMapped]
    public FrozenControlLimits? FrozenControlLimits
        => ControlCenterLine is { } centerLine
           && ControlUpperLimit is { } upper
           && ControlLowerLimit is { } lower
            ? new FrozenControlLimits(
                centerLine,
                upper,
                lower,
                ControlSampleCount ?? 0,
                ControlCapturedAt ?? default,
                ControlCapturedBy ?? "")
            : null;

    /// <summary>
    /// 逐字段浅拷贝（含 <c>Id</c>）。配置快照是共享只读实例，改前必须克隆。
    /// </summary>
    /// <remarks>
    /// 用 MemberwiseClone 而不是手写字段清单：手写版本每加一个字段就要记得补一行，
    /// 漏掉的那次会在保存（整行 SetValues）时把新字段无声清空 —— 已经栽过一次。
    /// </remarks>
    public TagDefinition Clone() => (TagDefinition)MemberwiseClone();
}
