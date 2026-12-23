using System.Collections.Concurrent;
using DataTrace.Application.Acquisition;
using DataTrace.Application.Configuration;
using DataTrace.Domain.Acquisition;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using Microsoft.Extensions.Logging;

namespace DataTrace.Collector;

/// <summary>
/// 采集策略执行核心：按策略决定是否采样、如何判定变化/条件/事件，并把结果写入采集记录存档。
/// 所有时间由调用方传入，采样通过委托注入（生产复用 <see cref="IStationTrialReader"/>），便于确定性测试。
/// </summary>
public sealed class AcquisitionStrategyProcessor
{
    private const int MaxConditionalSamples = 20_000;

    private sealed record ChangeValue(double? Numeric, string Text, DataQuality Quality, bool ReadFailed, bool OutOfLimit);

    private sealed class StationState
    {
        public required AcquisitionStrategyConfig Config { get; init; }
        public required string Signature { get; init; }
        public DateTime? NextDueAt { get; set; }
        public DateTime? LastCapturedAt { get; set; }

        public bool HasChangeBaseline { get; set; }
        public Dictionary<string, ChangeValue> ChangeBaseline { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public bool PendingChange { get; set; }

        public bool ConditionalActive { get; set; }
        public DateTime ConditionalStartedAt { get; set; }
        public List<AcquisitionSample> ConditionalSamples { get; set; } = [];
        public bool ConditionalTruncated { get; set; }
        public bool AwaitingConditionClear { get; set; }

        public DateTime? BurstStartedAt { get; set; }
        public List<AcquisitionSample> BurstSamples { get; set; } = [];

        public EventPrePostBuffer? EventBuffer { get; init; }
        public bool EventConditionActive { get; set; }

        public bool FileBaselineInitialized { get; set; }
        public string? LastFilePathSignature { get; set; }
        public string? PendingFileSignature { get; set; }
        public DateTime? PendingFileSince { get; set; }
    }

    private readonly IAcquisitionCaptureStore _store;
    private readonly ILogger<AcquisitionStrategyProcessor>? _logger;
    private readonly ConcurrentDictionary<int, StationState> _states = new();
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _gates = new();

    public AcquisitionStrategyProcessor(IAcquisitionCaptureStore store, ILogger<AcquisitionStrategyProcessor>? logger = null)
    {
        _store = store;
        _logger = logger;
    }

