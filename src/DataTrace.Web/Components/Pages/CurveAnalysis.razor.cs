using DataTrace.Application.Configuration;
using DataTrace.Application.Evaluation;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Globalization;
using DataTrace.Web.Components.Shared;
using Microsoft.AspNetCore.Components;
using MudBlazor;

namespace DataTrace.Web.Components.Pages;

public partial class CurveAnalysis
{
    private const string PrimarySeries = "@primary";

    [Inject] private IConfigRepository Config { get; set; } = null!;
    [Inject] private ICurveAnalysisService AnalysisService { get; set; } = null!;

    private IReadOnlyList<Station> _stations = [];
    private IReadOnlyList<CurveDefinition> _curves = [];
    private IReadOnlyList<string> _seriesNames = [];
    private int? _stationId;
    private int _curveId;
    private string _seriesName = PrimarySeries;

    private DateTime? _from = DateTime.Today.AddDays(-6);
    private DateTime? _to = DateTime.Today;

    private int _okSampleCount = 20;
    private int _ngSampleCount = 10;
    private double _tolerancePercent = 15;
    private double _absoluteTolerance;
    private int _slidingWindowSize = 9;
    private double _slidingWindowSigma = 3;
    private int _envelopeWindow = 5;
    private int _clusterCount = 3;
    private bool _autoAlign = true;

    private double _decisionStartRatio;
    private double _decisionEndRatio = 1;
    private double _zoomStartRatio;
    private double _zoomEndRatio = 1;

    private CurveAnalysisReport? _report;
    private CurveBatchRejudgeResult? _rejudge;
    private CurveBatchRejudgeResult CurrentRejudge => _rejudge ?? _report?.BatchRejudge ?? new CurveBatchRejudgeResult();
    private long? _activeRecordId;
    private readonly HashSet<long> _visibleIds = [];
    private bool _showAnomalies = true;
    private bool _loading;
    private bool _loadPending;
    private string? _error;

    private double? _measureX;
    private string? _measureLabel;
    private string? _measureError;
    private string _measureIndexText = "";

    private int WindowStartPercent => (int)Math.Round(Math.Clamp(_decisionStartRatio, 0, 1) * 100);
    private int WindowEndPercent => (int)Math.Round(Math.Clamp(_decisionEndRatio, 0, 1) * 100);

    private CurveAnalysisSample? ActiveSample
    {
        get
        {
            if (_report is null || _report.Samples.Count == 0)
            {
                return null;
            }

            return _report.Samples.FirstOrDefault(s => s.CurveRecordId == _activeRecordId)
                   ?? _report.Samples[0];
        }
    }

    private IReadOnlyList<CurveAnalysisSample> VisibleSamples
        => _report?.Samples.Where(s => _visibleIds.Contains(s.CurveRecordId)).ToList() ?? [];

    protected override async Task OnInitializedAsync()
    {
        var snapshot = await Config.GetSnapshotAsync();
        _stations = snapshot.Stations;
        _stationId = _stations.FirstOrDefault(station => AnalyzableCurves(station).Count > 0)?.Id
                     ?? _stations.FirstOrDefault()?.Id;
        RefreshCurves();
        if (_curveId > 0)
        {
            await LoadAsync();
        }
    }

    private static List<CurveDefinition> AnalyzableCurves(Station station)
        => station.Curves
            .Where(curve => curve.Enabled && curve.Series.Any(series => !string.IsNullOrWhiteSpace(series.Name)))
            .OrderBy(curve => curve.PositionIndex)
            .ThenBy(curve => curve.Code, StringComparer.Ordinal)
            .ToList();

    private void RefreshCurves()
    {
        var station = _stations.FirstOrDefault(s => s.Id == _stationId);
        _curves = station is null ? [] : AnalyzableCurves(station);
        if (_curves.All(c => c.Id != _curveId))
        {
            _curveId = _curves.Count > 0 ? _curves[0].Id : 0;
        }

        RefreshSeries();
    }

