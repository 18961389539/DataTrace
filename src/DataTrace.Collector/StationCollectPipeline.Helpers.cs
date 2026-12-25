using DataTrace.Application.Configuration;
using DataTrace.Application.Alarms;
using DataTrace.Application.Evaluation;
using DataTrace.Application.Mes;
using DataTrace.Application.Realtime;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Domain.Runtime;
using DataTrace.Domain.Validation;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Codec;
using DataTrace.Plc.Planning;
using DataTrace.Plc.Queue;
using DataTrace.Plc.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Collections.Concurrent;

namespace DataTrace.Collector;

public sealed partial class StationCollectPipeline : IMemoryHoldSource
{
    private void SetStatus(
        Station station,
        StationRuntimeState state,
        string? pallet,
        string? serial,
        short? code,
        Judgement judgement,
        string? error,
        int? durationMs,
        IReadOnlyList<StationLiveTag>? tags = null,
        IReadOnlyList<StationLiveCurve>? curves = null,
        string? monthKey = null,
        long? recordId = null,
        int? writeBackAttempts = null,
        bool? writeBackOk = null)
    {
        var previous = _status.Stations.FirstOrDefault(x => x.StationId == station.Id);
        var completed = code is not null;
        var completedAt = completed ? DateTime.Now : previous?.LastCompleteTime;
        _status.UpsertStation(new StationRuntimeStatus
        {
            StationId = station.Id,
            StationCode = station.Code,
            StationName = station.Name,
            Sequence = station.Sequence,
            State = state,
            LastPalletCode = pallet ?? previous?.LastPalletCode,
            LastSerialNo = serial ?? previous?.LastSerialNo,
            LastResultCode = code ?? previous?.LastResultCode,
            LastJudgement = judgement != Judgement.None ? judgement : previous?.LastJudgement ?? Judgement.None,
            LastCompleteTime = completedAt,
            LastPieceGap = PieceGap(previous?.LastCompleteTime, completedAt, completed, previous?.LastPieceGap),
            LastDurationMs = durationMs ?? previous?.LastDurationMs,
            LastError = error,
            LastMonthKey = monthKey ?? previous?.LastMonthKey,
            LastRecordId = recordId is > 0 ? recordId : previous?.LastRecordId,
            // 开跑时（Busy 那次调用）不传，于是沿用上一件的回写结果：
            // 采集途中把"上次回写重试 3 次"抹成 0，等于让人以为链路一直很健康。
            LastWriteBackAttempts = writeBackAttempts ?? previous?.LastWriteBackAttempts ?? 0,
            LastWriteBackOk = writeBackOk ?? previous?.LastWriteBackOk ?? false,
            DeviceStateCode = !string.IsNullOrWhiteSpace(station.DeviceStateAddress) ? previous?.DeviceStateCode : null,
            DeviceState = !string.IsNullOrWhiteSpace(station.DeviceStateAddress) ? previous?.DeviceState : null,
            DeviceStateUpdatedAt = !string.IsNullOrWhiteSpace(station.DeviceStateAddress) ? previous?.DeviceStateUpdatedAt : null,
            LiveDeviceAlarms = station.Alarms.Any(a => a.Enabled && !string.IsNullOrWhiteSpace(a.PlcAddress))
                ? (previous?.LiveDeviceAlarms ?? [])
                : [],
            LastTags = tags ?? previous?.LastTags ?? [],
            LastCurves = curves ?? previous?.LastCurves ?? []
        });
    }

    /// <summary>这一件完成时刻减去上一件。没完成、或还没有上一件时，沿用上次的间隔。</summary>
    private static TimeSpan? PieceGap(DateTime? previousComplete, DateTime? completedAt, bool completed, TimeSpan? previousGap)
    {
        if (!completed || previousComplete is not DateTime prior || completedAt is not DateTime now || now <= prior)
        {
            return previousGap;
        }

        return now - prior;
    }

    private static CollectOutcome Live(
        Station station,
        CollectRecord record,
        IReadOnlyList<CurvePayloadWrite>? curves = null,
        string? monthKey = null,
        short? confirmationResultCode = null,
        bool spooled = false,
        CollectDuplicateMatch? duplicate = null)
        => new()
        {
            Record = record,
            Tags = MapTags(station, record.TagValues),
            Curves = MapCurves(curves),
            MonthKey = monthKey ?? PersistenceMonth(record.TriggerTime),
            ConfirmationResultCode = confirmationResultCode,
            Spooled = spooled,
            Duplicate = duplicate
        };

