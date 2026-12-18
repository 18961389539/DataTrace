using System.Collections.Concurrent;
using System.Text.Json;
using DataTrace.Application.Configuration;
using DataTrace.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DataTrace.Collector;

/// <summary>
/// 统一采集失败留证：一次采集失败后必须保留的完整证据快照。
/// 十项必留要件：采集触发信息、工站、PLC 连接、配置版本、原始响应、错误码、失败阶段、重试次数、是否进入 spool、是否完成 PLC 确认。
/// </summary>
/// <remarks>
/// 留证在失败路径上一次性快照，不再依赖事后补写；原始响应截断到 <see cref="MaxRawResponseHexChars"/> 以控制单条体积。
/// 证据同时进入内存环形缓冲（诊断页/测试查询）与审计日志（长期留痕）。
/// </remarks>
public sealed record CollectFailureEvidence
{
    /// <summary>原始响应 hex 派发上限（字符数，即字节数的两倍）。512 字节足够覆盖典型 PLC 字块。</summary>
    public const int MaxRawResponseHexChars = 1024;

    /// <summary>留证唯一标识：collect-fail-{stationId}-{triggerTime:yyyyMMddHHmmssfff}。</summary>
    public required string EvidenceId { get; init; }

    /// <summary>留证生成时刻。</summary>
    public required DateTime CreatedAt { get; init; }

    // ── 1. 采集触发信息 ──────────────────────────────────────────────
    public required DateTime TriggerTime { get; init; }

    /// <summary>触发位地址；未解析到时为 null。</summary>
    public string? TriggerAddress { get; init; }

    /// <summary>触发位读值；未读到时为 null。</summary>
    public short? TriggerValue { get; init; }

    /// <summary>设备事件号（启用设备事件协议时）；未取得时为 null。</summary>
    public long? DeviceEventId { get; init; }

    // ── 2. 工站 ──────────────────────────────────────────────────────
    public required int StationId { get; init; }

    public required string StationCode { get; init; }

    // ── 3. PLC 连接 ─────────────────────────────────────────────────
    public int? PlcConnectionId { get; init; }

    public string? PlcBrand { get; init; }

    /// <summary>host:port 端点描述。</summary>
    public string? PlcEndpoint { get; init; }

    // ── 4. 配置版本 ─────────────────────────────────────────────────
    public int? ConfigVersion { get; init; }

    public long? ConfigurationRevisionId { get; init; }

    /// <summary>本次判定所用型号编码；未选择型号时为空串。</summary>
    public string? RecipeCode { get; init; }

    // ── 5. 原始响应 ─────────────────────────────────────────────────
    /// <summary>PLC 原始字块 hex 派发（截断到上限）；读取失败或未执行时为 null。</summary>
    public string? RawPlcHex { get; init; }

    /// <summary>文件源归档路径（已归档的原始文件保留作为证据）；无文件源或未归档时为 null。</summary>
    public string? FileArchivePath { get; init; }

    public long? FileArchiveSize { get; init; }

    public uint? FileArchiveCrc { get; init; }

    // ── 6. 错误码 ───────────────────────────────────────────────────
    public required short ErrorCode { get; init; }

    public string? ErrorMessage { get; init; }

    // ── 7. 失败阶段 ─────────────────────────────────────────────────
    /// <summary>终态失败所在阶段；采集在阶段前取消或未进入阶段链时为 null。</summary>
    public CollectStage? FailureStage { get; init; }

    /// <summary>失败阶段的稳定键（与策略表 Key 一致）。</summary>
    public string? FailureStageKey { get; init; }

    public CollectErrorCategory? ErrorCategory { get; init; }

    // ── 8. 重试次数 ─────────────────────────────────────────────────
    /// <summary>失败阶段的累计尝试次数（含首次）；无阶段失败时为 0。</summary>
    public int RetryCount { get; init; }

    // ── 9. 是否进入 spool ───────────────────────────────────────────
    /// <summary>true 表示月库提交失败后原始请求已转存本地 spool 待补传。</summary>
    public bool EnteredSpool { get; init; }

    /// <summary>true 表示月库与 spool 均失败，原始请求进入内存保护队列。</summary>
    public bool EnteredMemoryHold { get; init; }

    // ── 10. 是否完成 PLC 确认 ───────────────────────────────────────
    /// <summary>true 表示响应码单次写入并读回核对成功（或设备事件条件确认成功）。</summary>
    public bool PlcConfirmed { get; init; }

    /// <summary>PLC 确认尝试次数（单次写入语义下为 0 或 1）。</summary>
    public int PlcConfirmAttempts { get; init; }

    // ── 附：阶段链路轨迹（完整链路，便于定位失败点前后） ────────────────
    public IReadOnlyList<CollectStageTrace> StageTrace { get; init; } = [];

    /// <summary>流水号；未分配或未落库时为 null。</summary>
    public string? SerialNo { get; init; }

    /// <summary>托盘码；未读到时为 null。</summary>
    public string? PalletCode { get; init; }

    /// <summary>把 PLC 原始字块序列化为 hex 派发，超出上限截断并追加省略标记。</summary>
    public static string? ToHexDump(ushort[][]? buffers)
    {
        if (buffers is null || buffers.Length == 0)
            return null;

        using var ms = new MemoryStream();
        foreach (var block in buffers)
        {
            if (block is null) continue;
            foreach (var word in block)
            {
                ms.WriteByte((byte)(word & 0xFF));
                ms.WriteByte((byte)(word >> 8));
            }
        }

        var bytes = ms.ToArray();
        if (bytes.Length == 0)
            return null;

        var hex = Convert.ToHexString(bytes);
        return hex.Length <= MaxRawResponseHexChars
            ? hex
            : hex[..MaxRawResponseHexChars] + "…(truncated)";
    }

