using System.Globalization;
using DataTrace.Application.Configuration;
using DataTrace.Application.Evaluation;
using DataTrace.Application.Runtime;
using DataTrace.Application.Runtime.CollectionReplay;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;

namespace DataTrace.Collector;

/// <summary>
/// 离线 PLC 回放驱动：按录制序列重放原始 PLC 读数、网络延迟与异常响应；
/// 任何写入操作均为空操作，绝不访问真实设备。
/// </summary>
public sealed class RecordedPlcDriver : IPlcDriver
{
    private readonly int _connectionId;
    private readonly IAddressParser _parser;
    private readonly Queue<PlcRecordedOperation> _operations;
    private readonly bool _simulateLatency;
    private readonly bool _simulateFaults;
    private bool _connected;

    public RecordedPlcDriver(
        PlcRecordingSession session,
        int connectionId,
        PlcBrand brand = PlcBrand.Simulator,
        bool simulateLatency = false,
        bool simulateFaults = true)
    {
        ArgumentNullException.ThrowIfNull(session);
        _connectionId = connectionId;
        Brand = brand;
        Capabilities = PlcCapabilities.For(brand);
        _parser = AddressParsers.For(brand);
        _simulateLatency = simulateLatency;
        _simulateFaults = simulateFaults;
        _operations = new Queue<PlcRecordedOperation>(
            session.Operations
                .Where(op => op.ConnectionId == connectionId)
                .OrderBy(op => op.Sequence));
    }

    public PlcBrand Brand { get; }
    public PlcCapabilities Capabilities { get; }
    public bool IsConnected => _connected;

    public bool TryParseAddress(string text, out PlcAddress address) => _parser.TryParse(text, out address);

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        var op = DequeueMatching(PlcOperationKind.Connect, null);
        await ApplyTimingAndFaultAsync(op, cancellationToken).ConfigureAwait(false);
        _connected = true;
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        var op = DequeueMatching(PlcOperationKind.Disconnect, null);
        await ApplyTimingAndFaultAsync(op, cancellationToken).ConfigureAwait(false);
        _connected = false;
    }

    public async Task<ushort[]> ReadWordsAsync(PlcAddress start, int wordCount, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(start);
        var op = DequeueMatching(PlcOperationKind.ReadWords, start.Original);
        await ApplyTimingAndFaultAsync(op, cancellationToken).ConfigureAwait(false);
        if (op?.RawWords is { } words)
        {
            return (ushort[])words.Clone();
        }

        return new ushort[Math.Max(0, wordCount)];
    }

    public async Task<bool> ReadBitAsync(PlcAddress address, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(address);
        var op = DequeueMatching(PlcOperationKind.ReadBit, address.Original);
        await ApplyTimingAndFaultAsync(op, cancellationToken).ConfigureAwait(false);
        return op?.BitValue ?? false;
    }

    public Task WriteWordsAsync(PlcAddress start, ushort[] words, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public ValueTask DisposeAsync()
    {
        _connected = false;
        return ValueTask.CompletedTask;
    }

    private PlcRecordedOperation? DequeueMatching(PlcOperationKind kind, string? canonicalAddress)
    {
        if (_operations.Count == 0)
        {
            return null;
        }

        // Fast path: head matches
        var head = _operations.Peek();
        if (head.OperationKind == kind
            && (canonicalAddress is null || string.Equals(head.AddressText, canonicalAddress, StringComparison.OrdinalIgnoreCase)))
        {
            return _operations.Dequeue();
        }

        // Scan remaining items preserving order for deterministic fallback
        var temp = new List<PlcRecordedOperation>(_operations.Count);
        PlcRecordedOperation? matched = null;
        while (_operations.Count > 0)
        {
            var item = _operations.Dequeue();
            if (matched is null
                && item.OperationKind == kind
                && (canonicalAddress is null || string.Equals(item.AddressText, canonicalAddress, StringComparison.OrdinalIgnoreCase)))
            {
                matched = item;
            }
            else
            {
                temp.Add(item);
            }
        }

        foreach (var item in temp)
        {
            _operations.Enqueue(item);
        }

        return matched;
    }

    private async Task ApplyTimingAndFaultAsync(PlcRecordedOperation? op, CancellationToken ct)
    {
        if (op is null)
        {
            return;
        }

        if (_simulateLatency && op.LatencyMs > 0)
        {
            var delayMs = (int)Math.Min(op.LatencyMs, 5_000);
            if (delayMs > 0)
            {
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
            }
        }

        if (_simulateFaults && !op.Succeeded)
        {
            throw new PlcDriverException(op.ExceptionMessage ?? $"回放录制异常 ({op.ExceptionType ?? "PlcError"}) at {_connectionId}");
        }
    }
}