    private void RefreshSeries()
    {
        _seriesNames = _curves.FirstOrDefault(c => c.Id == _curveId)?.Series
            .Select(s => s.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .ToList() ?? [];
        if (_seriesName != PrimarySeries && !_seriesNames.Contains(_seriesName))
        {
            _seriesName = PrimarySeries;
        }
    }

    private async Task OnStationChanged(int? stationId)
    {
        _stationId = stationId;
        RefreshCurves();
        await LoadAsync();
    }

    private async Task OnCurveChanged(int curveId)
    {
        _curveId = curveId;
        RefreshSeries();
        await LoadAsync();
    }

    private async Task OnSeriesChanged(string seriesName)
    {
        _seriesName = string.IsNullOrWhiteSpace(seriesName) ? PrimarySeries : seriesName;
        await LoadAsync();
    }

    private CurveAnalysisQuery BuildQuery()
    {
        var from = (_from ?? DateTime.Today.AddDays(-6)).Date;
        var to = (_to ?? DateTime.Today).Date;
        if (to < from)
        {
            (from, to) = (to, from);
        }

        return new CurveAnalysisQuery
        {
            CurveDefinitionId = _curveId,
            SeriesName = _seriesName == PrimarySeries ? null : _seriesName,
            From = from,
            To = to.AddDays(1).AddSeconds(-1),
            OkSampleCount = Math.Clamp(_okSampleCount, 0, 200),
            NgSampleCount = Math.Clamp(_ngSampleCount, 0, 200),
            Options = new CurveAnalysisOptions
            {
                DecisionStartRatio = _decisionStartRatio,
                DecisionEndRatio = _decisionEndRatio,
                TolerancePercent = _tolerancePercent,
                AbsoluteTolerance = _absoluteTolerance,
                SlidingWindowSize = _slidingWindowSize,
                SlidingWindowSigma = _slidingWindowSigma,
                EnvelopeWindow = _envelopeWindow,
                ClusterCount = _clusterCount,
                AutoAlign = _autoAlign
            }
        };
    }

    private async Task LoadAsync()
    {
        if (_loading)
        {
            _loadPending = true;
            return;
        }

        if (_curveId == 0)
        {
            _report = null;
            _rejudge = null;
            return;
        }

        _loading = true;
        _error = null;
        try
        {
            do
            {
                _loadPending = false;
                var report = await AnalysisService.AnalyzeAsync(BuildQuery());
                _report = report;
                _rejudge = null;
                ResetReportState(report);
            }
            while (_loadPending);
        }
        catch (Exception ex)
        {
            _error = ErrorMessages.ActionFailed("曲线分析", ErrorMessages.ToUserMessage(ex));
        }
        finally
        {
            _loading = false;
        }
    }

    private void ResetReportState(CurveAnalysisReport report)
    {
        _activeRecordId = report.Samples.FirstOrDefault()?.CurveRecordId;
        _visibleIds.Clear();
        foreach (var sample in report.Samples.Take(6))
        {
            _visibleIds.Add(sample.CurveRecordId);
        }

        _zoomStartRatio = 0;
        _zoomEndRatio = 1;
        _measureX = null;
        _measureLabel = null;
        _measureError = null;
        _measureIndexText = "";
    }

    private async Task RejudgeAsync()
    {
        if (_loading || _curveId == 0)
        {
            return;
        }

        _loading = true;
        _error = null;
        try
        {
            _rejudge = await AnalysisService.RejudgeAsync(BuildQuery());
        }
        catch (Exception ex)
        {
            _error = ErrorMessages.ActionFailed("曲线批量重新判定", ErrorMessages.ToUserMessage(ex));
        }
        finally
        {
            _loading = false;
        }
    }

    private async Task RegenerateStandardAsync() => await LoadAsync();

    private async Task OnWindowStartChanged(ChangeEventArgs args)
    {
        if (!double.TryParse(args.Value?.ToString(), out var percent))
        {
            return;
        }

        var value = Math.Clamp(percent / 100d, 0, Math.Max(0, _decisionEndRatio - 0.01));
        if (Math.Abs(value - _decisionStartRatio) < 1e-6)
        {
            return;
        }

        _decisionStartRatio = value;
        await LoadAsync();
    }

    private async Task OnWindowEndChanged(ChangeEventArgs args)
    {
        if (!double.TryParse(args.Value?.ToString(), out var percent))
        {
            return;
        }

        var value = Math.Clamp(percent / 100d, Math.Min(1, _decisionStartRatio + 0.01), 1);
        if (Math.Abs(value - _decisionEndRatio) < 1e-6)
        {
            return;
        }

        _decisionEndRatio = value;
        await LoadAsync();
    }

    private async Task OnDecisionChangedAsync(CurveDecisionWindowChange change)
    {
        var start = Math.Clamp(Math.Min(change.StartRatio, change.EndRatio), 0, 0.99);
        var end = Math.Clamp(Math.Max(change.StartRatio, change.EndRatio), start + 0.01, 1);
        _decisionStartRatio = start;
        _decisionEndRatio = end;
        _zoomStartRatio = 0;
        _zoomEndRatio = 1;
        await LoadAsync();
    }

    private void OnZoomChanged(CurveZoomChange change)
    {
        _zoomStartRatio = Math.Clamp(change.StartRatio, 0, 1);
        _zoomEndRatio = Math.Clamp(change.EndRatio, 0, 1);
        if (_zoomEndRatio <= _zoomStartRatio)
        {
            _zoomStartRatio = 0;
            _zoomEndRatio = 1;
        }
    }

    private void ZoomIn()
    {
        var span = Math.Max(0.02, _zoomEndRatio - _zoomStartRatio);
        var center = (_zoomStartRatio + _zoomEndRatio) / 2;
        var newSpan = Math.Clamp(span * 0.65, 0.02, 1);
        _zoomStartRatio = Math.Clamp(center - newSpan / 2, 0, 1 - newSpan);
        _zoomEndRatio = _zoomStartRatio + newSpan;
    }

    private void ZoomOut()
    {
        var span = Math.Max(0.02, _zoomEndRatio - _zoomStartRatio);
        var center = (_zoomStartRatio + _zoomEndRatio) / 2;
        var newSpan = Math.Clamp(span * 1.5, 0.02, 1);
        _zoomStartRatio = Math.Clamp(center - newSpan / 2, 0, 1 - newSpan);
        _zoomEndRatio = _zoomStartRatio + newSpan;
    }

    private void ResetZoom()
    {
        _zoomStartRatio = 0;
        _zoomEndRatio = 1;
    }

    private void FocusAnomaly()
    {
        var sample = ActiveSample;
        var anomaly = sample?.Anomalies.FirstOrDefault();
        if (sample is null || anomaly is null || sample.ChartX.Length == 0)
        {
            return;
        }

        var (globalMin, globalMax) = GlobalChartXRange();
        var span = globalMax - globalMin;
        if (span <= 1e-9)
        {
            return;
        }

        var start = (Math.Min(anomaly.StartX, anomaly.EndX) - globalMin) / span;
        var end = (Math.Max(anomaly.StartX, anomaly.EndX) - globalMin) / span;
        if (end - start < 0.05)
        {
            var center = (start + end) / 2;
            start = center - 0.025;
            end = center + 0.025;
        }
        else
        {
            var padding = Math.Max(0.02, (end - start) * 0.25);
            start -= padding;
            end += padding;
        }

        _zoomStartRatio = Math.Clamp(start, 0, 0.99);
        _zoomEndRatio = Math.Clamp(Math.Max(end, _zoomStartRatio + 0.02), 0.01, 1);
    }

    private (double Min, double Max) GlobalChartXRange()
    {
        var min = double.MaxValue;
        var max = double.MinValue;
        foreach (var sample in VisibleSamples)
        {
            if (sample.ChartX.Length == 0) continue;
            min = Math.Min(min, sample.ChartX.Min());
            max = Math.Max(max, sample.ChartX.Max());
        }

        if (_report?.Standard is { X.Length: > 0 } standard)
        {
            min = Math.Min(min, standard.X.Min());
            max = Math.Max(max, standard.X.Max());
        }

        if (min > max)
        {
            return (0, 1);
        }

        return Math.Abs(max - min) < 1e-9 ? (min - 1, max + 1) : (min, max);
    }

    private void ToggleVisibility(long recordId, ChangeEventArgs args)
    {
        var visible = args.Value is bool value
            ? value
            : bool.TryParse(args.Value?.ToString(), out var parsed) && parsed;
        if (visible)
        {
            _visibleIds.Add(recordId);
        }
        else
        {
            _visibleIds.Remove(recordId);
        }
    }

    private void SetVisibility(string mode)
    {
        if (_report is null)
        {
            return;
        }

        _visibleIds.Clear();
        foreach (var sample in _report.Samples)
        {
            var include = mode switch
            {
                "all" => true,
                "ok" => sample.ActualJudgement == Judgement.Ok,
                "ng" => sample.ActualJudgement == Judgement.Ng,
                _ => false
            };
            if (include)
            {
                _visibleIds.Add(sample.CurveRecordId);
            }
        }
    }

    private void SetActive(long recordId)
    {
        _activeRecordId = recordId;
        _measureX = null;
        _measureLabel = null;
        _measureError = null;
    }

    private void OnMeasureRatio(double ratio)
    {
        var sample = ActiveSample;
        if (sample is null || sample.ChartX.Length == 0)
        {
            return;
        }

        var (globalMin, globalMax) = GlobalChartXRange();
        var visibleMin = globalMin + (_zoomStartRatio) * (globalMax - globalMin);
        var visibleMax = globalMin + (_zoomEndRatio) * (globalMax - globalMin);
        var targetX = visibleMin + Math.Clamp(ratio, 0, 1) * (visibleMax - visibleMin);
        var index = 0;
        var bestDistance = double.MaxValue;
        for (var i = 0; i < sample.ChartX.Length; i++)
        {
            var distance = Math.Abs(sample.ChartX[i] - targetX);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                index = i;
            }
        }

        SetMeasure(sample, index);
    }

