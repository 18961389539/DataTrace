using DataTrace.Contracts;

namespace DataTrace.Web.Services;

public sealed record PageQueryOptions(
    int TimeoutMilliseconds = 15000,
    bool PreventDuplicate = true);

public sealed record PageQueryResult<T>(
    bool Success,
    bool TimedOut,
    bool Busy,
    bool Cancelled,
    T? Value,
    string? UserMessage,
    string? TraceId)
{
    public string? ErrorCode { get; init; }
}

/// <summary>
/// 大数据页面查询保护：防重复点击、查询超时提示与取消；结果只暴露可理解消息，完整异常由调用方记录日志。
/// </summary>
public sealed class PageQueryGuard
{
    private readonly object _gate = new();
    private readonly HashSet<string> _running = new(StringComparer.Ordinal);

    public bool IsRunning(string key)
    {
        lock (_gate)
        {
            return _running.Contains(key);
        }
    }

    public async Task<PageQueryResult<T>> RunAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> action,
        PageQueryOptions? options = null,
        CancellationToken pageCancellation = default,
        Action<Exception, string>? onError = null)
    {
        options ??= new PageQueryOptions();
        if (options.PreventDuplicate && !TryEnter(key))
        {
            return new PageQueryResult<T>(false, false, true, false, default, "查询正在进行中，请稍候", null);
        }

        var timeoutMs = Math.Clamp(options.TimeoutMilliseconds, 100, 10 * 60 * 1000);
        using var timeoutCts = new CancellationTokenSource(timeoutMs);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(pageCancellation, timeoutCts.Token);
        var traceId = ErrorTrace.NewCode();
        try
        {
            var value = await action(linked.Token).ConfigureAwait(false);
            return new PageQueryResult<T>(true, false, false, false, value, null, traceId);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !pageCancellation.IsCancellationRequested)
        {
            return new PageQueryResult<T>(false, true, false, false, default,
                $"查询超时（超过 {timeoutMs / 1000.0:0.#} 秒），请缩小时间范围或增加过滤条件", traceId)
            {
                ErrorCode = ApiErrorCodes.Timeout
            };
        }
        catch (OperationCanceledException)
        {
            return new PageQueryResult<T>(false, false, false, true, default, "查询已取消", traceId);
        }
        catch (Exception ex)
        {
            onError?.Invoke(ex, traceId);
            var descriptor = ApiErrorEnvelopeFactory.Classify(ex);
            return new PageQueryResult<T>(false, false, false, false, default, descriptor.Message, traceId)
            {
                ErrorCode = descriptor.Code
            };
        }
        finally
        {
            if (options.PreventDuplicate)
            {
                Exit(key);
            }
        }
    }

    private bool TryEnter(string key)
    {
        lock (_gate)
        {
            return _running.Add(key);
        }
    }

    private void Exit(string key)
    {
        lock (_gate)
        {
            _running.Remove(key);
        }
    }
}

/// <summary>虚拟滚动/服务端分页请求：由查询页构造并传给服务端查询。</summary>
public sealed record ServerPageRequest(
    int Page = 1,
    int PageSize = 50,
    string? SortBy = null,
    bool SortDescending = false,
    IReadOnlyDictionary<string, string>? Filters = null)
{
    public int SafePage => Page < 1 ? 1 : Page;
    public int SafePageSize => Math.Clamp(PageSize, 1, 500);
    public int Skip => (SafePage - 1) * SafePageSize;

    public T? GetFilter<T>(string key)
    {
        if (Filters is null || !Filters.TryGetValue(key, out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return default;
        }

        try
        {
            var target = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
            return (T?)Convert.ChangeType(raw, target);
        }
        catch
        {
            return default;
        }
    }
}

public sealed record ServerPageResult<T>(
    IReadOnlyList<T> Items,
    int Page,
    int PageSize,
    long TotalCount)
{
    public int TotalPages => PageSize <= 0 ? 0 : (int)Math.Ceiling(TotalCount / (double)PageSize);
    public bool HasPrevious => Page > 1;
    public bool HasNext => (long)Page * PageSize < TotalCount;
}
