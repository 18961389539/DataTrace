using DataTrace.Collector;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DataTrace.Tests;

/// <summary>
/// 统一采集失败留证：十项必留要件完整性、证据构建、环形缓冲边界与查询。
/// </summary>
public sealed class CollectFailureEvidenceTests
{
    private static Station MakeStation() => new()
    {
        Id = 1,
        Code = "ST01",
        Name = "测试工站",
        Sequence = 1,
        PlcConnectionId = 10,
        TriggerAddress = "D100",
        TriggerValue = 1
    };

    private static PlcConnection MakeConnection() => new()
    {
        Id = 10,
        Brand = PlcBrand.MitsubishiMc3E,
        Host = "192.168.1.10",
        Port = 502
    };

    [Fact]
    public void Evidence_retains_all_ten_required_fields()
    {
        var station = MakeStation();
        var connection = MakeConnection();
        var rawBuffers = new ushort[][] { new ushort[] { 0x1234, 0x5678 } };
        var triggerTime = new DateTime(2026, 12, 19, 2, 30, 0);
        var stageTrace = new List<CollectStageTrace>
        {
            new()
            {
                Stage = CollectStage.PlcRead,
                Key = "plc_read",
                Outcome = CollectStageOutcome.Failed,
                Attempts = 2,
                DurationMs = 150,
                ErrorCategory = CollectErrorCategory.PlcCommunication,
                TimedOut = false,
                Cancelled = false,
                Blocked = true,
                Error = "PLC 超时"
            }
        };

        var evidence = CollectFailureEvidence.Create(
            station, connection,
            config: null,
            triggerTime,
            errorCode: ResultCodes.PlcReadFailed,
            errorMessage: "PLC 通讯失败",
            failureStage: CollectStage.PlcRead,
            errorCategory: CollectErrorCategory.PlcCommunication,
            retryCount: 2,
            enteredSpool: true,
            enteredMemoryHold: false,
            plcConfirmed: false,
            plcConfirmAttempts: 1,
            rawBuffers: rawBuffers,
            fileArchivePath: "/archive/raw.bin",
            fileArchiveSize: 1024,
            fileArchiveCrc: 0xDEADBEEF,
            deviceEventId: 42,
            serialNo: "SN-001",
            palletCode: "PLT-001",
            stageTrace: stageTrace,
            triggerAddress: "D100",
            triggerValue: 1);

        // 1. 采集触发信息
        Assert.Equal(triggerTime, evidence.TriggerTime);
        Assert.Equal("D100", evidence.TriggerAddress);
        Assert.Equal((short)1, evidence.TriggerValue);
        Assert.Equal(42, evidence.DeviceEventId);

        // 2. 工站
        Assert.Equal(1, evidence.StationId);
        Assert.Equal("ST01", evidence.StationCode);

        // 3. PLC 连接
        Assert.Equal(10, evidence.PlcConnectionId);
        Assert.Equal("MitsubishiMc3E", evidence.PlcBrand);
        Assert.Equal("192.168.1.10:502", evidence.PlcEndpoint);

        // 4. 配置版本
        // config 为 null 时允许空，但字段必须存在
        Assert.Null(evidence.ConfigVersion);
        Assert.Null(evidence.ConfigurationRevisionId);

        // 5. 原始响应
        Assert.NotNull(evidence.RawPlcHex);
        Assert.Equal("/archive/raw.bin", evidence.FileArchivePath);
        Assert.Equal(1024, evidence.FileArchiveSize);
        Assert.Equal(0xDEADBEEF, evidence.FileArchiveCrc);

        // 6. 错误码
        Assert.Equal(ResultCodes.PlcReadFailed, evidence.ErrorCode);
        Assert.Equal("PLC 通讯失败", evidence.ErrorMessage);

        // 7. 失败阶段
        Assert.Equal(CollectStage.PlcRead, evidence.FailureStage);
        Assert.Equal("plc_read", evidence.FailureStageKey);
        Assert.Equal(CollectErrorCategory.PlcCommunication, evidence.ErrorCategory);

        // 8. 重试次数
        Assert.Equal(2, evidence.RetryCount);

        // 9. 是否进入 spool
        Assert.True(evidence.EnteredSpool);
        Assert.False(evidence.EnteredMemoryHold);

        // 10. 是否完成 PLC 确认
        Assert.False(evidence.PlcConfirmed);
        Assert.Equal(1, evidence.PlcConfirmAttempts);

        // 附：阶段轨迹与流水号
        Assert.Single(evidence.StageTrace);
        Assert.Equal("SN-001", evidence.SerialNo);
        Assert.Equal("PLT-001", evidence.PalletCode);
    }

    [Fact]
    public void Evidence_hex_dump_truncates_to_limit()
    {
        // 构造足够大的字块，确保超过 MaxRawResponseHexChars
        var bigBlock = new ushort[1024]; // 2048 字节 → 4096 hex 字符
        for (var i = 0; i < bigBlock.Length; i++)
            bigBlock[i] = (ushort)(i & 0xFFFF);

        var hex = CollectFailureEvidence.ToHexDump([bigBlock]);
        Assert.NotNull(hex);
        Assert.Contains("…(truncated)", hex);
        // 截断后主体长度 = MaxRawResponseHexChars
        var body = hex[..hex.IndexOf('…')];
        Assert.Equal(CollectFailureEvidence.MaxRawResponseHexChars, body.Length);
    }