    private void MeasureByIndex()
    {
        var sample = ActiveSample;
        if (sample is null || sample.ChartX.Length == 0)
        {
            return;
        }

        if (!int.TryParse(_measureIndexText?.Trim(), out var inputIndex))
        {
            _measureError = "请输入有效的采样索引（整数）。";
            return;
        }

        var ratio = sample.PointCount <= 1 ? 0 : (double)Math.Clamp(inputIndex, 0, sample.PointCount - 1) / (sample.PointCount - 1);
        var chartIndex = Math.Clamp((int)Math.Round(ratio * (sample.ChartX.Length - 1)), 0, sample.ChartX.Length - 1);
        SetMeasure(sample, chartIndex, inputIndex);
    }

    private void SetMeasure(CurveAnalysisSample sample, int chartIndex, int? originalIndex = null)
    {
        var x = sample.ChartX[chartIndex];
        var y = sample.ChartY[chartIndex];
        _measureX = x;
        var label = string.IsNullOrWhiteSpace(sample.PalletCode) ? $"#{sample.CurveRecordId}" : sample.PalletCode;
        _measureLabel = $"{label} · 索引 {(originalIndex ?? chartIndex)} · X={x:0.###} · Y={y:0.###}";
        _measureError = null;
    }

    private void ClearMeasure()
    {
        _measureX = null;
        _measureLabel = null;
        _measureError = null;
        _measureIndexText = "";
    }

