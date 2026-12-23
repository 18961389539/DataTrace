namespace DataTrace.Application.Runtime;

/// <summary>
/// 采集阶段的稳定键（与采集器策略表里的 Key 一致）。
/// </summary>
/// <remarks>
/// 这些键会写进失败留证、指标标签与诊断结论，因此必须稳定：
/// 改键等于让历史留证对不上。定义在应用层而不是采集器层，是为了让诊断不必
/// 反向依赖采集器程序集；采集器那边用同一份键（见 <c>CollectStageCatalog</c>）。
/// </remarks>
public static class CollectStageKeys
{
    public const string TriggerDetection = "trigger_detection";
    public const string EventIdentityLock = "event_identity_lock";
    public const string PlcRead = "plc_read";
    public const string FileSourceRead = "file_source_read";
    public const string FieldDecode = "field_decode";
    public const string QualityEvaluation = "quality_evaluation";
    public const string CurveProcessing = "curve_processing";
    public const string RuntimeDbWrite = "runtime_db_write";
    public const string SessionIndexWrite = "session_index_write";
    public const string PlcWriteBack = "plc_write_back";

    /// <summary>
    /// PLC IO 耗时（按 PLC 连接分桶，不按工站）。
    /// </summary>
    /// <remarks>
    /// 这是"PLC 读取耗时"的真实来源：它直接来自每次 PLC 交互的计时，
    /// 而不是端到端采集耗时（后者含排队与判定）。键值与采集器
    /// <c>CollectMetrics.StageDriver</c> 一致。
    /// </remarks>
    public const string PlcDriverIo = "driver";
}

/// <summary>失败留证里的错误分类名（与采集器的 <c>CollectErrorCategory</c> 一致）。</summary>
public static class CollectErrorCategoryNames
{
    public const string PlcCommunication = "PlcCommunication";
    public const string PlcProtocol = "PlcProtocol";
    public const string FileSource = "FileSource";
    public const string Validation = "Validation";
    public const string Persistence = "Persistence";
    public const string Realtime = "Realtime";
    public const string Timeout = "Timeout";
    public const string Cancelled = "Cancelled";
    public const string Internal = "Internal";
}
