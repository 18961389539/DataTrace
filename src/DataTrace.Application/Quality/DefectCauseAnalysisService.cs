namespace DataTrace.Application.Quality;

/// <summary>
/// 智能不良原因分析编排：读取数据 → 生成逐条样本 → 统计比较。
/// 任何一步都只读，不修改历史记录、配置或质量异常单。
/// </summary>
public sealed class DefectCauseAnalysisService : IDefectCauseAnalysisService
{
    private readonly IDefectAnalysisDataSource _dataSource;
    private readonly DefectCauseAnalysisOptions _options;

    public DefectCauseAnalysisService(
        IDefectAnalysisDataSource dataSource,
        DefectCauseAnalysisOptions? options = null)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        _options = DefectCauseAnalyzer.Normalize(options ?? new DefectCauseAnalysisOptions());
    }

    public async Task<DefectCauseAnalysisReport> AnalyzeAsync(
        DefectCauseAnalysisRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.To <= request.From)
        {
            throw new ArgumentException("分析结束时间必须晚于开始时间", nameof(request));
        }

        var window = request.To - request.From;
        if (window.TotalDays > _options.MaxWindowDays)
        {
            throw new ArgumentException($"分析窗口不能超过 {_options.MaxWindowDays} 天", nameof(request));
        }

        var raw = await _dataSource.LoadAsync(request, _options, cancellationToken).ConfigureAwait(false);
        var dataset = DefectSampleBuilder.Build(request, _options, raw);
        return DefectCauseAnalyzer.Analyze(dataset, _options);
    }
}