    private IReadOnlyList<CurveAnalysisChartSeries> BuildChartSeries()
    {
        if (_report is null)
        {
            return [];
        }

        var series = new List<CurveAnalysisChartSeries>();
        foreach (var sample in VisibleSamples)
        {
            var color = sample.ActualJudgement switch
            {
                Judgement.Ng => "#c62828",
                Judgement.Ok => "#2e7d32",
                _ => "#6d4c41"
            };
            var label = string.IsNullOrWhiteSpace(sample.PalletCode) ? $"#{sample.CurveRecordId}" : sample.PalletCode;
            series.Add(new CurveAnalysisChartSeries
            {
                Name = $"{label} · {JudgementLabel(sample.ActualJudgement)} · 重新判定 {VerdictLabel(sample.RejudgeVerdict)}",
                X = sample.ChartX,
                Y = sample.ChartY,
                Color = color,
                StrokeWidth = sample.CurveRecordId == ActiveSample?.CurveRecordId ? 2.7 : 1.4
            });
        }

        if (_report.Standard is { Values.Length: > 1 } standard)
        {
            series.Add(new CurveAnalysisChartSeries
            {
                Name = $"标准曲线（{standard.SampleCount} 条 OK 自动生成）",
                X = standard.X,
                Y = standard.Values,
                Color = "#1565c0",
                StrokeWidth = 3,
                IsDashed = false
            });
        }

        return series;
    }

