using DataTrace.Application.Mes;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Net.Http.Json;

namespace DataTrace.Collector;

/// <summary>
/// MES 出站投递循环。传输语义是<b>至少一次</b>：
/// 每条消息带 Idempotency-Key，MES 侧必须按它去重；网络超时可能导致服务端已处理而客户端未收到响应，
/// 此时本地会按退避再次发送。超过最大重试次数或最大存活时间进入死信，由人工重发或作废。
/// </summary>
public sealed class MesOutboxProcessor : BackgroundService, IShutdownParticipant
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IHttpClientFactory _httpFactory;
    private readonly IMesOutboxRelay _relay;
    private readonly ILogger<MesOutboxProcessor> _logger;

    // 停机流程（改进项 3）：出站循环的停止闸门与退出信号，供停机流水线按阶段驱动。
    private readonly CancellationTokenSource _stopDelivery = new();
    private readonly TaskCompletionSource _loopExited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _deliveryStopped;

    // 尚未写入记账的批次尝试（保存中间状态）：循环攒、批次末提交；停机兜底再补一刀。
    private readonly object _attemptGate = new();
    private List<MesOutboxAttempt> _uncommitted = new();

    public MesOutboxProcessor(
        IServiceScopeFactory scopeFactory,
        IHttpClientFactory httpFactory,
        IMesOutboxRelay relay,
        ILogger<MesOutboxProcessor> logger)
    {
        _scopeFactory = scopeFactory;
        _httpFactory = httpFactory;
        _relay = relay;
        _logger = logger;
    }

    private static readonly IReadOnlySet<ShutdownPhase> OwnedShutdownPhases = new HashSet<ShutdownPhase>
    {
        ShutdownPhase.SaveIntermediateState,
        ShutdownPhase.StopMesDelivery
    };

    string IShutdownParticipant.Name => "MES 出站";

    IReadOnlySet<ShutdownPhase> IShutdownParticipant.Phases => OwnedShutdownPhases;

    /// <summary>停机流水线入口：阶段 4 保存批次记账，阶段 6 停止投递并限时汇合循环。</summary>
    async Task IShutdownParticipant.RunAsync(ShutdownPhase phase, CancellationToken budgetToken)
    {
        switch (phase)
        {
            case ShutdownPhase.SaveIntermediateState:
                await SaveIntermediateStateStepAsync(budgetToken).ConfigureAwait(false);
                break;
            case ShutdownPhase.StopMesDelivery:
                await StopMesDeliveryStepAsync(budgetToken).ConfigureAwait(false);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(phase), phase, "MES 出站不承接该停机阶段");
        }
    }

    /// <summary>阶段 4：把仍在内存的批次重试记账写完（保存中间状态）。</summary>
    private Task SaveIntermediateStateStepAsync(CancellationToken budgetToken) => FlushUncommittedAsync(budgetToken);

    /// <summary>阶段 6：停止MES投递 —— 关闭出站循环并限时汇合；未发出的意图留在库中待下次启动重放。</summary>
    private async Task StopMesDeliveryStepAsync(CancellationToken budgetToken)
    {
        StopDelivery();
        try
        {
            await _loopExited.Task.WaitAsync(budgetToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("MES 出站循环收尾达到停机预算，未发出的意图留在出站队列待重放");
        }
    }

    private void StopDelivery()
    {
        if (Interlocked.Exchange(ref _deliveryStopped, 1) == 0)
        {
            _stopDelivery.Cancel();
        }
    }

    /// <summary>框架停机路径：与停机流水线共用同一收尾，可重复调用（幂等）。</summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        StopDelivery();
        try
        {
            await _loopExited.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("MES 出站循环收尾达到宿主停机期限");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _stopDelivery.Token);
        var token = linked.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await using var scope = _scopeFactory.CreateAsyncScope();
                    var config = await scope.ServiceProvider.GetRequiredService<Application.Configuration.IConfigRepository>()
                        .GetSnapshotAsync(token).ConfigureAwait(false);
                    if (!config.Settings.MesEnabled || string.IsNullOrWhiteSpace(config.Settings.MesEndpoint))
                    {
                        await Task.Delay(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
                        continue;
                    }

                    await _relay.RelayPendingAsync(200, token).ConfigureAwait(false);
                    var queue = scope.ServiceProvider.GetRequiredService<IMesOutboxQueue>();
                    // 单轮多取一些：MES 停一段时间再恢复时积压是按托盘数累积的，
                    // 一轮 20 条、5 秒一轮只能排 4 条/秒，积压几万条要几小时才追平。
                    var pending = await queue.TakePendingAsync(200, token).ConfigureAwait(false);
                    if (pending.Count > 0)
                    {
                        await queue.MarkSendingAsync(pending.Select(x => x.Id).ToList(), token).ConfigureAwait(false);
                    }

                    var client = _httpFactory.CreateClient("mes");
                    client.Timeout = TimeSpan.FromSeconds(Math.Max(3, config.Settings.MesTimeoutSeconds));

                    foreach (var item in pending)
                    {
                        var attemptCount = item.AttemptCount + 1;
                        var attemptedAt = DateTime.Now;
                        var idempotencyKey = string.IsNullOrWhiteSpace(item.IdempotencyKey)
                            ? item.EventId
                            : item.IdempotencyKey;
                        try
                        {
                            using var request = new HttpRequestMessage(HttpMethod.Post, config.Settings.MesEndpoint)
                            {
                                Content = JsonContent.Create(new
                                {
                                    item.SerialNo,
                                    item.PalletCode,
                                    item.PalletSessionId,
                                    idempotencyKey,
                                    payload = item.PayloadJson
                                })
                            };
                            if (!string.IsNullOrWhiteSpace(idempotencyKey))
                            {
                                request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
                            }

                            using var response = await client.SendAsync(request, token)
                                .ConfigureAwait(false);
                            var statusCode = (int)response.StatusCode;
                            var summary = await ReadSummaryAsync(response, token).ConfigureAwait(false);
                            var succeeded = response.IsSuccessStatusCode;
                            RecordAttempt(new MesOutboxAttempt
                            {
                                Id = item.Id,
                                AttemptCount = attemptCount,
                                AttemptedAt = attemptedAt,
                                Succeeded = succeeded,
                                Error = succeeded ? null : $"HTTP {statusCode}",
                                ResponseStatusCode = statusCode,
                                ResponseSummary = summary,
                                FailureKind = succeeded ? MesOutboxFailureKind.None : ClassifyHttp(statusCode),
                                NextAttemptAt = succeeded ? null : NextAttemptAt(attemptedAt, attemptCount),
                                ShouldDeadLetter = !succeeded && ShouldDeadLetter(item, attemptCount, attemptedAt)
                            });
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                        catch (Exception ex)
                        {
                            var kind = ClassifyException(ex);
                            RecordAttempt(new MesOutboxAttempt
                            {
                                Id = item.Id,
                                AttemptCount = attemptCount,
                                AttemptedAt = attemptedAt,
                                Succeeded = false,
                                Error = ex.Message,
                                ResponseSummary = Truncate(ex.Message),
                                FailureKind = kind,
                                NextAttemptAt = NextAttemptAt(attemptedAt, attemptCount),
                                ShouldDeadLetter = ShouldDeadLetter(item, attemptCount, attemptedAt)
                            });
                            _logger.LogWarning(ex, "MES 推送失败 {Serial}", item.SerialNo);
                        }
                    }

                    await CommitAttemptsAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "MES Outbox 循环异常");
                }

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            }
        }
        finally
        {
            // 停机兜底：把批次记账写完（保存中间状态），此后循环彻底退出。
            try
            {
                await FlushUncommittedAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "MES 出站批次记账兜底落盘失败");
            }

            _loopExited.TrySetResult();
        }
    }

    /// <summary>是否应进死信：超过最大重试次数，或消息已超过最大存活时间。</summary>
    private static bool ShouldDeadLetter(MesOutboxPending item, int attemptCount, DateTime attemptedAt)
    {
        if (attemptCount >= SystemDefaults.MesOutboxMaxAttempts)
        {
            return true;
        }

        return attemptedAt - item.CreatedAt > TimeSpan.FromHours(SystemDefaults.MesOutboxMaxAgeHours);
    }

    private static MesOutboxFailureKind ClassifyHttp(int statusCode) => statusCode switch
    {
        >= 500 => MesOutboxFailureKind.HttpServer,
        >= 400 => MesOutboxFailureKind.HttpClient,
        _ => MesOutboxFailureKind.Unknown
    };

    private static MesOutboxFailureKind ClassifyException(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is TimeoutException or TaskCanceledException)
            {
                return MesOutboxFailureKind.Timeout;
            }

            if (current is HttpRequestException or System.Net.Sockets.SocketException or System.Net.NetworkInformation.NetworkInformationException)
            {
                return MesOutboxFailureKind.Network;
            }
        }

        return MesOutboxFailureKind.Unknown;
    }

    private static async Task<string?> ReadSummaryAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return Truncate(string.IsNullOrWhiteSpace(body) ? response.ReasonPhrase : body);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return response.ReasonPhrase;
        }
    }

    private static string? Truncate(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        return value.Length <= SystemDefaults.MesOutboxResponseSummaryLimit
            ? value
            : value[..SystemDefaults.MesOutboxResponseSummaryLimit];
    }

    private void RecordAttempt(MesOutboxAttempt attempt)
    {
        lock (_attemptGate)
        {
            _uncommitted.Add(attempt);
        }
    }

    /// <summary>提交当前攒下的批次记账（换出即视为已交账，保存失败与旧版一致只记日志）。</summary>
    private async Task CommitAttemptsAsync(CancellationToken cancellationToken)
    {
        List<MesOutboxAttempt> batch;
        lock (_attemptGate)
        {
            if (_uncommitted.Count == 0)
            {
                return;
            }

            batch = _uncommitted;
            _uncommitted = [];
        }

        await using var scope = _scopeFactory.CreateAsyncScope();
        var queue = scope.ServiceProvider.GetRequiredService<IMesOutboxQueue>();
        await queue.SaveAttemptsAsync(batch, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>保存中间状态原语：把尚未记账的尝试写入出站队列（带自身小上限，不悬挂停机）。</summary>
    private async Task FlushUncommittedAsync(CancellationToken cancellationToken)
    {
        using var cap = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cap.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await CommitAttemptsAsync(cap.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("MES 出站批次记账落盘达到时限");
        }
    }

    private static DateTime NextAttemptAt(DateTime attemptedAt, int attemptCount)
        => attemptedAt.AddSeconds(Math.Min(SystemDefaults.MesOutboxBackoffCapSeconds, Math.Pow(2, attemptCount)));
}