    /// <summary>从上下文快速构造留证（测试与诊断用）。</summary>
    public static CollectFailureEvidence Create(
        Station station,
        PlcConnection? connection,
        AppConfigurationSnapshot? config,
        DateTime triggerTime,
        short errorCode,
        string? errorMessage = null,
        CollectStage? failureStage = null,
        CollectErrorCategory? errorCategory = null,
        int retryCount = 0,
        bool enteredSpool = false,
        bool enteredMemoryHold = false,
        bool plcConfirmed = false,
        int plcConfirmAttempts = 0,
        ushort[][]? rawBuffers = null,
        string? fileArchivePath = null,
        long? fileArchiveSize = null,
        uint? fileArchiveCrc = null,
        long? deviceEventId = null,
        string? serialNo = null,
        string? palletCode = null,
        IReadOnlyList<CollectStageTrace>? stageTrace = null,
        string? triggerAddress = null,
        short? triggerValue = null)
        => new()
        {
            EvidenceId = $"collect-fail-{station.Id}-{triggerTime:yyyyMMddHHmmssfff}",
            CreatedAt = DateTime.Now,
            TriggerTime = triggerTime,
            TriggerAddress = triggerAddress ?? station.TriggerAddress,
            TriggerValue = triggerValue ?? station.TriggerValue,
            DeviceEventId = deviceEventId,
            StationId = station.Id,
            StationCode = station.Code,
            PlcConnectionId = connection?.Id,
            PlcBrand = connection?.Brand.ToString(),
            PlcEndpoint = connection is null ? null : $"{connection.Host}:{connection.Port}",
            ConfigVersion = config?.Version,
            ConfigurationRevisionId = config?.ConfigurationRevisionId,
            RecipeCode = config?.ActiveRecipe?.Code ?? "",
            RawPlcHex = ToHexDump(rawBuffers),
            FileArchivePath = fileArchivePath,
            FileArchiveSize = fileArchiveSize,
            FileArchiveCrc = fileArchiveCrc,
            ErrorCode = errorCode,
            ErrorMessage = errorMessage,
            FailureStage = failureStage,
            FailureStageKey = failureStage is { } s ? CollectStageCatalog.Get(s).Key : null,
            ErrorCategory = errorCategory,
            RetryCount = retryCount,
            EnteredSpool = enteredSpool,
            EnteredMemoryHold = enteredMemoryHold,
            PlcConfirmed = plcConfirmed,
            PlcConfirmAttempts = plcConfirmAttempts,
            StageTrace = stageTrace ?? [],
            SerialNo = serialNo,
            PalletCode = palletCode
        };
}

/// <summary>采集失败留证的存取接口。</summary>
public interface ICollectFailureEvidenceStore
{
    /// <summary>持久化一条失败留证（写审计日志 + 入内存环形缓冲）。</summary>
    Task SaveAsync(CollectFailureEvidence evidence, CancellationToken cancellationToken = default);

    /// <summary>最近 N 条留证（按生成时刻倒序）。</summary>
    IReadOnlyList<CollectFailureEvidence> Recent(int count = 20);

    /// <summary>按留证标识精确查找；未命中返回 null。</summary>
    CollectFailureEvidence? FindByEvidenceId(string evidenceId);
}

/// <summary>
/// 失败留证存储：内存环形缓冲（诊断页/测试即时查询） + 审计日志（长期留痕）双写。
/// 环形缓冲有界，满挤最旧；审计写失败不吞掉留证（内存侧仍可查）。
/// </summary>
public sealed class CollectFailureEvidenceStore : ICollectFailureEvidenceStore
{
    public const int DefaultCapacity = 100;

    private readonly ConcurrentQueue<CollectFailureEvidence> _ring = new();
    private readonly ConcurrentDictionary<string, CollectFailureEvidence> _byId = new();
    private readonly int _capacity;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<CollectFailureEvidenceStore> _logger;

    public CollectFailureEvidenceStore(
        IServiceScopeFactory scopeFactory,
        ILogger<CollectFailureEvidenceStore> logger,
        int capacity = DefaultCapacity)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _capacity = Math.Max(1, capacity);
    }

    public async Task SaveAsync(CollectFailureEvidence evidence, CancellationToken cancellationToken = default)
    {
        // 内存侧先行：即使审计写失败，留证也可查。
        _ring.Enqueue(evidence);
        _byId[evidence.EvidenceId] = evidence;
        while (_ring.Count > _capacity && _ring.TryDequeue(out var evicted))
        {
            _byId.TryRemove(evicted.EvidenceId, out _);
        }

        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var audit = scope.ServiceProvider.GetRequiredService<IAuditLogger>();
            var payload = JsonSerializer.Serialize(evidence);
            await audit.WriteAsync(
                    "collector",
                    "CollectFailureEvidence",
                    "Station",
                    evidence.StationCode,
                    null,
                    payload,
                    cancellationToken,
                    outcome: "Failure",
                    source: "Collector",
                    correlationId: evidence.EvidenceId)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "失败留证 {EvidenceId} 审计写入失败（内存侧已保留）", evidence.EvidenceId);
        }
    }

    public IReadOnlyList<CollectFailureEvidence> Recent(int count = 20)
        => _ring.Reverse().Take(Math.Max(1, count)).ToList();

    public CollectFailureEvidence? FindByEvidenceId(string evidenceId)
        => _byId.TryGetValue(evidenceId, out var evidence) ? evidence : null;
}
