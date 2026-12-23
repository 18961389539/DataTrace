using System.Collections.Concurrent;
using System.Diagnostics;
using DataTrace.Domain.Entities;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Compatibility;
using DataTrace.Plc.Planning;
using DataTrace.Plc.Queue;

namespace DataTrace.Collector;

/// <summary>受控只读性能测试的负载上限：窗口时长、请求/字数预算、候选数量、请求间隔与冷却时间。</summary>
public sealed record PlcReadPerformanceTestPolicy(
    int WindowSeconds = 60,
    int MaxRequests = 64,
    int MaxTotalWords = 16384,
    int MaxCandidatePlans = 3,
    int RequestIntervalMs = 20,
    int CooldownSeconds = 10)
{
    public static PlcReadPerformanceTestPolicy Default { get; } = new();

    public TimeSpan WindowDuration => TimeSpan.FromSeconds(Math.Clamp(WindowSeconds, 5, 300));

    public TimeSpan Cooldown => TimeSpan.FromSeconds(Math.Max(0, CooldownSeconds));
}

/// <summary>单个候选读取计划的受控只读实测结果。</summary>
public sealed record PlcCandidateVerificationResult(
    string CandidateKey,
    string CandidateName,
    bool Ok,
    int RequestCount,
    int TotalWordsRead,
    double TotalElapsedMs,
    double AverageDurationMs,
    double P95DurationMs,
    double MaxDurationMs,
    IReadOnlyList<long> DurationsMs,
    string? Error);

/// <summary>一次受控调试窗口内的候选读取计划只读验证结果。</summary>
public sealed record PlcReadPlanVerificationResult(
    int PlcConnectionId,
    string PlcName,
    DateTime StartedAt,
    DateTime FinishedAt,
    bool Ok,
    bool BudgetExceeded,
    string? StoppedReason,
    IReadOnlyList<PlcCandidateVerificationResult> Candidates,
    string WindowSummary)
{
    public static PlcReadPlanVerificationResult Failed(PlcConnection connection, string reason)
        => new(
            connection.Id,
            connection.Name,
            DateTime.Now,
            DateTime.Now,
            false,
            false,
            reason,
            [],
            $"未执行受控只读验证：{reason}");
}

public interface IPlcReadPerformanceVerifier
{
    PlcReadPerformanceTestPolicy Policy { get; }

    /// <summary>当前是否允许对指定 PLC 执行受控只读验证；null 表示允许，否则为可读原因。</summary>
    string? UnavailableReason(int plcConnectionId);

    /// <summary>
    /// 在受控调试窗口内按候选计划执行低优先级只读读取并统计耗时。
    /// 不下发任何写入、不修改配置；请求次数/读取字数/窗口时长受 <see cref="Policy"/> 硬限制，
    /// 并与工站试读/单点试读共用同一 PLC 串行闸门，生产采集优先占用队列。
    /// </summary>
    Task<PlcReadPlanVerificationResult> VerifyAsync(
        PlcConnection connection,
        IReadOnlyList<Station> stations,
        IReadOnlyList<PlcReadPlanCandidate> candidates,
        bool debugWindowConfirmed,
        CancellationToken cancellationToken = default);
}

public sealed class PlcReadPerformanceVerifier : IPlcReadPerformanceVerifier
{
    private readonly IPlcQueueAccess _queues;
    private readonly INonProductionWorkGate _gate;
    private readonly TrialRequestGate _requests;
    private readonly ConcurrentDictionary<int, DateTime> _lastRunAt = new();

    public PlcReadPerformanceVerifier(
        IPlcQueueAccess queues,
        INonProductionWorkGate gate,
        TrialRequestGate requests,
        PlcReadPerformanceTestPolicy? policy = null)
    {
        _queues = queues ?? throw new ArgumentNullException(nameof(queues));
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        _requests = requests ?? throw new ArgumentNullException(nameof(requests));
        Policy = policy ?? PlcReadPerformanceTestPolicy.Default;
    }

    public PlcReadPerformanceTestPolicy Policy { get; }

    public string? UnavailableReason(int plcConnectionId)
    {
        var key = TrialRequestGate.PlcKey(plcConnectionId);
        if (_requests.IsBusy(key))
        {
            return TrialRequestGate.BusyMessage;
        }

        if (_gate.IsThrottled(plcConnectionId, NonProductionWorkKind.TrialRead, out var throttleReason))
        {
            return throttleReason ?? "采集器当前处于慢工站/积压保护状态，已暂停非生产性试读。";
        }

        if (!_queues.TryGetTrialQueue(plcConnectionId, out var queue, out var queueReason))
        {
            return queueReason ?? "该 PLC 连接当前没有可用采集队列。";
        }

        if (queue.IsCoolingDown)
        {
            return "PLC 处于断线冷却期（刚怀疑断过线），冷却结束后再执行受控只读验证。";
        }

        if (_lastRunAt.TryGetValue(plcConnectionId, out var lastRun))
        {
            var elapsed = DateTime.Now - lastRun;
            if (elapsed >= TimeSpan.Zero && elapsed < Policy.Cooldown)
            {
                var remaining = Math.Ceiling((Policy.Cooldown - elapsed).TotalSeconds);
                return $"冷却中：距上次受控只读验证不足 {Policy.Cooldown.TotalSeconds:0} 秒，请 {remaining:0} 秒后再试，避免额外通信负载。";
            }
        }

        return null;
    }