    /// <summary>
    /// 定时策略入口：宿主循环每次调用；内部判断是否到期，未到期直接返回 null。
    /// 到期时通过 <paramref name="read"/> 采样，并按策略生成/保存记录。
    /// </summary>
    public async Task<AcquisitionCaptureRecord?> TickAsync(
        Station station,
        AppConfigurationSnapshot snapshot,
        DateTime now,
        Func<Station, CancellationToken, Task<StationTrialResult>> read,
        CancellationToken cancellationToken = default)
    {
        if (!AcquisitionStrategyConfig.TryParse(station.AcquisitionStrategyJson, out var parsed)
            || !AcquisitionStrategyConfig.IsScheduledPolling(parsed))
        {
            return null;
        }

        var gate = _gates.GetOrAdd(station.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = GetState(station, parsed);
            var config = state.Config;
            var isDue = state.NextDueAt is not { } dueAt || now >= dueAt;

            // 事件后阶段到期且本轮未到采样周期：直接把已完成的事件记录收尾存档。
            // 若本轮恰好到期，则先读取边界样本再在 ProcessCore 中收尾，保证异常后最后一刻的数据不丢。
            if (config.Kind == AcquisitionStrategyKind.EventPrePost && !isDue)
            {
                if (state.EventBuffer?.CompleteIfDue(now) == true)
                {
                    var completed = await SaveCompletedEventsAsync(state, station, config, cancellationToken).ConfigureAwait(false);
                    if (completed is not null)
                    {
                        state.NextDueAt = now.AddMilliseconds(config.IntervalMs);
                        return completed;
                    }
                }
            }

            if (!isDue)
            {
                return null;
            }

            if (config.Kind == AcquisitionStrategyKind.FileTriggered
                && !PrepareFileTrigger(station, state, config, now))
            {
                return null;
            }

            StationTrialResult result;
            try
            {
                result = await read(station, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                result = StationTrialResult.Failed($"读取失败：{ex.Message}", now);
                _logger?.LogWarning(ex, "采集策略读取工站 {Station} 失败", station.Code);
            }

            try
            {
                return await ProcessCoreAsync(station, snapshot, state, config, result, now, read, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                state.NextDueAt = now.AddMilliseconds(Math.Max(50, config.IntervalMs));
                _logger?.LogError(ex, "采集策略处理工站 {Station} 失败", station.Code);
                return null;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>手动采集：立即读取一次并保存（调试/实验室），多设备联合策略会同步读取关联设备。</summary>
    public async Task<AcquisitionCaptureOutcome> CaptureManualAsync(
        Station station,
        AppConfigurationSnapshot snapshot,
        DateTime now,
        Func<Station, CancellationToken, Task<StationTrialResult>> read,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        var config = AcquisitionStrategyConfig.TryParse(station.AcquisitionStrategyJson, out var parsed)
            ? parsed
            : AcquisitionStrategyCatalog.DefaultConfig(AcquisitionStrategyKind.Manual);
        config.Normalize();

        var gate = _gates.GetOrAdd(station.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = GetState(station, config);
            var effectiveConfig = state.Config;

            if (effectiveConfig.Kind == AcquisitionStrategyKind.MultiDeviceJoint)
            {
                var joint = await BuildJointCaptureAsync(
                    station, snapshot, effectiveConfig,
                    string.IsNullOrWhiteSpace(reason) ? "手动采集（多设备联合）" : reason.Trim(),
                    AcquisitionStrategyKind.Manual, now, read, cancellationToken).ConfigureAwait(false);
                await _store.SaveAsync(joint.Capture, cancellationToken).ConfigureAwait(false);
                return joint.Ok
                    ? new AcquisitionCaptureOutcome(true, "手动联合采集完成", joint.Capture)
                    : new AcquisitionCaptureOutcome(false, joint.Error ?? "手动联合采集读取失败", joint.Capture);
            }

            StationTrialResult result;
            try
            {
                result = await read(station, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                result = StationTrialResult.Failed($"读取失败：{ex.Message}", now);
            }

            var sample = AcquisitionCaptureFactory.FromTrial(station, result, effectiveConfig.IncludeCurves);
            var deviceState = AcquisitionCaptureFactory.BuildDeviceState(station, result, sample, effectiveConfig, now);
            var alarms = effectiveConfig.IncludeAlarms ? AcquisitionCaptureFactory.EvaluateAlarms(station, result) : [];
            var recipeModel = effectiveConfig.IncludeProductInfo ? snapshot.ActiveRecipe?.Code : null;
            var capture = CreateSingleSampleCapture(
                station, effectiveConfig, AcquisitionStrategyKind.Manual,
                string.IsNullOrWhiteSpace(reason) ? "手动采集（调试/实验室）" : reason.Trim(),
                sample, alarms, deviceState, recipeModel, now);
            capture.Metadata["读取结果"] = result.Ok ? "成功" : "失败";
            if (effectiveConfig.Kind == AcquisitionStrategyKind.HighSpeedContinuous)
            {
                capture.AccuracyNote = AcquisitionStrategyCatalog.HighSpeedAccuracyNote;
            }

            await _store.SaveAsync(capture, cancellationToken).ConfigureAwait(false);
            return result.Ok
                ? new AcquisitionCaptureOutcome(true, "手动采集完成", capture)
                : new AcquisitionCaptureOutcome(false, $"手动采集读取失败：{result.Error}", capture);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>手动触发事件前后记录：立即读取当前快照加入缓存并开始异常后采集阶段。</summary>
    public async Task<AcquisitionCaptureOutcome> TriggerEventAsync(
        Station station,
        AppConfigurationSnapshot snapshot,
        DateTime now,
        Func<Station, CancellationToken, Task<StationTrialResult>> read,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        if (!AcquisitionStrategyConfig.TryParse(station.AcquisitionStrategyJson, out var parsed)
            || parsed.Kind != AcquisitionStrategyKind.EventPrePost)
        {
            return AcquisitionCaptureOutcome.Fail("当前工站未配置「事件前后采集」策略，无法触发事件记录");
        }

        var gate = _gates.GetOrAdd(station.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = GetState(station, parsed);
            var config = state.Config;
            var buffer = state.EventBuffer!;
            if (buffer.HasActiveEvent)
            {
                return AcquisitionCaptureOutcome.Fail("已有一条事件前后记录正在采集异常后数据，请等待其完成");
            }

            StationTrialResult result;
            try
            {
                result = await read(station, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                result = StationTrialResult.Failed($"读取失败：{ex.Message}", now);
            }

            if (!result.Ok)
            {
                return AcquisitionCaptureOutcome.Fail($"触发事件记录失败：{result.Error}");
            }

            var sample = AcquisitionCaptureFactory.FromTrial(station, result, config.IncludeCurves);
            var alarms = config.IncludeAlarms ? AcquisitionCaptureFactory.EvaluateAlarms(station, result) : [];
            var deviceState = AcquisitionCaptureFactory.BuildDeviceState(station, result, sample, config, now);
            var productCode = config.IncludeProductInfo ? sample.PalletCode : null;
            var recipeModel = config.IncludeProductInfo ? snapshot.ActiveRecipe?.Code : null;
            buffer.Add(sample, now);
            var triggered = buffer.Trigger(now, new EventTriggerContext(
                string.IsNullOrWhiteSpace(reason) ? "手动触发事件记录" : reason.Trim(),
                productCode,
                recipeModel,
                alarms,
                config.IncludeCurves ? sample.Curves.Select(AcquisitionSample.CloneCurve).ToList() : null,
                deviceState,
                new Dictionary<string, string> { ["触发方式"] = "手动触发" },
                now));
            state.EventConditionActive = true;
            state.NextDueAt = now.AddMilliseconds(config.IntervalMs);
            if (!triggered)
            {
                return AcquisitionCaptureOutcome.Fail("事件触发被忽略：已有事件记录进行中");
            }

            var completed = await SaveCompletedEventsAsync(state, station, config, cancellationToken).ConfigureAwait(false);
            if (completed is not null)
            {
                return new AcquisitionCaptureOutcome(true, "事件前后记录已保存", completed);
            }

            return new AcquisitionCaptureOutcome(
                true,
                $"事件已触发，将继续采集异常后 {config.PostSeconds} 秒数据后自动保存");
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>事件采样期间仅追加缓存（用于宿主在事件后阶段补采样，不改变调度）。</summary>
    public async Task<AcquisitionCaptureRecord?> AppendEventSampleAsync(
        Station station,
        AppConfigurationSnapshot snapshot,
        DateTime now,
        StationTrialResult result,
        CancellationToken cancellationToken = default)
    {
        if (!AcquisitionStrategyConfig.TryParse(station.AcquisitionStrategyJson, out var parsed)
            || parsed.Kind != AcquisitionStrategyKind.EventPrePost)
        {
            return null;
        }

        var gate = _gates.GetOrAdd(station.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = GetState(station, parsed);
            var config = state.Config;
            var buffer = state.EventBuffer!;
            if (!result.Ok)
            {
                return null;
            }

            var sample = AcquisitionCaptureFactory.FromTrial(station, result, config.IncludeCurves);
            var deviceState = AcquisitionCaptureFactory.BuildDeviceState(station, result, sample, config, now);
            buffer.Add(sample, now);
            if (buffer.CompleteIfDue(now))
            {
                return await SaveCompletedEventsAsync(state, station, config, cancellationToken).ConfigureAwait(false);
            }

            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<AcquisitionCaptureRecord?> ProcessCoreAsync(
        Station station,
        AppConfigurationSnapshot snapshot,
        StationState state,
        AcquisitionStrategyConfig config,
        StationTrialResult result,
        DateTime now,
        Func<Station, CancellationToken, Task<StationTrialResult>> read,
        CancellationToken cancellationToken)
    {
        switch (config.Kind)
        {
            case AcquisitionStrategyKind.FixedPeriod:
                return await HandleFixedPeriodAsync(station, state, config, result, now, snapshot, cancellationToken)
                    .ConfigureAwait(false);
            case AcquisitionStrategyKind.ChangeDriven:
                return await HandleChangeDrivenAsync(station, state, config, result, now, snapshot, cancellationToken)
                    .ConfigureAwait(false);
            case AcquisitionStrategyKind.Conditional:
                return await HandleConditionalAsync(station, state, config, result, now, snapshot, cancellationToken)
                    .ConfigureAwait(false);
            case AcquisitionStrategyKind.HighSpeedContinuous:
                return await HandleHighSpeedAsync(station, state, config, result, now, snapshot, cancellationToken)
                    .ConfigureAwait(false);
            case AcquisitionStrategyKind.EventPrePost:
                return await HandleEventPrePostAsync(station, state, config, result, now, snapshot, cancellationToken)
                    .ConfigureAwait(false);
            case AcquisitionStrategyKind.FileTriggered:
                return await HandleFileTriggeredAsync(station, state, config, result, now, snapshot, cancellationToken)
                    .ConfigureAwait(false);
            case AcquisitionStrategyKind.MultiDeviceJoint:
                return await HandleMultiDeviceJointAsync(station, state, config, result, now, snapshot, read, cancellationToken)
                    .ConfigureAwait(false);
            default:
                state.NextDueAt = now.AddMilliseconds(Math.Max(50, config.IntervalMs));
                return null;
        }
    }

    private async Task<AcquisitionCaptureRecord?> HandleFixedPeriodAsync(
        Station station,
        StationState state,
        AcquisitionStrategyConfig config,
        StationTrialResult result,
        DateTime now,
        AppConfigurationSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        state.NextDueAt = now.AddMilliseconds(config.IntervalMs);
        if (!result.Ok)
        {
            return null;
        }

        var sample = AcquisitionCaptureFactory.FromTrial(station, result, config.IncludeCurves);
        var deviceState = AcquisitionCaptureFactory.BuildDeviceState(station, result, sample, config, now);
        var alarms = config.IncludeAlarms ? AcquisitionCaptureFactory.EvaluateAlarms(station, result) : [];
        var capture = CreateSingleSampleCapture(
            station, config, config.Kind, "固定周期采集", sample, alarms, deviceState,
            config.IncludeProductInfo ? snapshot.ActiveRecipe?.Code : null, now);
        await _store.SaveAsync(capture, cancellationToken).ConfigureAwait(false);
        return capture;
    }

    private async Task<AcquisitionCaptureRecord?> HandleChangeDrivenAsync(
        Station station,
        StationState state,
        AcquisitionStrategyConfig config,
        StationTrialResult result,
        DateTime now,
        AppConfigurationSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        state.NextDueAt = now.AddMilliseconds(config.IntervalMs);
        if (!result.Ok)
        {
            return null;
        }

        var sample = AcquisitionCaptureFactory.FromTrial(station, result, config.IncludeCurves);
        var current = BuildChangeSnapshot(sample);
        if (!state.HasChangeBaseline)
        {
            state.ChangeBaseline = current;
            state.HasChangeBaseline = true;
            state.PendingChange = false;
            return null;
        }

        var changes = DetectChanges(state.ChangeBaseline, current, config.ChangeDeadband);
        if (changes.Count == 0)
        {
            state.PendingChange = false;
            return null;
        }

        state.PendingChange = true;
        if (state.LastCapturedAt is { } last && config.DebounceMs > 0 && (now - last).TotalMilliseconds < config.DebounceMs)
        {
            return null;
        }

        var deviceState = AcquisitionCaptureFactory.BuildDeviceState(station, result, sample, config, now);
        var alarms = config.IncludeAlarms ? AcquisitionCaptureFactory.EvaluateAlarms(station, result) : [];
        var summary = string.Join("、", changes.Take(5));
        if (changes.Count > 5)
        {
            summary += $" 等 {changes.Count} 项";
        }

        var capture = CreateSingleSampleCapture(
            station, config, config.Kind, $"数据变化：{summary}", sample, alarms, deviceState,
            config.IncludeProductInfo ? snapshot.ActiveRecipe?.Code : null, now);
        capture.Metadata["变化点数"] = changes.Count.ToString();
        capture.Metadata["死区"] = config.ChangeDeadband.ToString("0.######");
        capture.Metadata["变化摘要"] = string.Join("；", changes);
        state.ChangeBaseline = current;
        state.PendingChange = false;
        state.LastCapturedAt = now;
        await _store.SaveAsync(capture, cancellationToken).ConfigureAwait(false);
        return capture;
    }

    private async Task<AcquisitionCaptureRecord?> HandleConditionalAsync(
        Station station,
        StationState state,
        AcquisitionStrategyConfig config,
        StationTrialResult result,
        DateTime now,
        AppConfigurationSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        state.NextDueAt = now.AddMilliseconds(config.IntervalMs);
        if (!result.Ok)
        {
            return null;
        }

        var sample = AcquisitionCaptureFactory.FromTrial(station, result, config.IncludeCurves);
        var variables = BuildVariables(sample);
        var startOk = TagExpressionEngine.TryEvaluateCondition(
            config.StartConditionExpression, variables, out var startSatisfied, out _);
        if (!startOk)
        {
            return null;
        }

        var stopSatisfied = false;
        if (!string.IsNullOrWhiteSpace(config.StopConditionExpression))
        {
            if (TagExpressionEngine.TryEvaluateCondition(
                    config.StopConditionExpression, variables, out var stop, out _))
            {
                stopSatisfied = stop;
            }
        }

        if (!state.ConditionalActive)
        {
            if (state.AwaitingConditionClear && !startSatisfied)
            {
                state.AwaitingConditionClear = false;
            }

            if (!startSatisfied || state.AwaitingConditionClear)
            {
                return null;
            }

            state.ConditionalActive = true;
            state.ConditionalStartedAt = now;
            state.ConditionalSamples = [sample];
            state.ConditionalTruncated = false;
            var maxElapsed = (now - state.ConditionalStartedAt).TotalMilliseconds >= config.MaxRecordSeconds * 1000d;
            if (stopSatisfied || maxElapsed)
            {
                return await FinishConditionalAsync(station, state, config, result, now, snapshot, sample, cancellationToken)
                    .ConfigureAwait(false);
            }

            return null;
        }

        state.ConditionalSamples.Add(sample);
        var shouldStop = stopSatisfied
                         || (now - state.ConditionalStartedAt).TotalMilliseconds >= config.MaxRecordSeconds * 1000d
                         || state.ConditionalSamples.Count >= MaxConditionalSamples;
        if (state.ConditionalSamples.Count >= MaxConditionalSamples)
        {
            state.ConditionalTruncated = true;
            shouldStop = true;
        }

        if (!shouldStop)
        {
            return null;
        }

        return await FinishConditionalAsync(station, state, config, result, now, snapshot, sample, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<AcquisitionCaptureRecord?> FinishConditionalAsync(
        Station station,
        StationState state,
        AcquisitionStrategyConfig config,
        StationTrialResult result,
        DateTime now,
        AppConfigurationSnapshot snapshot,
        AcquisitionSample lastSample,
        CancellationToken cancellationToken)
    {
        var deviceState = AcquisitionCaptureFactory.BuildDeviceState(station, result, lastSample, config, now);
        var alarms = config.IncludeAlarms ? AcquisitionCaptureFactory.EvaluateAlarms(station, result) : [];
        var capture = new AcquisitionCaptureRecord
        {
            StationId = station.Id,
            StationCode = station.Code,
            StationName = station.Name,
            StrategyKind = config.Kind,
            TriggerReason = $"条件采集：{config.StartConditionExpression}",
            StartedAt = state.ConditionalSamples[0].At,
            TriggeredAt = state.ConditionalStartedAt,
            CompletedAt = now,
            ProductCode = config.IncludeProductInfo ? state.ConditionalSamples[0].PalletCode : null,
            RecipeModel = config.IncludeProductInfo ? snapshot.ActiveRecipe?.Code : null,
            Samples = state.ConditionalSamples,
            Curves = lastSample.Curves.Select(AcquisitionSample.CloneCurve).ToList(),
            Alarms = alarms,
            DeviceState = deviceState,
            Metadata = new Dictionary<string, string>
            {
                ["启动条件"] = config.StartConditionExpression,
                ["停止条件"] = string.IsNullOrWhiteSpace(config.StopConditionExpression)
                    ? "启动条件不再满足/达到最长时长"
                    : config.StopConditionExpression,
                ["样本数"] = state.ConditionalSamples.Count.ToString(),
                ["样本截断"] = state.ConditionalTruncated ? "是" : "否"
            }
        };

        state.ConditionalActive = false;
        state.ConditionalSamples = [];
        state.ConditionalTruncated = false;
        state.AwaitingConditionClear = true;
        await _store.SaveAsync(capture, cancellationToken).ConfigureAwait(false);
        return capture;
    }

    private async Task<AcquisitionCaptureRecord?> HandleHighSpeedAsync(
        Station station,
        StationState state,
        AcquisitionStrategyConfig config,
        StationTrialResult result,
        DateTime now,
        AppConfigurationSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        if (!result.Ok)
        {
            if (state.BurstSamples.Count == 0)
            {
                state.NextDueAt = now.AddMilliseconds(config.IntervalMs);
                return null;
            }

            var failedCapture = FinishHighSpeedCapture(station, state, config, result, now, snapshot, lastSample: null);
            await _store.SaveAsync(failedCapture, cancellationToken).ConfigureAwait(false);
            return failedCapture;
        }

        var sample = AcquisitionCaptureFactory.FromTrial(station, result, config.IncludeCurves);
        if (state.BurstStartedAt is null)
        {
            state.BurstStartedAt = now;
            state.BurstSamples = [sample];
            if (config.HighSpeedMaxSamples <= 1 || config.HighSpeedDurationMs <= 0)
            {
                var single = FinishHighSpeedCapture(station, state, config, result, now, snapshot, sample);
                await _store.SaveAsync(single, cancellationToken).ConfigureAwait(false);
                return single;
            }

            state.NextDueAt = now.AddMilliseconds(Math.Max(1, config.IntervalMs));
            return null;
        }

        state.BurstSamples.Add(sample);
        var elapsedMs = (now - state.BurstStartedAt.Value).TotalMilliseconds;
        var reachedDuration = elapsedMs >= config.HighSpeedDurationMs;
        var reachedMax = state.BurstSamples.Count >= config.HighSpeedMaxSamples;
        if (!reachedDuration && !reachedMax)
        {
            state.NextDueAt = now.AddMilliseconds(Math.Max(1, config.IntervalMs));
            return null;
        }

        var capture = FinishHighSpeedCapture(station, state, config, result, now, snapshot, sample);
        await _store.SaveAsync(capture, cancellationToken).ConfigureAwait(false);
        return capture;
    }

    private AcquisitionCaptureRecord FinishHighSpeedCapture(
        Station station,
        StationState state,
        AcquisitionStrategyConfig config,
        StationTrialResult result,
        DateTime now,
        AppConfigurationSnapshot snapshot,
        AcquisitionSample? lastSample)
    {
        var samples = state.BurstSamples;
        var startedAt = state.BurstStartedAt ?? now;
        var latest = lastSample ?? samples.LastOrDefault();
        var deviceState = AcquisitionCaptureFactory.BuildDeviceState(station, result, latest, config, now);
        var capture = new AcquisitionCaptureRecord
        {
            StationId = station.Id,
            StationCode = station.Code,
            StationName = station.Name,
            StrategyKind = config.Kind,
            TriggerReason = "高速连续采集（压力位移/曲线）",
            StartedAt = samples.Count > 0 ? samples[0].At : startedAt,
            TriggeredAt = startedAt,
            CompletedAt = now,
            ProductCode = config.IncludeProductInfo ? latest?.PalletCode : null,
            RecipeModel = config.IncludeProductInfo ? snapshot.ActiveRecipe?.Code : null,
            Samples = samples,
            Curves = latest is null ? [] : latest.Curves.Select(AcquisitionSample.CloneCurve).ToList(),
            Alarms = config.IncludeAlarms && latest is not null && result.Ok
                ? AcquisitionCaptureFactory.EvaluateAlarms(station, result)
                : [],
            DeviceState = deviceState,
            AccuracyNote = config.HighSpeedUsesDeviceBuffer
                ? "曲线来源声明：设备侧缓存/专用采集设备。"
                : AcquisitionStrategyCatalog.HighSpeedAccuracyNote,
            Metadata = new Dictionary<string, string>
            {
                ["采样点数"] = samples.Count.ToString(),
                ["声明采样间隔(ms)"] = config.IntervalMs.ToString(),
                ["单次时长(ms)"] = config.HighSpeedDurationMs.ToString(),
                ["最大采样点数"] = config.HighSpeedMaxSamples.ToString(),
                ["设备侧缓存/专用采集设备"] = config.HighSpeedUsesDeviceBuffer ? "是" : "否",
                ["精度提示"] = AcquisitionStrategyCatalog.HighSpeedAccuracyNote
            }
        };

        state.BurstStartedAt = null;
        state.BurstSamples = [];
        state.NextDueAt = now.AddMilliseconds(Math.Max(1, config.IntervalMs));
        return capture;
    }

    private async Task<AcquisitionCaptureRecord?> HandleEventPrePostAsync(
        Station station,
        StationState state,
        AcquisitionStrategyConfig config,
        StationTrialResult result,
        DateTime now,
        AppConfigurationSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        state.NextDueAt = now.AddMilliseconds(config.IntervalMs);
        var buffer = state.EventBuffer!;
        if (!result.Ok)
        {
            if (buffer.CompleteIfDue(now))
            {
                return await SaveCompletedEventsAsync(state, station, config, cancellationToken).ConfigureAwait(false);
            }

            return null;
        }

        var sample = AcquisitionCaptureFactory.FromTrial(station, result, config.IncludeCurves);
        var alarms = config.IncludeAlarms ? AcquisitionCaptureFactory.EvaluateAlarms(station, result) : [];
        var deviceState = AcquisitionCaptureFactory.BuildDeviceState(station, result, sample, config, now);
        var productCode = config.IncludeProductInfo ? sample.PalletCode : null;
        var recipeModel = config.IncludeProductInfo ? snapshot.ActiveRecipe?.Code : null;
        buffer.Add(sample, now);

        var hit = EvaluateEventTrigger(station, config, result, sample, alarms, out var triggerReason);
        if (hit && !state.EventConditionActive && !buffer.HasActiveEvent)
        {
            state.EventConditionActive = true;
            buffer.Trigger(now, new EventTriggerContext(
                triggerReason,
                productCode,
                recipeModel,
                alarms,
                config.IncludeCurves ? sample.Curves.Select(AcquisitionSample.CloneCurve).ToList() : null,
                deviceState,
                new Dictionary<string, string> { ["触发方式"] = "自动判定" },
                now));
        }
        else if (!hit)
        {
            state.EventConditionActive = false;
        }

        if (buffer.CompleteIfDue(now))
        {
            return await SaveCompletedEventsAsync(state, station, config, cancellationToken).ConfigureAwait(false);
        }

        var drained = buffer.DrainCompleted();
        if (drained.Count > 0)
        {
            AcquisitionCaptureRecord? latest = null;
            foreach (var record in drained)
            {
                StampCapture(record, station);
                await _store.SaveAsync(record, cancellationToken).ConfigureAwait(false);
                latest = record;
            }

            return latest;
        }

        return null;
    }

    private bool EvaluateEventTrigger(
        Station station,
        AcquisitionStrategyConfig config,
        StationTrialResult result,
        AcquisitionSample sample,
        IReadOnlyList<AcquisitionAlarmSnapshot> alarms,
        out string reason)
    {
        var reasons = new List<string>();
        if (config.EventOnNg && (result.OutOfLimitCount > 0 || sample.Tags.Any(t => t.OutOfLimit)))
        {
            var first = sample.Tags.FirstOrDefault(t => t.OutOfLimit);
            reasons.Add(first is null ? "设备 NG（点位超限）" : $"设备 NG：{first.Name} 超限");
        }

        if (config.EventOnAlarm)
        {
            var matched = alarms.Where(a => a.Source == "设备报警").Select(a => a.Name).Distinct().ToList();
            if (matched.Count > 0)
            {
                reasons.Add($"设备报警：{string.Join("、", matched)}");
            }
        }

        if (!string.IsNullOrWhiteSpace(config.EventConditionExpression))
        {
            var variables = BuildVariables(sample);
            if (TagExpressionEngine.TryEvaluateCondition(
                    config.EventConditionExpression, variables, out var satisfied, out _)
                && satisfied)
            {
                reasons.Add($"事件条件：{config.EventConditionExpression}");
            }
        }

        reason = reasons.Count > 0 ? string.Join("；", reasons) : "";
        return reasons.Count > 0;
    }

    private bool PrepareFileTrigger(Station station, StationState state, AcquisitionStrategyConfig config, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(station.DataFilePath) || !File.Exists(station.DataFilePath))
        {
            state.PendingFileSignature = null;
            state.PendingFileSince = null;
            state.NextDueAt = now.AddMilliseconds(config.IntervalMs);
            return false;
        }

        FileInfo info;
        try
        {
            info = new FileInfo(station.DataFilePath);
            if (!info.Exists)
            {
                state.NextDueAt = now.AddMilliseconds(config.IntervalMs);
                return false;
            }
        }
        catch (IOException)
        {
            state.NextDueAt = now.AddMilliseconds(config.IntervalMs);
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            state.NextDueAt = now.AddMilliseconds(config.IntervalMs);
            return false;
        }

        var signature = $"{info.LastWriteTimeUtc.Ticks}:{info.Length}";
        if (!state.FileBaselineInitialized)
        {
            // 首次观测只建立基线，避免把启动前残留的旧文件当成一次新触发。
            state.FileBaselineInitialized = true;
            state.LastFilePathSignature = signature;
            state.PendingFileSignature = null;
            state.PendingFileSince = null;
            state.NextDueAt = now.AddMilliseconds(config.IntervalMs);
            return false;
        }

        if (string.Equals(state.LastFilePathSignature, signature, StringComparison.Ordinal))
        {
            state.PendingFileSignature = null;
            state.PendingFileSince = null;
            state.NextDueAt = now.AddMilliseconds(config.IntervalMs);
            return false;
        }

        if (!string.Equals(state.PendingFileSignature, signature, StringComparison.Ordinal))
        {
            state.PendingFileSignature = signature;
            state.PendingFileSince = now;
            state.NextDueAt = now.AddMilliseconds(config.IntervalMs);
            return false;
        }

        var since = state.PendingFileSince ?? now;
        var elapsed = (now - since).TotalMilliseconds;
        var stableWindow = Math.Max(0, station.DataFileStabilityWindowMs);
        if (elapsed < stableWindow)
        {
            var remaining = (int)Math.Ceiling(stableWindow - elapsed);
            state.NextDueAt = now.AddMilliseconds(Math.Max(20, Math.Min(config.IntervalMs, remaining)));
            return false;
        }

        if (station.DataFileMaxAgeMs > 0)
        {
            var age = now.ToUniversalTime() - info.LastWriteTimeUtc;
            if (age.TotalMilliseconds > station.DataFileMaxAgeMs)
            {
                // 文件过旧视为上一件残留：消费掉该签名，不生成记录。
                state.LastFilePathSignature = signature;
                state.PendingFileSignature = null;
                state.PendingFileSince = null;
                state.NextDueAt = now.AddMilliseconds(config.IntervalMs);
                return false;
            }
        }

        return true;
    }

    private async Task<AcquisitionCaptureRecord?> HandleFileTriggeredAsync(
        Station station,
        StationState state,
        AcquisitionStrategyConfig config,
        StationTrialResult result,
        DateTime now,
        AppConfigurationSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        if (!result.Ok)
        {
            // 文件可能尚未写完或读取失败：清除待定签名，下次周期重试。
            state.PendingFileSignature = null;
            state.PendingFileSince = null;
            state.NextDueAt = now.AddMilliseconds(config.IntervalMs);
            return null;
        }

        var sample = AcquisitionCaptureFactory.FromTrial(station, result, config.IncludeCurves);
        var deviceState = AcquisitionCaptureFactory.BuildDeviceState(station, result, sample, config, now);
        var alarms = config.IncludeAlarms ? AcquisitionCaptureFactory.EvaluateAlarms(station, result) : [];
        var fileName = string.IsNullOrWhiteSpace(station.DataFilePath)
            ? ""
            : Path.GetFileName(station.DataFilePath);
        var capture = CreateSingleSampleCapture(
            station, config, config.Kind,
            string.IsNullOrWhiteSpace(fileName) ? "文件触发采集" : $"文件触发：{fileName}",
            sample, alarms, deviceState,
            config.IncludeProductInfo ? snapshot.ActiveRecipe?.Code : null, now);
        capture.Metadata["数据文件"] = station.DataFilePath;
        capture.Metadata["文件稳定窗口(ms)"] = station.DataFileStabilityWindowMs.ToString();

        state.LastFilePathSignature = state.PendingFileSignature;
        state.PendingFileSignature = null;
        state.PendingFileSince = null;
        state.NextDueAt = now.AddMilliseconds(config.IntervalMs);
        await _store.SaveAsync(capture, cancellationToken).ConfigureAwait(false);
        return capture;
    }

    private async Task<AcquisitionCaptureRecord?> HandleMultiDeviceJointAsync(
        Station station,
        StationState state,
        AcquisitionStrategyConfig config,
        StationTrialResult result,
        DateTime now,
        AppConfigurationSnapshot snapshot,
        Func<Station, CancellationToken, Task<StationTrialResult>> read,
        CancellationToken cancellationToken)
    {
        state.NextDueAt = now.AddMilliseconds(config.IntervalMs);
        if (!result.Ok)
        {
            return null;
        }

        var joint = await BuildJointCaptureAsync(
            station, snapshot, config, "多设备联合采集（同步记录）",
            config.Kind, now,
            async (target, ct) => target.Id == station.Id
                ? result
                : await read(target, ct).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
        await _store.SaveAsync(joint.Capture, cancellationToken).ConfigureAwait(false);
        return joint.Capture;
    }

    private async Task<(AcquisitionCaptureRecord Capture, bool Ok, string? Error)> BuildJointCaptureAsync(
        Station primary,
        AppConfigurationSnapshot snapshot,
        AcquisitionStrategyConfig config,
        string reason,
        AcquisitionStrategyKind strategyKind,
        DateTime now,
        Func<Station, CancellationToken, Task<StationTrialResult>> read,
        CancellationToken cancellationToken)
    {
        var devices = new List<AcquisitionJointDevice>();
        StationTrialResult? primaryResult = null;
        try
        {
            primaryResult = await read(primary, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            primaryResult = StationTrialResult.Failed($"读取失败：{ex.Message}", now);
        }

        var primarySample = AcquisitionCaptureFactory.FromTrial(primary, primaryResult, config.IncludeCurves);
        devices.Add(new AcquisitionJointDevice
        {
            StationId = primary.Id,
            StationCode = primary.Code,
            StationName = primary.Name,
            Role = "主设备",
            At = primaryResult.At,
            ElapsedMs = primaryResult.ElapsedMs,
            Error = primaryResult.Error,
            PalletCode = primaryResult.PalletCode,
            Tags = primarySample.Tags,
            Curves = primarySample.Curves
        });

        var errors = new List<string>();
        if (!primaryResult.Ok)
        {
            errors.Add($"{primary.Code}：{primaryResult.Error}");
        }

        foreach (var linked in config.LinkedDevices)
        {
            var target = snapshot.Stations.FirstOrDefault(x => x.Id == linked.StationId);
            if (target is null)
            {
                var role = string.IsNullOrWhiteSpace(linked.Role) ? $"工站 #{linked.StationId}" : linked.Role;
                devices.Add(new AcquisitionJointDevice
                {
                    StationId = linked.StationId,
                    Role = role,
                    At = now,
                    Error = "关联工站不存在或已删除"
                });
                errors.Add($"{role}：关联工站不存在");
                continue;
            }

            StationTrialResult linkedResult;
            try
            {
                linkedResult = await read(target, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                linkedResult = StationTrialResult.Failed($"读取失败：{ex.Message}", now);
            }

            var linkedSample = AcquisitionCaptureFactory.FromTrial(target, linkedResult, config.IncludeCurves);
            devices.Add(new AcquisitionJointDevice
            {
                StationId = target.Id,
                StationCode = target.Code,
                StationName = target.Name,
                Role = string.IsNullOrWhiteSpace(linked.Role) ? target.Name : linked.Role,
                At = linkedResult.At,
                ElapsedMs = linkedResult.ElapsedMs,
                Error = linkedResult.Error,
                PalletCode = linkedResult.PalletCode,
                Tags = linkedSample.Tags,
                Curves = linkedSample.Curves
            });
            if (!linkedResult.Ok)
            {
                errors.Add($"{target.Code}：{linkedResult.Error}");
            }
        }

        var deviceState = AcquisitionCaptureFactory.BuildDeviceState(primary, primaryResult, primarySample, config, now);
        var capture = new AcquisitionCaptureRecord
        {
            StationId = primary.Id,
            StationCode = primary.Code,
            StationName = primary.Name,
            StrategyKind = strategyKind,
            TriggerReason = reason,
            StartedAt = devices.Min(d => d.At),
            TriggeredAt = now,
            CompletedAt = now,
            ProductCode = config.IncludeProductInfo ? primaryResult.PalletCode : null,
            RecipeModel = config.IncludeProductInfo ? snapshot.ActiveRecipe?.Code : null,
            JointDevices = devices,
            Curves = primarySample.Curves.Select(AcquisitionSample.CloneCurve).ToList(),
            Alarms = config.IncludeAlarms ? AcquisitionCaptureFactory.EvaluateAlarms(primary, primaryResult) : [],
            DeviceState = deviceState,
            Metadata = new Dictionary<string, string>
            {
                ["设备数量"] = devices.Count.ToString(),
                ["关联设备"] = string.Join("；", devices.Select(d => $"{d.StationCode}({d.Role})")),
                ["读取错误"] = errors.Count == 0 ? "无" : string.Join("；", errors)
            }
        };
        return (capture, errors.Count == 0, errors.Count == 0 ? null : string.Join("；", errors));
    }

    private async Task<AcquisitionCaptureRecord?> SaveCompletedEventsAsync(
        StationState state,
        Station station,
        AcquisitionStrategyConfig config,
        CancellationToken cancellationToken)
    {
        var buffer = state.EventBuffer;
        if (buffer is null)
        {
            return null;
        }

        var completed = buffer.DrainCompleted();
        if (completed.Count == 0)
        {
            return null;
        }

        AcquisitionCaptureRecord? latest = null;
        foreach (var record in completed)
        {
            StampCapture(record, station);
            record.Metadata["采样间隔(ms)"] = config.IntervalMs.ToString();
            if (config.IncludeProductInfo)
            {
                record.Metadata["产品信息"] = "已保存产品编号与型号";
            }

            await _store.SaveAsync(record, cancellationToken).ConfigureAwait(false);
            latest = record;
        }

        return latest;
    }

    private static AcquisitionCaptureRecord CreateSingleSampleCapture(
        Station station,
        AcquisitionStrategyConfig config,
        AcquisitionStrategyKind kind,
        string reason,
        AcquisitionSample sample,
        IReadOnlyList<AcquisitionAlarmSnapshot> alarms,
        Dictionary<string, string> deviceState,
        string? recipeModel,
        DateTime now)
    {
        var capture = new AcquisitionCaptureRecord
        {
            StationId = station.Id,
            StationCode = station.Code,
            StationName = station.Name,
            StrategyKind = kind,
            TriggerReason = reason,
            StartedAt = sample.At,
            TriggeredAt = now,
            CompletedAt = now,
            ProductCode = config.IncludeProductInfo ? sample.PalletCode : null,
            RecipeModel = config.IncludeProductInfo ? recipeModel : null,
            Samples = [sample],
            Curves = sample.Curves.Select(AcquisitionSample.CloneCurve).ToList(),
            Alarms = alarms.ToList(),
            DeviceState = deviceState,
            Metadata = new Dictionary<string, string>
            {
                ["采样时间"] = sample.At.ToString("yyyy-MM-dd HH:mm:ss.fff"),
                ["数据点数"] = sample.Tags.Count.ToString(),
                ["超限点数"] = sample.Tags.Count(t => t.OutOfLimit).ToString()
            }
        };
        if (config.Kind == AcquisitionStrategyKind.HighSpeedContinuous)
        {
            capture.AccuracyNote = AcquisitionStrategyCatalog.HighSpeedAccuracyNote;
        }

        return capture;
    }

    private static void StampCapture(AcquisitionCaptureRecord record, Station station)
    {
        record.StationId = station.Id;
        record.StationCode = station.Code;
        record.StationName = station.Name;
        record.DeviceState["工站"] = station.Code;
        record.DeviceState["工站名称"] = station.Name;
        if (record.DeviceState.TryGetValue("设备状态", out var existing) && string.IsNullOrEmpty(existing))
        {
            record.DeviceState["设备状态"] = "事件前后记录";
        }
    }

    private StationState GetState(Station station, AcquisitionStrategyConfig config)
    {
        var signature = BuildStateSignature(station, config);
        return _states.AddOrUpdate(
            station.Id,
            _ => CreateState(config, signature),
            (_, existing) => existing.Signature == signature ? existing : CreateState(config, signature));
    }

    private static string BuildStateSignature(Station station, AcquisitionStrategyConfig config)
    {
        var baseSignature = config.ToJson();
        if (config.Kind == AcquisitionStrategyKind.FileTriggered)
        {
            return $"{baseSignature}|{station.DataFilePath}|{station.DataFileStabilityWindowMs}|{station.DataFileMaxAgeMs}";
        }

        return baseSignature;
    }

    private static StationState CreateState(AcquisitionStrategyConfig config, string signature)
    {
        var clone = config.Clone();
        return new StationState
        {
            Config = clone,
            Signature = signature,
            EventBuffer = clone.Kind == AcquisitionStrategyKind.EventPrePost
                ? new EventPrePostBuffer(clone.PreSeconds, clone.PostSeconds, clone.IntervalMs)
                : null
        };
    }

    private static Dictionary<string, double?> BuildVariables(AcquisitionSample sample)
    {
        var variables = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);
        foreach (var tag in sample.Tags)
        {
            if (!string.IsNullOrWhiteSpace(tag.Name))
            {
                variables[tag.Name.Trim()] = tag.NumericValue;
            }
        }

        return variables;
    }

    private static Dictionary<string, ChangeValue> BuildChangeSnapshot(AcquisitionSample sample)
    {
        var result = new Dictionary<string, ChangeValue>(StringComparer.OrdinalIgnoreCase);
        foreach (var tag in sample.Tags)
        {
            if (!string.IsNullOrWhiteSpace(tag.Name))
            {
                result[tag.Name] = new ChangeValue(tag.NumericValue, tag.Display, tag.Quality, tag.ReadFailed, tag.OutOfLimit);
            }
        }

        return result;
    }

    private static List<string> DetectChanges(
        IReadOnlyDictionary<string, ChangeValue> baseline,
        IReadOnlyDictionary<string, ChangeValue> current,
        double deadband)
    {
        var changes = new List<string>();
        foreach (var pair in current)
        {
            if (!baseline.TryGetValue(pair.Key, out var old))
            {
                changes.Add($"{pair.Key} 新增");
                continue;
            }

            var now = pair.Value;
            if (old.Numeric is { } oldNumeric && now.Numeric is { } newNumeric)
            {
                if (Math.Abs(newNumeric - oldNumeric) > deadband)
                {
                    changes.Add($"{pair.Key} {old.Numeric:0.###}→{now.Numeric:0.###}");
                }
            }
            else if (old.Numeric != now.Numeric)
            {
                changes.Add($"{pair.Key} {old.Numeric?.ToString("0.###") ?? old.Text}→{now.Numeric?.ToString("0.###") ?? now.Text}");
            }
            else if (!string.Equals(old.Text, now.Text, StringComparison.Ordinal))
            {
                changes.Add($"{pair.Key} {old.Text}→{now.Text}");
            }
            else if (old.Quality != now.Quality || old.ReadFailed != now.ReadFailed || old.OutOfLimit != now.OutOfLimit)
            {
                changes.Add($"{pair.Key} 状态变化（{old.Quality}→{now.Quality}）");
            }
        }

        foreach (var key in baseline.Keys.Except(current.Keys, StringComparer.OrdinalIgnoreCase))
        {
            changes.Add($"{key} 消失");
        }

        return changes;
    }
}