/// <summary>
/// 真实采集数据离线回放服务：
/// 使用录制会话中的原始 PLC 读数、触发序列与网络异常，在纯内存中按基线配置与候选配置分别重新判定并逐点对比。
/// 绝不写入生产数据库（RuntimeDb / ConfigDb / MesOutbox）或物理 PLC。
/// </summary>
public sealed class CollectionReplayService : ICollectionSessionReplayService
{
    private readonly IPlcRecordingStore _recordingStore;
    private readonly IPlcReplayReportStore? _reportStore;
    private readonly IConfigRepository? _configRepository;
    private readonly ICurveBaselineCache? _baselineCache;

    public CollectionReplayService(
        IPlcRecordingStore recordingStore,
        IPlcReplayReportStore? reportStore = null,
        IConfigRepository? configRepository = null,
        ICurveBaselineCache? baselineCache = null)
    {
        _recordingStore = recordingStore ?? throw new ArgumentNullException(nameof(recordingStore));
        _reportStore = reportStore;
        _configRepository = configRepository;
        _baselineCache = baselineCache;
    }

    public async Task<PlcSessionReplayResult> ReplayAsync(
        PlcSessionReplayRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.RecordingId))
        {
            throw new ArgumentException("必须指定录制会话 ID。", nameof(request));
        }

        var session = await _recordingStore.LoadAsync(request.RecordingId, cancellationToken).ConfigureAwait(false)
                      ?? throw new InvalidOperationException($"未找到录制会话：{request.RecordingId}");

        var baseline = await ResolveBaselineAsync(request, session, cancellationToken).ConfigureAwait(false);
        var candidate = await ResolveCandidateAsync(request, baseline, cancellationToken).ConfigureAwait(false);

        var warnings = new List<string>();
        var triggers = session.Triggers
            .Where(t => request.StationIdFilter is null || t.StationId == request.StationIdFilter.Value)
            .OrderBy(t => t.Sequence)
            .ToList();

        if (triggers.Count == 0)
        {
            warnings.Add("该录制会话在当前筛选条件下没有触发记录，仅统计底层 PLC 通信延迟与异常。");
        }

        var results = new List<PlcReplayTriggerResult>(triggers.Count);
        for (var i = 0; i < triggers.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var trigger = triggers[i];
            var prevOffset = i > 0 ? triggers[i - 1].TimestampOffsetMs : -1;
            var windowOps = session.Operations
                .Where(op => op.ConnectionId == trigger.ConnectionId
                             && op.TimestampOffsetMs > prevOffset
                             && op.TimestampOffsetMs <= trigger.TimestampOffsetMs)
                .ToList();

            var windowLatency = windowOps.Count > 0 ? windowOps.Sum(o => o.LatencyMs) : trigger.DurationMs;
            var windowFaults = windowOps.Count(o => !o.Succeeded);

            if (request.SimulateLatency && windowLatency > 0)
            {
                var delayMs = (int)Math.Min(windowLatency, 500);
                if (delayMs > 0)
                {
                    await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
                }
            }

            var evaluated = EvaluateTrigger(
                trigger,
                baseline,
                candidate,
                windowLatency,
                windowFaults,
                request.SimulateFaults);

            results.Add(evaluated);
        }

        var baselineEvaluated = results.Where(r => r.EvaluationStatus == "Evaluated").ToList();
        var baselinePass = baselineEvaluated.Count(r => r.BaselineJudgement == Judgement.Ok);
        var baselineFail = baselineEvaluated.Count(r => r.BaselineJudgement == Judgement.Ng);
        var candidatePass = baselineEvaluated.Count(r => r.CandidateJudgement == Judgement.Ok);
        var candidateFail = baselineEvaluated.Count(r => r.CandidateJudgement == Judgement.Ng);
        var newDefects = baselineEvaluated.Count(r => r.BaselineJudgement == Judgement.Ok && r.CandidateJudgement == Judgement.Ng);
        var fixedDefects = baselineEvaluated.Count(r => r.BaselineJudgement == Judgement.Ng && r.CandidateJudgement == Judgement.Ok);
        var changedCount = baselineEvaluated.Count(r => r.VerdictChanged);
        var faultedCount = results.Count - baselineEvaluated.Count;

        var totalOps = session.Operations.Count;
        var netErrors = session.Operations.Count(o => !o.Succeeded);
        var avgLatency = totalOps > 0 ? session.Operations.Average(o => o.LatencyMs) : 0;
        var maxLatency = totalOps > 0 ? session.Operations.Max(o => o.LatencyMs) : 0;

        var summary = new PlcReplaySummaryMetrics(
            TotalTriggers: results.Count,
            EvaluatedCount: baselineEvaluated.Count,
            FaultedCount: faultedCount,
            BaselinePassCount: baselinePass,
            BaselineFailCount: baselineFail,
            CandidatePassCount: candidatePass,
            CandidateFailCount: candidateFail,
            BaselinePassRate: baselineEvaluated.Count > 0 ? (double)baselinePass / baselineEvaluated.Count : 0,
            CandidatePassRate: baselineEvaluated.Count > 0 ? (double)candidatePass / baselineEvaluated.Count : 0,
            NewDefects: newDefects,
            FixedDefects: fixedDefects,
            VerdictChangedCount: changedCount,
            VerdictChangedRate: baselineEvaluated.Count > 0 ? (double)changedCount / baselineEvaluated.Count : 0,
            AvgLatencyMs: Math.Round(avgLatency, 2),
            MaxLatencyMs: Math.Round(maxLatency, 2),
            TotalOperations: totalOps,
            NetworkErrorCount: netErrors);

        var nowUtc = DateTime.UtcNow;
        var reportId = $"rep-{nowUtc:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
        var replayResult = new PlcSessionReplayResult(
            ReportId: reportId,
            RecordingId: session.Id,
            RecordingName: session.Name,
            ReplayedAtUtc: nowUtc,
            BaselineVersion: baseline.Version,
            CandidateVersion: candidate.Version,
            CandidateDraftId: request.CandidateDraftId,
            SimulateLatency: request.SimulateLatency,
            SimulateFaults: request.SimulateFaults,
            TriggerResults: results,
            Summary: summary,
            Warnings: warnings,
            WriteMode: "replay-readonly");

        if (request.SaveReport && _reportStore is not null)
        {
            var reportName = string.IsNullOrWhiteSpace(request.ReportName)
                ? $"{session.Name} (v{baseline.Version} -> v{candidate.Version})"
                : request.ReportName.Trim();
            await _reportStore.SaveAsync(
                new PlcSavedReplayReport(reportId, reportName, nowUtc, replayResult),
                cancellationToken).ConfigureAwait(false);
        }

        return replayResult;
    }

    private async Task<AppConfigurationSnapshot> ResolveBaselineAsync(
        PlcSessionReplayRequest request,
        PlcRecordingSession session,
        CancellationToken ct)
    {
        if (request.BaselineSnapshot is not null)
        {
            return request.BaselineSnapshot;
        }

        if (!string.IsNullOrWhiteSpace(session.ConfigSnapshotJson))
        {
            var parsed = ConfigurationSnapshotJson.Deserialize<AppConfigurationSnapshot>(session.ConfigSnapshotJson);
            if (parsed is not null)
            {
                return parsed;
            }
        }

        if (_configRepository is not null)
        {
            return await _configRepository.GetSnapshotAsync(ct).ConfigureAwait(false);
        }

        throw new InvalidOperationException("缺少基线配置快照，且未提供配置仓储。");
    }

    private async Task<AppConfigurationSnapshot> ResolveCandidateAsync(
        PlcSessionReplayRequest request,
        AppConfigurationSnapshot baseline,
        CancellationToken ct)
    {
        AppConfigurationSnapshot candidate;
        if (request.CandidateSnapshot is not null)
        {
            candidate = request.CandidateSnapshot;
        }
        else if (request.CandidateDraftId is { } draftId)
        {
            if (_configRepository is null)
            {
                throw new InvalidOperationException("无法解析候选配置草稿，缺少配置仓储。");
            }

            var revision = await _configRepository.GetRevisionAsync(draftId, ct).ConfigureAwait(false)
                           ?? throw new InvalidOperationException($"未找到配置修订 #{draftId}");
            candidate = ConfigurationSnapshotJson.Deserialize<AppConfigurationSnapshot>(revision.SnapshotJson)
                        ?? throw new InvalidOperationException($"配置修订 #{draftId} 快照无法解析。");
        }
        else
        {
            candidate = baseline;
        }

        if (request.Overrides is { Count: > 0 })
        {
            candidate = ConfigurationBacktestCandidateBuilder.ApplyOverrides(candidate, request.Overrides);
        }

        return candidate;
    }

    private PlcReplayTriggerResult EvaluateTrigger(
        PlcRecordedTrigger trigger,
        AppConfigurationSnapshot baseline,
        AppConfigurationSnapshot candidate,
        double windowLatencyMs,
        int windowFaultCount,
        bool simulateFaults)
    {
        if (simulateFaults && (!string.IsNullOrWhiteSpace(trigger.ErrorMessage) || trigger.RawWordsByAddress.Count == 0 && windowFaultCount > 0))
        {
            return new PlcReplayTriggerResult(
                trigger.Sequence,
                trigger.TimestampOffsetMs,
                trigger.StationId,
                trigger.StationCode,
                trigger.PalletCode,
                trigger.SerialNo,
                trigger.RecipeCode,
                trigger.OriginalJudgement,
                Judgement.None,
                trigger.OriginalResultCode,
                ResultCodes.PlcReadFailed,
                trigger.DurationMs,
                0,
                Math.Round(windowLatencyMs, 2),
                Math.Max(1, windowFaultCount),
                [],
                [],
                [],
                [],
                [],
                false,
                "Faulted",
                trigger.ErrorMessage ?? "录制期间发生 PLC 通信异常");
        }

        var baseEval = EvaluateSingle(trigger, baseline);
        var candEval = EvaluateSingle(trigger, candidate);

        if (baseEval.StationMissing || candEval.StationMissing)
        {
            return new PlcReplayTriggerResult(
                trigger.Sequence,
                trigger.TimestampOffsetMs,
                trigger.StationId,
                trigger.StationCode,
                trigger.PalletCode,
                trigger.SerialNo,
                trigger.RecipeCode,
                baseEval.Judgement,
                candEval.Judgement,
                baseEval.ResultCode,
                candEval.ResultCode,
                baseEval.ElapsedMs,
                candEval.ElapsedMs,
                Math.Round(windowLatencyMs, 2),
                windowFaultCount,
                [],
                baseEval.CurveReasons,
                candEval.CurveReasons,
                baseEval.AlarmMessages,
                candEval.AlarmMessages,
                baseEval.Judgement != candEval.Judgement,
                "MissingStation",
                "基线或候选配置中未找到对应工站");
        }

        var allTagNames = baseEval.TagValues.Keys
            .Union(candEval.TagValues.Keys, StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var tagDiffs = new List<PlcReplayTagDiff>(allTagNames.Count);
        foreach (var name in allTagNames)
        {
            baseEval.TagValues.TryGetValue(name, out var oldTag);
            candEval.TagValues.TryGetValue(name, out var newTag);

            var oldVerdict = oldTag?.Verdict ?? "Missing";
            var newVerdict = newTag?.Verdict ?? "Missing";
            var changed = !Nullable.Equals(oldTag?.ScaledValue, newTag?.ScaledValue)
                          || !string.Equals(oldVerdict, newVerdict, StringComparison.OrdinalIgnoreCase);

            tagDiffs.Add(new PlcReplayTagDiff(
                newTag?.TagId ?? oldTag?.TagId ?? 0,
                name,
                newTag?.Address ?? oldTag?.Address ?? "",
                oldTag?.RawText ?? "null",
                newTag?.RawText ?? "null",
                oldTag?.ScaledValue,
                newTag?.ScaledValue,
                oldVerdict,
                newVerdict,
                changed));
        }

        return new PlcReplayTriggerResult(
            trigger.Sequence,
            trigger.TimestampOffsetMs,
            trigger.StationId,
            trigger.StationCode,
            trigger.PalletCode,
            trigger.SerialNo,
            trigger.RecipeCode,
            baseEval.Judgement,
            candEval.Judgement,
            baseEval.ResultCode,
            candEval.ResultCode,
            baseEval.ElapsedMs,
            candEval.ElapsedMs,
            Math.Round(windowLatencyMs, 2),
            windowFaultCount,
            tagDiffs,
            baseEval.CurveReasons,
            candEval.CurveReasons,
            baseEval.AlarmMessages,
            candEval.AlarmMessages,
            baseEval.Judgement != candEval.Judgement,
            "Evaluated",
            null);
    }

    private SingleConfigEvalResult EvaluateSingle(PlcRecordedTrigger trigger, AppConfigurationSnapshot snapshot)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var station = (snapshot.Stations ?? []).FirstOrDefault(s => s.Id == trigger.StationId || string.Equals(s.Code, trigger.StationCode, StringComparison.OrdinalIgnoreCase));
        var connection = (snapshot.PlcConnections ?? []).FirstOrDefault(c => c.Id == (station?.PlcConnectionId ?? trigger.ConnectionId));
        if (station is null || connection is null)
        {
            return new SingleConfigEvalResult(true, Judgement.None, ResultCodes.InternalError, sw.Elapsed.TotalMilliseconds, new(), [], []);
        }

        var parser = AddressParsers.For(connection.Brand);
        var driver = new ReplayAddressParserDriver(connection.Brand, parser);
        var plan = StationAcquisitionPlanner.Compile(station, connection, driver);

        var buffers = new ushort[plan.Plan.Blocks.Count][];
        for (var b = 0; b < plan.Plan.Blocks.Count; b++)
        {
            var block = plan.Plan.Blocks[b];
            buffers[b] = ResolveBlockWords(block.StartAddress().Original, block.WordCount, trigger.RawWordsByAddress, parser);
        }

        var decoded = StationFieldDecoder.Decode(station, connection, plan.Plan, buffers, null);
        var recipe = string.IsNullOrWhiteSpace(trigger.RecipeCode)
            ? null
            : (snapshot.Recipes ?? []).FirstOrDefault(r => string.Equals(r.Code, trigger.RecipeCode.Trim(), StringComparison.OrdinalIgnoreCase));
        var frozenLimits = ResolveLimits(snapshot, station.Id, recipe);

        var state = QualityEvaluator.Evaluate(station, decoded, recipe, frozenLimits);
        var baseline = _baselineCache?.Current;
        var assessment = CurveProcessor.Process(station, connection, decoded, recipe, baseline, state);

        var tagMap = new Dictionary<string, EvaluatedTagInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var tag in (station.Tags ?? []).Where(t => t.Enabled))
        {
            decoded.Tags.TryGetValue(tag.Id, out var ds);
            var tv = assessment.TagValues.FirstOrDefault(v => v.TagId == tag.Id);
            var verdict = tv is not null
                ? (tv.IsOutOfLimit ? "Ng" : tv.IsWarning ? "Warning" : tv.Quality != DataQuality.Normal ? tv.Quality.ToString() : "Ok")
                : ds?.Invalid == true ? "Invalid" : "Skipped";
            var rawText = ds?.RawNumeric?.ToString("0.######", CultureInfo.InvariantCulture)
                          ?? ds?.Text
                          ?? (ds?.HasWords == true ? "raw" : "null");

            tagMap[tag.Name] = new EvaluatedTagInfo(
                tag.Id,
                tag.Address,
                rawText,
                tv?.NumericValue ?? ds?.Numeric,
                verdict);
        }

        var curveReasons = assessment.Explanations
            .Where(e => e.Result != "Ok" && !string.IsNullOrWhiteSpace(e.Rule))
            .Select(e => string.IsNullOrWhiteSpace(e.TagName) ? e.Rule : $"{e.TagName}: {e.Rule}")
            .Distinct()
            .ToList();

        var alarmMessages = new List<string>();
        foreach (var alarm in station.Alarms ?? [])
        {
            if (alarm is null || !alarm.Enabled || alarm.Limit is not { } limit || alarm.TagDefinitionId is not { } tagId)
            {
                continue;
            }

            var tag = (station.Tags ?? []).FirstOrDefault(t => t.Id == tagId);
            if (tag is null || !tagMap.TryGetValue(tag.Name, out var info) || info.ScaledValue is not { } val)
            {
                continue;
            }

            var triggered = alarm.Compare switch
            {
                StationAlarmCompare.Above => val > limit,
                StationAlarmCompare.Below => val < limit,
                _ => false
            };
            if (triggered)
            {
                alarmMessages.Add($"报警 {alarm.Name}：{val:0.###} {alarm.Compare} {limit:0.###}");
            }
        }

        var allJudgements = state.Positions
            .Where(p => p is not null)
            .SelectMany(p => p.Judgements)
            .ToList();
        var overall = allJudgements.Count > 0
            ? LimitEvaluator.Combine(allJudgements)
            : assessment.QualityRejected ? Judgement.Ng : Judgement.Ok;
        var occupied = assessment.Products.Where(p => p.Occupied).ToList();
        var anyOk = occupied.Any(p => p.Judgement == Judgement.Ok);
        var code = assessment.ValidationError ? ResultCodes.DataValidationFailed
            : overall == Judgement.Ng && !(occupied.Count > 1 && anyOk) ? ResultCodes.QualityRejected
            : ResultCodes.Success;

        return new SingleConfigEvalResult(false, overall, code, sw.Elapsed.TotalMilliseconds, tagMap, curveReasons, alarmMessages);
    }

    private static ushort[] ResolveBlockWords(
        string canonicalStart,
        int wordCount,
        IReadOnlyDictionary<string, ushort[]> rawWordsByAddress,
        IAddressParser parser)
    {
        if (rawWordsByAddress.TryGetValue(canonicalStart, out var exact))
        {
            if (exact.Length >= wordCount)
            {
                return exact;
            }

            var padded = new ushort[wordCount];
            Array.Copy(exact, padded, exact.Length);
            return padded;
        }

        // Fallback: assemble from overlapping/individual recorded address chunks
        var result = new ushort[Math.Max(0, wordCount)];
        if (!parser.TryParse(canonicalStart, out var blockStart))
        {
            return result;
        }

        foreach (var (addrText, words) in rawWordsByAddress)
        {
            if (!parser.TryParse(addrText, out var addr))
            {
                continue;
            }

            if (!string.Equals(addr.Area, blockStart.Area, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var offset = addr.Offset - blockStart.Offset;
            if (offset < 0 || offset >= wordCount)
            {
                continue;
            }

            var copyLen = Math.Min(words.Length, wordCount - offset);
            Array.Copy(words, 0, result, offset, copyLen);
        }

        return result;
    }

    private static Dictionary<int, TagLimits> ResolveLimits(
        AppConfigurationSnapshot snapshot,
        int stationId,
        Recipe? recipe)
    {
        var bundle = ConfigurationSnapshotComponents.Build(snapshot);
        var stationTagIds = bundle.Stations.Stations
            .Where(s => s.Id == stationId)
            .SelectMany(s => s.Tags.Select(t => t.Id))
            .ToHashSet();

        var result = new Dictionary<int, TagLimits>();
        foreach (var item in bundle.Limits.EffectiveLimits)
        {
            if (!stationTagIds.Contains(item.TagId))
            {
                continue;
            }

            if (recipe is not null && item.RecipeId != recipe.Id)
            {
                continue;
            }

            result[item.TagId] = new TagLimits(
                item.LowerLimit,
                item.UpperLimit,
                item.WarningLowerLimit,
                item.WarningUpperLimit,
                item.TargetValue);
        }

        return result;
    }

    private sealed record EvaluatedTagInfo(int TagId, string Address, string RawText, double? ScaledValue, string Verdict);

    private sealed record SingleConfigEvalResult(
        bool StationMissing,
        Judgement Judgement,
        short ResultCode,
        double ElapsedMs,
        Dictionary<string, EvaluatedTagInfo> TagValues,
        List<string> CurveReasons,
        List<string> AlarmMessages);

    private sealed class ReplayAddressParserDriver(PlcBrand brand, IAddressParser parser) : IPlcDriver
    {
        public PlcBrand Brand => brand;
        public PlcCapabilities Capabilities => PlcCapabilities.For(brand);
        public bool IsConnected => true;
        public bool TryParseAddress(string text, out PlcAddress address) => parser.TryParse(text, out address);
        public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ushort[]> ReadWordsAsync(PlcAddress start, int wordCount, CancellationToken cancellationToken = default) => Task.FromResult(new ushort[wordCount]);
        public Task WriteWordsAsync(PlcAddress start, ushort[] words, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