    private static IReadOnlyList<StationLiveTag> MapTags(Station station, IEnumerable<TagValue>? values)
    {
        if (values is null)
        {
            return [];
        }

        var units = station.Tags.ToDictionary(t => t.Id, t => t.Unit);
        return values.Select(v => new StationLiveTag
        {
            Name = v.TagName,
            Display = v.TextValue ?? v.NumericValue?.ToString("0.###") ?? "-",
            Unit = units.GetValueOrDefault(v.TagId),
            NumericValue = v.NumericValue,
            TextValue = v.TextValue,
            LowerLimit = v.LowerLimit,
            UpperLimit = v.UpperLimit,
            WarningLowerLimit = v.WarningLowerLimit,
            WarningUpperLimit = v.WarningUpperLimit,
            OutOfLimit = v.IsOutOfLimit,
            Warning = v.IsWarning
        }).ToList();
    }

    private static IReadOnlyList<StationLiveCurve> MapCurves(IReadOnlyList<CurvePayloadWrite>? writes)
    {
        if (writes is null || writes.Count == 0)
        {
            return [];
        }

        return writes.Select(write =>
        {
            var y = write.Payload.Series.FirstOrDefault(s => s.Role == SeriesRole.Y)
                    ?? write.Payload.Series.FirstOrDefault();
            return new StationLiveCurve
            {
                Name = write.Record.CurveName,
                // 跨记录稳定的曲线标识：卡片曲线标签按它保持选中态（曲线定义 Id + 产品位）。
                Key = $"{write.Record.CurveDefinitionId}:{write.Record.PositionIndex}",
                // 无效浮点保留在原始曲线文件用于追溯，但不能进入实时 JSON 状态，
                // 否则 SignalR 序列化会失败且看板也无法绘制可信曲线。
                Values = y is not null && y.Values.All(float.IsFinite) ? y.Values.ToArray() : [],
                Judgement = write.Judgement,
                JudgementReason = write.JudgementReason
            };
        }).ToList();
    }

    private sealed class PlcAcquisition
    {
        public bool PalletValid { get; init; }
        public string PalletCode { get; init; } = "";
        public string? Error { get; init; }
        public FrozenSelection? Frozen { get; init; }
        public Station? Station { get; init; }
        public PlcConnection? Connection { get; init; }
        public StationAcquisitionPlan? Plan { get; init; }
        public ushort[][]? Buffers { get; init; }

        public static PlcAcquisition Invalid(string palletCode, string error)
            => new() { PalletValid = false, PalletCode = palletCode, Error = error };

        public static PlcAcquisition Valid(
            string palletCode,
            FrozenSelection frozen,
            Station station,
            PlcConnection connection,
            StationAcquisitionPlan plan,
            ushort[][] buffers)
            => new()
            {
                PalletValid = true,
                PalletCode = palletCode,
                Frozen = frozen,
                Station = station,
                Connection = connection,
                Plan = plan,
                Buffers = buffers
            };
    }

    /// <summary>采集过程中的留证捕获容器：随流水线推进逐步填充，失败时一次性快照成 <see cref="CollectFailureEvidence"/>。</summary>
    private sealed class EvidenceCapture
    {
        public ushort[][]? PlcBuffers { get; set; }
        public StationAcquisitionPlan? PlcPlan { get; set; }
        public string? FileArchivePath { get; set; }
        public long? FileArchiveSize { get; set; }
        public uint? FileArchiveCrc { get; set; }
        public bool EnteredSpool { get; set; }
        public bool EnteredMemoryHold { get; set; }
        public string? PalletCode { get; set; }
    }

    private sealed class CollectOutcome
    {
        public required CollectRecord Record { get; init; }
        public IReadOnlyList<StationLiveTag> Tags { get; init; } = [];
        public IReadOnlyList<StationLiveCurve> Curves { get; init; } = [];
        public string MonthKey { get; init; } = "";
        public short? ConfirmationResultCode { get; init; }
        public bool Spooled { get; init; }
        public CollectDuplicateMatch? Duplicate { get; init; }
    }

    private static string PersistenceMonth(DateTime time) => time.ToString("yyyyMM");

    private static readonly JsonSerializerOptions SnapshotJsonOptions = new()
    {
        ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles,
        WriteIndented = false
    };

    private static (string? Json, string Sha256) SerializeSnapshot(CollectSaveRequest request)
    {
        try
        {
            var json = JsonSerializer.Serialize(request, SnapshotJsonOptions);
            var sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant();
            return (json, sha);
        }
        catch
        {
            return (null, "");
        }
    }

    /// <summary>本次判定所用的型号编码；未选择型号时为空串。</summary>
    private static string RecipeCode(AppConfigurationSnapshot config) => config.ActiveRecipe?.Code ?? "";
}