    private CurveAnalysisChartBand? BuildBand()
    {
        var standard = _report?.Standard;
        if (standard is null || standard.X.Length < 2 || standard.Lower.Length != standard.X.Length || standard.Upper.Length != standard.X.Length)
        {
            return null;
        }

        return new CurveAnalysisChartBand
        {
            Name = "标准曲线包络带",
            X = standard.X,
            Lower = standard.Lower,
            Upper = standard.Upper,
            Color = "#1565c0"
        };
    }

    private IReadOnlyList<CurveAnalysisChartRegion> BuildRegions()
    {
        if (!_showAnomalies || ActiveSample is not { } sample)
        {
            return [];
        }

        return sample.Anomalies
            .Select(anomaly => new CurveAnalysisChartRegion
            {
                XStart = anomaly.StartX,
                XEnd = anomaly.EndX,
                Label = $"索引 {anomaly.StartIndex}-{anomaly.EndIndex}",
                Severity = anomaly.Severity,
                Kind = anomaly.Kind
            })
            .ToList();
    }

    private static string JudgementLabel(Judgement judgement) => judgement switch
    {
        Judgement.Ok => "OK",
        Judgement.Ng => "NG",
        _ => "未判定"
    };

    private static string VerdictLabel(CurveAnalysisVerdict verdict) => verdict switch
    {
        CurveAnalysisVerdict.Pass => "通过",
        CurveAnalysisVerdict.Warning => "关注",
        CurveAnalysisVerdict.Fail => "异常",
        _ => "数据不足"
    };

    private static Color VerdictColor(CurveAnalysisVerdict verdict) => verdict switch
    {
        CurveAnalysisVerdict.Pass => Color.Success,
        CurveAnalysisVerdict.Warning => Color.Warning,
        CurveAnalysisVerdict.Fail => Color.Error,
        _ => Color.Default
    };

    private static string FormatNumber(double value)
        => double.IsFinite(value) ? value.ToString("0.###") : "—";

    private static string FormatNullable(double? value)
        => value is { } v && double.IsFinite(v) ? v.ToString("0.####") : "—";

    private static string SeverityLabel(string severity) => severity switch
    {
        "High" => "高",
        "Medium" => "中",
        _ => severity
    };

    private static string AuditTime(DateTime time) => time.ToString("yyyy-MM-dd HH:mm:ss");
}
