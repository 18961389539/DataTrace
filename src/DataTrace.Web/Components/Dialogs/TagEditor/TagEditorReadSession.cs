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
    /// <summary>读取周期变化时即时生效：连续读取途中改档位会从下一轮延时开始使用新周期。</summary>
    internal void OnPeriodChanged()
    {
        if (!_continuous || PeriodError is not null)
        {
            return;
        }

        if (SelectedPeriodMs is int ms)
        {
            _continuousPeriodMs = ms;
        }
    }

    internal void ClearSample()
    {
        _readVersion++;
        _lastSample = null;
        _reading = false;
        _stats = null;
        _trend.Clear();
        _sampleStale = false;
        _staleReason = null;
    }

    internal void ResetPreview()
    {
        StopContinuousCore();
        ClearSample();
    }

    internal async Task ReadOnceAsync()
    {
        if (_continuous || _reading || PreviewBlockedReason is not null)
        {
            return;
        }

        // 单点读取不混入上一次连续读取的统计与趋势，避免拿旧会话的数字对照新读数。
        _stats = null;
        _trend.Clear();
        var target = TrialTargetSummary();
        var sample = await ReadOnceCoreAsync(CancellationToken.None);
        if (sample is not null)
        {
            var summary = sample.Ok
                ? $"单点试读 {target}：成功，耗时 {FormatMs(sample.ElapsedMs)}，判定 {QualityText}"
                : $"单点试读 {target}：失败，{sample.Error}";
            await AuditTrialAsync(summary, sample.Ok);
        }
    }

    internal async Task StartContinuous()
    {
        if (_continuous || _reading || PreviewBlockedReason is not null || PeriodError is not null)
        {
            return;
        }

        if (SelectedPeriodMs is not int periodMs)
        {
            return;
        }

        _continuousPeriodMs = periodMs;
        _stats = new ReadingStatistics();
        _trend.Clear();
        var cts = new CancellationTokenSource();
        _continuousCts = cts;
        _continuous = true;
        _ = RunContinuousAsync(cts.Token);
        await AuditTrialAsync($"开始连续试读 {TrialTargetSummary()}：周期 {periodMs} ms", true);
    }

    internal async Task StopContinuous()
    {
        if (!_continuous && _continuousCts is null && !_reading)
        {
            return;
        }

        var stoppedContinuous = _continuous;
        var summary = ContinuousStopSummary();
        StopContinuousCore();
        if (!_disposed)
        {
            StateHasChanged();
        }

        if (stoppedContinuous)
        {
            await AuditTrialAsync(summary, true);
        }
    }

    /// <summary>连续读取会话的停止摘要：只记次数、周期与目标，不记任何读数。</summary>
    internal string ContinuousStopSummary()
        => $"停止连续试读 {TrialTargetSummary()}：周期 {_continuousPeriodMs} ms，" +
           $"共读取 {_stats?.Total ?? 0} 次，失败 {_stats?.Failures ?? 0} 次";

    internal void StopContinuousCore()
    {
        _continuous = false;
        _reading = false;
        _readVersion++;
        var cts = _continuousCts;
        _continuousCts = null;
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (AggregateException)
        {
            // 取消回调由各服务注册；个别回调抛错不应阻断停止读取/关闭弹窗。
        }
        catch (ObjectDisposedException)
        {
        }

        cts.Dispose();
    }

    internal async Task RunContinuousAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await InvokeAsync(async () =>
                {
                    if (cancellationToken.IsCancellationRequested || _disposed)
                    {
                        return;
                    }

                    await ReadOnceCoreAsync(cancellationToken);
                    if (!_disposed)
                    {
                        StateHasChanged();
                    }
                });
                await Task.Delay(_continuousPeriodMs, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            // 用户点了停止读取或关闭了弹窗。
        }
        catch (ObjectDisposedException)
        {
            // 弹窗已销毁，轮询自然结束。
        }
    }

    internal async Task<ReadSample?> ReadOnceCoreAsync(CancellationToken cancellationToken)
    {
        if (_reading || PreviewBlockedReason is not null)
        {
            return null;
        }

        var version = ++_readVersion;
        _reading = true;
        if (!_disposed)
        {
            StateHasChanged();
        }

        try
        {
            var sample = await ReadSampleAsync(cancellationToken);
            if (_disposed || version != _readVersion)
            {
                return null;
            }

            _lastSample = sample;
            _sampleStale = false;
            _staleReason = null;
            RecordSample(sample);
            return sample;
        }
        catch (OperationCanceledException)
        {
            // 连续读取被停止：保留上一次结果，不把取消当成读取失败。
            return null;
        }
        catch (Exception ex)
        {
            if (!_disposed && version == _readVersion)
            {
                var failed = ReadSample.Fail(ErrorMessages.ToUserMessage(ex), 0, DateTime.Now);
                _lastSample = failed;
                _sampleStale = false;
                _staleReason = null;
                RecordSample(failed);
                return failed;
            }

            return null;
        }
        finally
        {
            if (!_disposed && version == _readVersion)
            {
                _reading = false;
            }
        }
    }

    /// <summary>
    /// 把一次读取结果计入连续读取会话：失败也计数并累计耗时，数值统计只取成功的工程值；
    /// 成功数值同时进入最近 60 秒趋势窗口（按样本时间裁剪过期点）。
    /// </summary>
    internal void RecordSample(ReadSample sample)
    {
        if (!_continuous || _stats is null)
        {
            return;
        }

        var value = ConvertedValueOf(sample);
        _stats.Record(sample, value);
        if (!sample.Ok || value is not double numeric || !double.IsFinite(numeric))
        {
            return;
        }

        _trend.Add(new TrendPoint(sample.At, numeric));
        var cutoff = sample.At.AddSeconds(-TrendWindowSeconds);
        _trend.RemoveAll(point => point.At < cutoff);
    }

    /// <summary>
    /// 单点只读试读：统一走 <see cref="ITagTrialReader"/>（PLC 走现成只读探针，文件源只读解析），
    /// 解码与限值判定和工站试读、正式采集同口径；本方法只负责把结果转换成界面样本。
    /// </summary>
    internal async Task<ReadSample> ReadSampleAsync(CancellationToken cancellationToken)
    {
        var request = new TagTrialRequest(
            _tag,
            Station,
            Connection,
            Recipe: null,
            EffectiveDataFilePath,
            EffectiveFileFormat);
        var result = await Trial.ReadAsync(request, cancellationToken);
        if (!result.Ok)
        {
            return ReadSample.Fail(result.Error ?? "读取失败", result.ElapsedMs, result.At);
        }

        // PLC 数值点位：RawNumeric 是解码后的原始值，显示时按当前编辑中的倍率/偏移换算；
        // 文件源原值与字符串不做换算（与 TrialTagDecoder、正式采集同口径）。
        var applyScale = result.Source == TagDataSource.Plc && result.DataType != PlcDataType.String;
        return new ReadSample(
            true,
            null,
            result.RawNumeric,
            result.Text,
            applyScale,
            result.ElapsedMs,
            result.RawText,
            result.ByteOrder,
            result.BlockBoundary,
            result.UsedCollectorQueue,
            result.At);
    }

    /// <summary>当前试读目标的审计摘要：工站 + 地址/字段 + 数据类型（不含读数）。</summary>
    internal string TrialTargetSummary()
        => $"{StationLabel} · {(IsFileSource ? "字段" : "地址")} {AddressDisplay}（{DataTypeDisplay}）";

    /// <summary>
    /// 试读留痕：试读不改配置，但"谁在什么时候试读了哪个点位、成败如何"需要可查。
    /// </summary>
    internal async Task AuditTrialAsync(string summary, bool success)
    {
        try
        {
            var user = (await Auth.GetAuthenticationStateAsync()).User.Identity?.Name ?? "";
            var key = string.IsNullOrWhiteSpace(_tag.Name)
                ? _tag.Address?.Trim() ?? ""
                : _tag.Name.Trim();
            await Audit.WriteAsync(
                user,
                "Trial",
                "TagDefinition",
                key,
                null,
                summary,
                outcome: success ? "Success" : "Failure");
        }
        catch (Exception ex)
        {
            // 与工站试读同口径：审计写失败不阻断读取，但必须提示，否则"谁试读过"永久缺一条。
            if (!_disposed)
            {
                Toast.Add(ErrorMessages.AuditRecordFailed(ErrorMessages.ToUserMessage(ex)), Severity.Warning);
            }
        }
    }
}