    [Fact]
    public void Evidence_hex_dump_null_for_empty_buffers()
    {
        Assert.Null(CollectFailureEvidence.ToHexDump(null));
        Assert.Null(CollectFailureEvidence.ToHexDump([]));
        Assert.Null(CollectFailureEvidence.ToHexDump([[]]));
    }

    [Fact]
    public async Task Store_saves_and_retrieves_evidence()
    {
        var store = new CollectFailureEvidenceStore(
            null!,
            NullLogger<CollectFailureEvidenceStore>.Instance);

        // 无 IAuditLogger 的 scope 会失败，但内存侧仍保留
        // 这里用 CreateAsyncScope 需要真实的 scope factory，改用直接构造验证内存路径
        // 由于 SaveAsync 在审计写失败时只记日志不抛出，直接调用即可
        // 但 scope factory 为 null 会 NPE —— 用最小的空 ServiceCollection 构建
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddLogging();
        var provider = services.BuildServiceProvider();
        store = new CollectFailureEvidenceStore(
            provider.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            NullLogger<CollectFailureEvidenceStore>.Instance);

        var evidence = CollectFailureEvidence.Create(
            MakeStation(), MakeConnection(), null,
            DateTime.Now, ResultCodes.InternalError, "测试失败",
            failureStage: CollectStage.FieldDecode,
            errorCategory: CollectErrorCategory.Validation,
            retryCount: 1,
            plcConfirmed: false);

        await store.SaveAsync(evidence);

        var recent = store.Recent(10);
        Assert.Single(recent);
        Assert.Equal(evidence.EvidenceId, recent[0].EvidenceId);

        var found = store.FindByEvidenceId(evidence.EvidenceId);
        Assert.NotNull(found);
        Assert.Equal(ResultCodes.InternalError, found!.ErrorCode);
    }

    [Fact]
    public async Task Store_ring_buffer_is_bounded()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddLogging();
        var provider = services.BuildServiceProvider();
        var store = new CollectFailureEvidenceStore(
            provider.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            NullLogger<CollectFailureEvidenceStore>.Instance,
            capacity: 5);

        var firstId = "";
        for (var i = 0; i < 12; i++)
        {
            var ev = CollectFailureEvidence.Create(
                MakeStation(), MakeConnection(), null,
                DateTime.Now.AddSeconds(i), ResultCodes.InternalError, $"失败 {i}",
                serialNo: $"SN-{i}");
            if (i == 0) firstId = ev.EvidenceId;
            await store.SaveAsync(ev);
        }

        var recent = store.Recent(20);
        Assert.Equal(5, recent.Count);
        // 最新的在前：SN-11 到 SN-7
        Assert.Equal("SN-11", recent[0].SerialNo);
        Assert.Equal("SN-7", recent[4].SerialNo);
        // 最老的（SN-0）已被挤出
        Assert.Null(store.FindByEvidenceId(firstId));
        // 最新的仍在
        Assert.NotNull(store.FindByEvidenceId(recent[0].EvidenceId));
    }

    [Fact]
    public void Evidence_id_format_is_stable()
    {
        var station = MakeStation();
        var triggerTime = new DateTime(2026, 12, 19, 2, 31, 51);
        var evidence = CollectFailureEvidence.Create(
            station, null, null, triggerTime,
            ResultCodes.PlcReadFailed);

        // 格式：collect-fail-{stationId}-{yyyyMMddHHmmssfff}
        Assert.Equal($"collect-fail-1-{triggerTime:yyyyMMddHHmmssfff}", evidence.EvidenceId);
    }

    [Fact]
    public void Evidence_captures_stage_trace_failures()
    {
        var trace = new CollectExecutionTrace("ST01");
        trace.Add(new CollectStageTrace
        {
            Stage = CollectStage.PlcRead,
            Key = "plc_read",
            Outcome = CollectStageOutcome.Failed,
            Attempts = 1,
            DurationMs = 100,
            ErrorCategory = CollectErrorCategory.PlcCommunication,
            TimedOut = false,
            Cancelled = false,
            Blocked = true,
            Error = "超时"
        });
        trace.Add(new CollectStageTrace
        {
            Stage = CollectStage.PlcWriteBack,
            Key = "plc_write_back",
            Outcome = CollectStageOutcome.Failed,
            Attempts = 1,
            DurationMs = 50,
            ErrorCategory = CollectErrorCategory.PlcCommunication,
            TimedOut = false,
            Cancelled = false,
            Blocked = true,
            Error = "回写失败"
        });

        var failedStage = trace.Failures.LastOrDefault();
        var evidence = CollectFailureEvidence.Create(
            MakeStation(), MakeConnection(), null, DateTime.Now,
            ResultCodes.PlcReadFailed, "失败",
            failureStage: failedStage?.Stage,
            errorCategory: failedStage?.ErrorCategory,
            retryCount: failedStage?.Attempts ?? 0,
            stageTrace: trace.Entries);

        Assert.Equal(CollectStage.PlcWriteBack, evidence.FailureStage);
        Assert.Equal(CollectErrorCategory.PlcCommunication, evidence.ErrorCategory);
        Assert.Equal(1, evidence.RetryCount);
        Assert.Equal(2, evidence.StageTrace.Count);
    }
}