    public async Task<PlcReadPlanVerificationResult> VerifyAsync(
        PlcConnection connection,
        IReadOnlyList<Station> stations,
        IReadOnlyList<PlcReadPlanCandidate> candidates,
        bool debugWindowConfirmed,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(stations);
        ArgumentNullException.ThrowIfNull(candidates);
        if (!debugWindowConfirmed)
        {
            return PlcReadPlanVerificationResult.Failed(
                connection,
                "请先确认当前处于受控调试窗口（停线或低负载窗口），测试只发送低优先级只读请求。");
        }

        if (candidates.Count == 0)
        {
            return PlcReadPlanVerificationResult.Failed(connection, "没有可验证的候选读取计划。");
        }

        var unavailable = UnavailableReason(connection.Id);
        if (unavailable is not null)
        {
            return PlcReadPlanVerificationResult.Failed(connection, unavailable);
        }

        var gateKey = TrialRequestGate.PlcKey(connection.Id);
        if (!_requests.TryEnter(gateKey, out var busyReason))
        {
            return PlcReadPlanVerificationResult.Failed(connection, busyReason ?? TrialRequestGate.BusyMessage);
        }

        var startedAt = DateTime.Now;
        _lastRunAt[connection.Id] = startedAt;
        try
        {
            if (_gate.IsThrottled(connection.Id, NonProductionWorkKind.TrialRead, out var throttleReason))
            {
                return PlcReadPlanVerificationResult.Failed(
                    connection,
                    throttleReason ?? "采集器当前处于慢工站/积压保护状态，已暂停非生产性试读。");
            }

            if (!_queues.TryGetTrialQueue(connection.Id, out var queue, out var queueReason))
            {
                return PlcReadPlanVerificationResult.Failed(connection, queueReason ?? "该 PLC 连接当前没有可用采集队列。");
            }

            if (queue.IsCoolingDown)
            {
                return PlcReadPlanVerificationResult.Failed(connection, "PLC 处于断线冷却期，暂不能执行受控只读验证。");
            }

            var selected = candidates.Take(Math.Max(1, Policy.MaxCandidatePlans)).ToList();
            var compiledStations = new List<IReadOnlyList<AddressReadRequest>>();
            foreach (var station in stations
                         .Where(station => station.PlcConnectionId == connection.Id)
                         .OrderBy(station => station.Sequence)
                         .ThenBy(station => station.Id))
            {
                try
                {
                    var plan = StationAcquisitionPlanner.Compile(station, connection, queue.Driver);
                    if (plan.Requests.Count > 0)
                    {
                        compiledStations.Add(plan.Requests.Values.ToList());
                    }
                }
                catch (Exception ex) when (ex is PlcDriverException or ArgumentException)
                {
                    return PlcReadPlanVerificationResult.Failed(
                        connection,
                        $"工站 {station.Code} 读取计划编译失败：{ex.Message}");
                }
            }

            if (compiledStations.Count == 0)
            {
                return PlcReadPlanVerificationResult.Failed(connection, "该 PLC 下没有可验证的点位或曲线读取请求。");
            }

            var capabilityMaxWords = Math.Max(1, PlcConnectionCapabilityTable
                .For(connection, queue.Driver.Capabilities).MaxWordsPerRead);
            var results = new List<PlcCandidateVerificationResult>();
            var totalRequests = 0;
            var totalWords = 0;
            var budgetExceeded = false;
            string? stoppedReason = null;
            using var windowCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            windowCts.CancelAfter(Policy.WindowDuration);

            foreach (var candidate in selected)
            {
                var blocks = BuildBlocks(compiledStations, candidate, capabilityMaxWords);
                var requestCount = blocks.Count;
                var wordCount = blocks.Sum(block => block.WordCount);
                if (requestCount == 0)
                {
                    results.Add(new PlcCandidateVerificationResult(
                        candidate.Key, candidate.Name, false, 0, 0, 0, 0, 0, 0, [], "候选读取计划没有可执行的字块"));
                    stoppedReason = $"候选「{candidate.Name}」没有可执行的字块，已停止后续测试。";
                    break;
                }

                if (totalRequests + requestCount > Policy.MaxRequests
                    || totalWords + wordCount > Policy.MaxTotalWords)
                {
                    budgetExceeded = true;
                    stoppedReason =
                        $"受控窗口负载预算不足：「{candidate.Name}」需要 {requestCount} 次请求 / {wordCount} 字，继续执行将超过上限（最多 {Policy.MaxRequests} 次请求 / {Policy.MaxTotalWords} 字），已停止后续候选。";
                    break;
                }

                var durations = new List<long>(requestCount);
                string? candidateError = null;
                var candidateTimer = Stopwatch.StartNew();
                var windowExpired = false;
                try
                {
                    foreach (var block in blocks)
                    {
                        if (Policy.RequestIntervalMs > 0)
                        {
                            await Task.Delay(Policy.RequestIntervalMs, windowCts.Token).ConfigureAwait(false);
                        }

                        var blockTimer = Stopwatch.StartNew();
                        await queue.ReadWordsAsync(
                                block.StartAddress(),
                                block.WordCount,
                                PlcQueuePriority.Low,
                                windowCts.Token)
                            .ConfigureAwait(false);
                        blockTimer.Stop();
                        durations.Add(blockTimer.ElapsedMilliseconds);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException) when (windowCts.IsCancellationRequested)
                {
                    windowExpired = true;
                    candidateError = $"受控调试窗口已到期（{Policy.WindowDuration.TotalSeconds:0} 秒），候选读取未完成";
                }
                catch (Exception ex) when (ex is PlcDriverException or InvalidOperationException or TimeoutException or IOException)
                {
                    candidateError = $"读取失败：{ex.Message}";
                }

                candidateTimer.Stop();
                var ok = candidateError is null && durations.Count == requestCount;
                results.Add(BuildCandidateResult(
                    candidate,
                    ok,
                    ok ? requestCount : durations.Count,
                    ok ? wordCount : 0,
                    candidateTimer.Elapsed.TotalMilliseconds,
                    durations,
                    ok ? null : candidateError ?? "读取未完成"));
                if (!ok)
                {
                    stoppedReason = windowExpired
                        ? $"受控调试窗口已到期（{Policy.WindowDuration.TotalSeconds:0} 秒），已停止后续读取。"
                        : $"候选「{candidate.Name}」读取失败，已停止后续测试以限制额外通信负载：{candidateError}";
                    break;
                }

                totalRequests += requestCount;
                totalWords += wordCount;
            }

            var finishedAt = DateTime.Now;
            var okCount = results.Count(result => result.Ok);
            var summary =
                $"受控窗口 {startedAt:HH:mm:ss}–{finishedAt:HH:mm:ss}（上限 {Policy.WindowDuration.TotalSeconds:0} 秒）：完成 {okCount}/{selected.Count} 个候选，共 {totalRequests} 次只读请求 / {totalWords} 字，全部为低优先级只读、无写入。";
            if (!string.IsNullOrWhiteSpace(stoppedReason))
            {
                summary += " " + stoppedReason;
            }

            return new PlcReadPlanVerificationResult(
                connection.Id,
                connection.Name,
                startedAt,
                finishedAt,
                results.Count > 0 && results.All(result => result.Ok) && stoppedReason is null,
                budgetExceeded,
                stoppedReason,
                results,
                summary);
        }
        finally
        {
            _requests.Exit(gateKey);
        }
    }

    private static List<ReadBlock> BuildBlocks(
        IReadOnlyList<IReadOnlyList<AddressReadRequest>> stationRequests,
        PlcReadPlanCandidate candidate,
        int capabilityMaxWords)
    {
        var maxWords = Math.Clamp(candidate.MaxWordsPerRead, 1, Math.Max(1, capabilityMaxWords));
        var mergeGap = Math.Max(0, candidate.MergeGapWords);
        var blocks = new List<ReadBlock>();
        foreach (var requests in stationRequests)
        {
            blocks.AddRange(ReadPlanBuilder.Build(requests, maxWords, mergeGap).Blocks);
        }

        return blocks;
    }

    private static PlcCandidateVerificationResult BuildCandidateResult(
        PlcReadPlanCandidate candidate,
        bool ok,
        int requestCount,
        int totalWords,
        double totalElapsedMs,
        IReadOnlyList<long> durations,
        string? error)
    {
        var average = durations.Count == 0 ? 0 : durations.Average();
        var p95 = Percentile(durations, 0.95);
        var max = durations.Count == 0 ? 0 : durations.Max();
        return new PlcCandidateVerificationResult(
            candidate.Key,
            candidate.Name,
            ok,
            requestCount,
            totalWords,
            Math.Round(totalElapsedMs, 1),
            Math.Round(average, 2),
            Math.Round(p95, 2),
            max,
            durations.ToList(),
            error);
    }

    private static double Percentile(IReadOnlyList<long> values, double percentile)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        var sorted = values.OrderBy(value => value).ToArray();
        var index = Math.Clamp((int)Math.Ceiling(percentile * sorted.Length) - 1, 0, sorted.Length - 1);
        return sorted[index];
    }
}
