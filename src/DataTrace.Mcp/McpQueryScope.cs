using System.Diagnostics;
using ModelContextProtocol;

namespace DataTrace.Mcp;

/// <summary>
/// 单次 MCP 查询的超时与耗时统计：把调用方取消令牌和查询超时合并到同一个令牌，
/// 调用方取消与超时分开处理，超时转成明确的工具错误。
/// </summary>
public sealed class McpQueryScope : IDisposable
{
    private readonly CancellationTokenSource _timeout;
    private readonly CancellationToken _callerToken;
    private readonly Stopwatch _watch = Stopwatch.StartNew();

    public McpQueryScope(CancellationToken callerToken, TimeSpan timeout)
    {
        _callerToken = callerToken;
        Timeout = timeout;
        _timeout = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        _timeout.CancelAfter(timeout);
        Token = _timeout.Token;
    }

    public CancellationToken Token { get; }

    public TimeSpan Timeout { get; }

    public long ElapsedMs => _watch.ElapsedMilliseconds;

    public bool TimedOut => _timeout.IsCancellationRequested && !_callerToken.IsCancellationRequested;

    /// <summary>执行查询并把超时/底层查询超时统一转换成 MCP 工具错误；调用方取消原样抛出。</summary>
    public async Task<T> GuardAsync<T>(Func<CancellationToken, Task<T>> action)
    {
        try
        {
            return await action(Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (TimedOut)
        {
            throw new McpException(
                $"查询超时（超过 {Timeout.TotalSeconds:0.###} 秒），请缩小时间范围或减少返回条数。");
        }
        catch (TimeoutException ex)
        {
            throw new McpException(ex.Message);
        }
    }

    public void Dispose() => _timeout.Dispose();
}
