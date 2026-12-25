using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace DataTrace.Collector;

public enum MesSimulationMode
{
    Success = 0,
    ServerError500 = 1,
    Rejected422 = 2,
    Timeout = 3,
    Intermittent = 4
}

public sealed record MesSimulatedRecord(
    DateTime Timestamp,
    string Endpoint,
    string IdempotencyKey,
    int StatusCode,
    bool Duplicate,
    string Outcome);

public interface IMesSimulationController
{
    bool Enabled { get; set; }
    MesSimulationMode Mode { get; set; }
    int IntermittentFailPercent { get; set; }
    IReadOnlyList<MesSimulatedRecord> RecentDeliveries { get; }
    void ClearHistory();
}

/// <summary>
/// 本地 MES 仿真控制器：可全局开启，或当 MES 端点使用 sim:// 或 sim.local 时自动接管 HTTP 出站请求，
/// 支持幂等去重、500 退避重试、422 拒收与超时断网演练。
/// </summary>
public sealed class MesSimulationController : IMesSimulationController
{
    private readonly ConcurrentDictionary<string, bool> _seenKeys = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<MesSimulatedRecord> _history = new();
    private int _callCounter;

    public bool Enabled { get; set; }
    public MesSimulationMode Mode { get; set; } = MesSimulationMode.Success;
    public int IntermittentFailPercent { get; set; } = 50;

    public IReadOnlyList<MesSimulatedRecord> RecentDeliveries => _history.Reverse().ToList();

    public void ClearHistory()
    {
        _seenKeys.Clear();
        while (_history.TryDequeue(out _)) { }
    }

    internal static bool IsSimUri(Uri? uri)
        => uri is not null
           && (string.Equals(uri.Scheme, "sim", StringComparison.OrdinalIgnoreCase)
               || string.Equals(uri.Host, "sim.local", StringComparison.OrdinalIgnoreCase));

    internal async Task<HttpResponseMessage> HandleAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var idempotencyKey = request.Headers.TryGetValues("Idempotency-Key", out var vals)
            ? vals.FirstOrDefault() ?? ""
            : "";

        var mode = Mode;
        if (mode == MesSimulationMode.Intermittent)
        {
            var seq = Interlocked.Increment(ref _callCounter);
            var hit = (seq * 37) % 100 < Math.Clamp(IntermittentFailPercent, 0, 100);
            mode = hit ? MesSimulationMode.ServerError500 : MesSimulationMode.Success;
        }

        switch (mode)
        {
            case MesSimulationMode.Timeout:
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                throw new OperationCanceledException(cancellationToken);

            case MesSimulationMode.ServerError500:
                Record(request.RequestUri?.ToString() ?? "", idempotencyKey, 500, false, "模拟 MES 服务端异常 (500)");
                return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = JsonContent.Create(new { accepted = false, error = "Simulated MES 500 error" })
                };

            case MesSimulationMode.Rejected422:
                Record(request.RequestUri?.ToString() ?? "", idempotencyKey, 422, false, "模拟 MES 业务拒收 (422)");
                return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
                {
                    Content = JsonContent.Create(new { accepted = false, rejected = true, error = "Simulated MES business rejection" })
                };

            default:
                var isDuplicate = !string.IsNullOrWhiteSpace(idempotencyKey) && !_seenKeys.TryAdd(idempotencyKey, true);
                Record(request.RequestUri?.ToString() ?? "", idempotencyKey, 200, isDuplicate,
                    isDuplicate ? "模拟 MES 幂等重复确认 (200)" : "模拟 MES 接收成功 (200)");
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new
                    {
                        accepted = true,
                        duplicate = isDuplicate,
                        messageId = string.IsNullOrWhiteSpace(idempotencyKey) ? Guid.NewGuid().ToString("N") : idempotencyKey
                    })
                };
        }
    }

    private void Record(string endpoint, string key, int statusCode, bool duplicate, string outcome)
    {
        _history.Enqueue(new MesSimulatedRecord(DateTime.Now, endpoint, key, statusCode, duplicate, outcome));
        while (_history.Count > 50)
        {
            _history.TryDequeue(out _);
        }
    }
}

public sealed class SimulatedMesHttpMessageHandler(MesSimulationController controller) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (controller.Enabled || MesSimulationController.IsSimUri(request.RequestUri))
        {
            return controller.HandleAsync(request, cancellationToken);
        }

        return base.SendAsync(request, cancellationToken);
    }
}
