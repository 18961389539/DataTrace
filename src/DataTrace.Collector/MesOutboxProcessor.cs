using System.Net.Http.Json;
using System.Text;
using DataTrace.Application.Mes;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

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
    private readonly int _maxResponseBytes;
    private readonly TimeProvider _clock;
    private readonly IMesInterfaceMetricsTracker? _metrics;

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
        ILogger<MesOutboxProcessor> logger,
        MesOutboxProcessorOptions? options = null,
        TimeProvider? timeProvider = null,
        IMesInterfaceMetricsTracker? metrics = null)
    {
        _scopeFactory = scopeFactory;
        _httpFactory = httpFactory;
        _relay = relay;
        _logger = logger;
        _maxResponseBytes = (options ?? new MesOutboxProcessorOptions()).Normalize().MaxResponseBytes;
        _clock = timeProvider ?? TimeProvider.System;
        _metrics = metrics;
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
        var recoveredStartup = false;
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await using var scope = _scopeFactory.CreateAsyncScope();
                    if (!recoveredStartup)
                    {
                        var startupQueue = scope.ServiceProvider.GetRequiredService<IMesOutboxQueue>();
                        var recovered = await startupQueue.RecoverInFlightOnStartupAsync(token).ConfigureAwait(false);
                        recoveredStartup = true;
                        if (recovered > 0)
                        {
                            _logger.LogWarning("MES Outbox 启动恢复 {Count} 条滞留 Sending 消息为待重试", recovered);
                        }
                    }
                    var config = await scope.ServiceProvider.GetRequiredService<Application.Configuration.IConfigRepository>()
                        .GetSnapshotAsync(token).ConfigureAwait(false);
                    if (!config.Settings.MesEnabled || string.IsNullOrWhiteSpace(config.Settings.MesEndpoint))
                    {
                        await Task.Delay(TimeSpan.FromSeconds(10), _clock, token).ConfigureAwait(false);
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

                    // 每条消息的超时取自其入队快照：按超时秒数复用 HttpClient，避免用当前配置统一覆盖历史超时。
                    var clientsByTimeout = new Dictionary<int, HttpClient>();
                    HttpClient ClientFor(MesDeliveryProfile profile)
                    {
                        if (clientsByTimeout.TryGetValue(profile.TimeoutSeconds, out var existing))
                        {
                            return existing;
                        }

                        var created = _httpFactory.CreateClient("mes");
                        created.Timeout = TimeSpan.FromSeconds(profile.TimeoutSeconds);
                        clientsByTimeout[profile.TimeoutSeconds] = created;
                        return created;
                    }

                    var interpreter = new MesResponseInterpreter();

                    foreach (var item in pending)
                    {
                        using var mesScope = CollectionLogScope.Begin(
                            _logger,
                            correlationId: string.IsNullOrWhiteSpace(item.EventId) ? item.Id.ToString() : item.EventId,
                            serialNo: item.SerialNo,
                            palletCode: item.PalletCode,
                            configVersion: item.TargetConfigVersion,
                            mesMessageId: item.EventId);
                        // 兼容旧消息：没有完整快照的记录才回退到当前系统配置。
                        var profile = ResolveProfile(item, config.Settings);
                        var client = ClientFor(profile);
                        var attemptCount = item.AttemptCount + 1;
                        var attemptedAt = _clock.GetUtcNow().UtcDateTime;
                        var idempotencyKey = string.IsNullOrWhiteSpace(item.IdempotencyKey)
                            ? item.EventId
                            : item.IdempotencyKey;
                        try
                        {
                            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                            timeoutCts.CancelAfter(TimeSpan.FromSeconds(profile.TimeoutSeconds));
                            using var request = new HttpRequestMessage(HttpMethod.Post, profile.Endpoint)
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

                            if (!string.IsNullOrWhiteSpace(item.TargetConfigVersion?.ToString()))
                            {
                                request.Headers.TryAddWithoutValidation("X-Target-Config-Version", item.TargetConfigVersion!.Value.ToString());
                            }

                            if (!string.IsNullOrWhiteSpace(item.MessageSchemaVersion))
                            {
                                request.Headers.TryAddWithoutValidation("X-Message-Schema-Version", item.MessageSchemaVersion);
                            }

                            request.Headers.TryAddWithoutValidation(
                                MesRequestSigner.DefaultInterfaceVersionHeader,
                                profile.InterfaceVersion);
                            if (!string.IsNullOrWhiteSpace(profile.HmacSecret))
                            {
                                var (ts, sig) = MesRequestSigner.Sign(
                                    profile.HmacSecret,
                                    idempotencyKey ?? "",
                                    profile.InterfaceVersion,
                                    item.PayloadJson);
                                request.Headers.TryAddWithoutValidation(MesRequestSigner.DefaultTimestampHeader, ts);
                                request.Headers.TryAddWithoutValidation(profile.HmacHeaderName, sig);
                            }

                            var sw = System.Diagnostics.Stopwatch.StartNew();
                            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                                .ConfigureAwait(false);
                            sw.Stop();
                            var statusCode = (int)response.StatusCode;
                            var bodyRead = await ReadBodyLimitedAsync(response, _maxResponseBytes, timeoutCts.Token)
                                .ConfigureAwait(false);
                            var summary = BuildResponseSummary(bodyRead, response.ReasonPhrase, _maxResponseBytes);
                            if (!profile.Structured)
                            {
                                // 旧接口约定：HTTP 2xx 即完成；历史消息即使当前已切换结构化模式也仍按旧协议确认。
                                var succeeded = response.IsSuccessStatusCode;
                                _metrics?.Record(profile.Endpoint, profile.InterfaceVersion, sw.Elapsed.TotalMilliseconds, succeeded);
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
                                    NextAttemptAt = succeeded ? null : NextAttemptAt(attemptedAt, attemptCount, profile.BackoffCapSeconds, profile.BaseDelaySeconds),
                                    ShouldDeadLetter = !succeeded && ShouldDeadLetter(item, attemptCount, attemptedAt, profile)
                                });
                            }
                            else
                            {
                                var receipt = bodyRead.ExceededLimit
                                    ? CreateOversizeReceipt(statusCode, _maxResponseBytes)
                                    : interpreter.InterpretStructured(
                                        statusCode,
                                        bodyRead.Body,
                                        profile.Mapping,
                                        idempotencyKey: idempotencyKey,
                                        knownReceiptNo: item.CustomerReceiptNo,
                                        knownBusinessCode: item.BusinessCode);
                                var mappedAttempt = MapStructuredAttempt(
                                    item, receipt, attemptCount, attemptedAt, summary, profile);
                                _metrics?.Record(profile.Endpoint, profile.InterfaceVersion, sw.Elapsed.TotalMilliseconds, mappedAttempt.Succeeded);
                                RecordAttempt(mappedAttempt);
                            }
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                        catch (Exception ex)
                        {
                            var timedOut = ex is OperationCanceledException && !token.IsCancellationRequested;
                            var kind = timedOut ? MesOutboxFailureKind.Timeout : ClassifyException(ex);
                            var dead = ShouldDeadLetter(item, attemptCount, attemptedAt, profile);
                            var error = timedOut ? $"MES 请求超时（{profile.TimeoutSeconds}s）" : ex.Message;
                            _metrics?.Record(profile.Endpoint, profile.InterfaceVersion, profile.TimeoutSeconds * 1000.0, false);
                            RecordAttempt(new MesOutboxAttempt
                            {
                                Id = item.Id,
                                AttemptCount = attemptCount,
                                AttemptedAt = attemptedAt,
                                Succeeded = false,
                                Outcome = dead ? MesOutboxAttemptOutcome.DeadLetter : MesOutboxAttemptOutcome.Retryable,
                                Error = error,
                                ResponseSummary = Truncate(error),
                                FailureKind = kind,
                                NextAttemptAt = dead ? null : NextAttemptAt(attemptedAt, attemptCount, profile.BackoffCapSeconds, profile.BaseDelaySeconds),
                                ShouldDeadLetter = dead
                            });
                            _logger.LogWarning(ex, "MES 推送失败 {Serial}", item.SerialNo);
                        }
                    }

                    // 异步受理消息：逐条按各自快照的回执模式/映射/回查地址补齐最终业务状态；
                    // 即使当前配置已切到旧模式或新地址，历史已受理消息仍按原协议回查。
                    var accepted = await queue.TakeAcceptedAsync(200, token).ConfigureAwait(false);
                    foreach (var item in accepted)
                    {
                        var profile = ResolveProfile(item, config.Settings);
                        if (!profile.Structured || string.IsNullOrWhiteSpace(profile.QueryEndpoint))
                        {
                            continue;
                        }

                        await QueryAcceptedAsync(ClientFor(profile), queue, profile, interpreter, item, token)
                            .ConfigureAwait(false);
                    }

                    // 逾期口径同样逐条按快照的已受理超时判断；旧消息没有快照时回退当前配置 cutoff。
                    var cutoff = _clock.GetUtcNow().UtcDateTime.AddMinutes(-Math.Max(1, config.Settings.MesAcceptedTimeoutMinutes));
                    var overdue = await queue.EscalateOverdueAcceptedAsync(cutoff, token).ConfigureAwait(false);
                    if (overdue > 0)
                    {
                        _logger.LogWarning("MES 已受理逾期未回执/未回查 {Count} 条，已转人工核对", overdue);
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
                    await Task.Delay(TimeSpan.FromSeconds(5), _clock, token).ConfigureAwait(false);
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

    /// <summary>是否应进死信：超过该消息绑定策略的最大重试次数，或超过最大存活时间。</summary>
    private static bool ShouldDeadLetter(MesOutboxPending item, int attemptCount, DateTime attemptedAt, MesDeliveryProfile profile)
    {
        if (profile.MaxAttempts > 0 && attemptCount >= profile.MaxAttempts)
        {
            return true;
        }

        return attemptedAt - item.CreatedAt > TimeSpan.FromHours(Math.Max(1, profile.MaxAgeHours));
    }

    /// <summary>
    /// 解析单条消息的投递配置：优先使用入队时冻结的完整快照；只有升级前没有快照的旧消息才回退当前配置。
    /// 快照中的回查地址不做当前配置回退，避免旧消息被新系统的回查地址串线。
    /// </summary>
    private static MesDeliveryProfile ResolveProfile(MesOutboxPending item, SystemSettings current)
    {
        var snapshot = MesInterfaceConfigSnapshot.TryParse(item.InterfaceConfigSnapshotJson);
        if (snapshot is not null)
        {
            var mapping = snapshot.EffectiveMapping;
            return new MesDeliveryProfile(
                FirstNonEmpty(snapshot.Endpoint, item.TargetEndpoint, current.MesEndpoint) ?? "",
                mapping.Mode == MesReceiptMode.Structured,
                mapping,
                FirstNonEmpty(snapshot.QueryEndpoint),
                FloorTimeout(snapshot.TimeoutSeconds > 0 ? snapshot.TimeoutSeconds : current.MesTimeoutSeconds),
                snapshot.AcceptedTimeoutMinutes > 0
                    ? snapshot.AcceptedTimeoutMinutes
                    : Math.Max(1, current.MesAcceptedTimeoutMinutes),
                snapshot.MaxAttempts > 0 ? snapshot.MaxAttempts : SystemDefaults.MesOutboxMaxAttempts,
                snapshot.MaxMessageAgeHours > 0 ? snapshot.MaxMessageAgeHours : SystemDefaults.MesOutboxMaxAgeHours,
                snapshot.BackoffCapSeconds > 0 ? snapshot.BackoffCapSeconds : SystemDefaults.MesOutboxBackoffCapSeconds,
                snapshot.BaseDelaySeconds > 0 ? snapshot.BaseDelaySeconds : 2,
                FirstNonEmpty(snapshot.InterfaceVersion, item.InterfaceVersion, MesContractVersions.InterfaceVersion) ?? MesContractVersions.InterfaceVersion,
                snapshot.HmacSecret,
                FirstNonEmpty(snapshot.HmacHeaderName, MesRequestSigner.DefaultSignatureHeader) ?? MesRequestSigner.DefaultSignatureHeader);
        }

        return new MesDeliveryProfile(
            FirstNonEmpty(item.TargetEndpoint, current.MesEndpoint) ?? "",
            current.MesReceiptMode == MesReceiptMode.Structured,
            MesReceiptMapping.From(current),
            FirstNonEmpty(current.MesQueryEndpoint),
            FloorTimeout(current.MesTimeoutSeconds),
            Math.Max(1, current.MesAcceptedTimeoutMinutes),
            SystemDefaults.MesOutboxMaxAttempts,
            SystemDefaults.MesOutboxMaxAgeHours,
            SystemDefaults.MesOutboxBackoffCapSeconds,
            2,
            FirstNonEmpty(item.InterfaceVersion, MesContractVersions.InterfaceVersion) ?? MesContractVersions.InterfaceVersion,
            null,
            MesRequestSigner.DefaultSignatureHeader);
    }

    private static string? FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();

    private static int FloorTimeout(int seconds) => Math.Max(3, seconds);

    private sealed record MesDeliveryProfile(
        string Endpoint,
        bool Structured,
        MesReceiptMapping Mapping,
        string? QueryEndpoint,
        int TimeoutSeconds,
        int AcceptedTimeoutMinutes,
        int MaxAttempts,
        int MaxAgeHours,
        int BackoffCapSeconds,
        int BaseDelaySeconds,
        string InterfaceVersion,
        string? HmacSecret,
        string HmacHeaderName);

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

    internal readonly record struct LimitedResponseBody(string? Body, bool ExceededLimit, int BytesRead);

    internal static async Task<LimitedResponseBody> ReadBodyLimitedAsync(
        HttpResponseMessage response,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        if (response.Content is null)
        {
            return new LimitedResponseBody("", ExceededLimit: false, BytesRead: 0);
        }

        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var buffer = new MemoryStream(Math.Min(maxBytes, 8192));
            var chunk = new byte[Math.Min(8192, maxBytes + 1)];
            var totalRead = 0;
            while (totalRead <= maxBytes)
            {
                // 每次读取上限不超过剩余预算 (maxBytes + 1 - totalRead)，确保应用层最多读取 maxBytes + 1 字节。
                var remainingBudget = (maxBytes + 1) - totalRead;
                var toRead = Math.Min(chunk.Length, remainingBudget);
                var read = await stream.ReadAsync(chunk.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                var keep = Math.Min(read, maxBytes - totalRead);
                if (keep > 0)
                {
                    buffer.Write(chunk, 0, keep);
                }

                totalRead += read;
                if (totalRead > maxBytes)
                {
                    var previewLen = (int)Math.Min(buffer.Length, SystemDefaults.MesOutboxResponseSummaryLimit * 4);
                    var preview = previewLen > 0
                        ? ResolveEncoding(response).GetString(buffer.GetBuffer(), 0, previewLen)
                        : "";
                    return new LimitedResponseBody(preview, ExceededLimit: true, BytesRead: totalRead);
                }
            }

            var body = ResolveEncoding(response).GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            return new LimitedResponseBody(body, ExceededLimit: false, BytesRead: totalRead);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return new LimitedResponseBody(null, ExceededLimit: false, BytesRead: 0);
        }
    }

    private static Encoding ResolveEncoding(HttpResponseMessage response)
    {
        var charset = response.Content?.Headers.ContentType?.CharSet?.Trim().Trim('"');
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try
            {
                return Encoding.GetEncoding(charset);
            }
            catch (ArgumentException)
            {
            }
        }

        return Encoding.UTF8;
    }

    private static string? BuildResponseSummary(LimitedResponseBody bodyRead, string? reasonPhrase, int maxBytes)
    {
        if (bodyRead.ExceededLimit)
        {
            var raw = string.IsNullOrWhiteSpace(bodyRead.Body) ? reasonPhrase : bodyRead.Body;
            return Truncate(string.IsNullOrWhiteSpace(raw) ? $"回执超过 {maxBytes} 字节上限" : raw);
        }

        return Truncate(string.IsNullOrWhiteSpace(bodyRead.Body) ? reasonPhrase : bodyRead.Body);
    }

    private static MesReceipt CreateOversizeReceipt(int statusCode, int maxBytes)
        => new(
            MesAckCategory.ManualReview,
            statusCode,
            $"MES 回执过大（超过 {maxBytes} 字节上限），需核对",
            Retryable: false,
            Terminal: false,
            IsBusinessSuccess: false,
            StructureRecognized: false);

    private static MesOutboxAttempt MapStructuredAttempt(
        MesOutboxPending item,
        MesReceipt receipt,
        int attemptCount,
        DateTime attemptedAt,
        string? summary,
        MesDeliveryProfile profile)
    {
        var dead = ShouldDeadLetter(item, attemptCount, attemptedAt, profile);
        var outcome = receipt.Category switch
        {
            MesAckCategory.BusinessSuccess or MesAckCategory.DuplicateRequest => MesOutboxAttemptOutcome.Booked,
            MesAckCategory.Accepted => MesOutboxAttemptOutcome.Accepted,
            MesAckCategory.BusinessFailure or MesAckCategory.ParameterError or MesAckCategory.PermanentFailure
                => MesOutboxAttemptOutcome.BusinessRejected,
            MesAckCategory.TemporarilyUnavailable => dead ? MesOutboxAttemptOutcome.DeadLetter : MesOutboxAttemptOutcome.Retryable,
            _ => MesOutboxAttemptOutcome.ManualReview
        };
        var retryable = outcome is MesOutboxAttemptOutcome.Retryable or MesOutboxAttemptOutcome.DeadLetter;
        var failureKind = outcome switch
        {
            MesOutboxAttemptOutcome.Booked or MesOutboxAttemptOutcome.Accepted => MesOutboxFailureKind.None,
            MesOutboxAttemptOutcome.BusinessRejected => receipt.StatusCode is >= 400 and < 500
                ? MesOutboxFailureKind.HttpClient
                : MesOutboxFailureKind.Rejected,
            MesOutboxAttemptOutcome.Retryable or MesOutboxAttemptOutcome.DeadLetter => receipt.StatusCode is { } code
                ? ClassifyHttp(code)
                : MesOutboxFailureKind.Unknown,
            _ => MesOutboxFailureKind.Unknown
        };
        return new MesOutboxAttempt
        {
            Id = item.Id,
            AttemptCount = attemptCount,
            AttemptedAt = attemptedAt,
            Succeeded = outcome is MesOutboxAttemptOutcome.Booked,
            Outcome = outcome,
            CustomerReceiptNo = receipt.ReceiptNo,
            BusinessCode = receipt.BusinessCode,
            Error = outcome is MesOutboxAttemptOutcome.Booked or MesOutboxAttemptOutcome.Accepted
                ? null
                : receipt.Message,
            ResponseStatusCode = receipt.StatusCode,
            ResponseSummary = summary,
            FailureKind = failureKind,
            NextAttemptAt = retryable ? NextAttemptAt(attemptedAt, attemptCount, profile.BackoffCapSeconds) : null,
            ShouldDeadLetter = dead && retryable
        };
    }

    private async Task QueryAcceptedAsync(
        HttpClient client,
        IMesOutboxQueue queue,
        MesDeliveryProfile profile,
        MesResponseInterpreter interpreter,
        MesOutboxPending item,
        CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(profile.QueryEndpoint))
        {
            return;
        }

        var idempotencyKey = string.IsNullOrWhiteSpace(item.IdempotencyKey)
            ? item.EventId ?? ""
            : item.IdempotencyKey;
        var queryUrl = BuildQueryUrl(profile.QueryEndpoint, idempotencyKey, item.CustomerReceiptNo);
        if (queryUrl is null)
        {
            return;
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(profile.TimeoutSeconds));
            using var request = new HttpRequestMessage(HttpMethod.Get, queryUrl);
            if (!string.IsNullOrWhiteSpace(idempotencyKey))
            {
                request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
            }

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);
            var statusCode = (int)response.StatusCode;
            var bodyRead = await ReadBodyLimitedAsync(response, _maxResponseBytes, timeoutCts.Token)
                .ConfigureAwait(false);
            var summary = BuildResponseSummary(bodyRead, response.ReasonPhrase, _maxResponseBytes);
            var receipt = bodyRead.ExceededLimit
                ? CreateOversizeReceipt(statusCode, _maxResponseBytes)
                : interpreter.InterpretStructured(
                    statusCode,
                    bodyRead.Body,
                    profile.Mapping,
                    idempotencyKey: idempotencyKey,
                    knownReceiptNo: item.CustomerReceiptNo,
                    knownBusinessCode: item.BusinessCode);
            if (receipt.Category == MesAckCategory.Accepted)
            {
                return;
            }

            var attemptedAt = _clock.GetUtcNow().UtcDateTime;
            var mapped = MapStructuredAttempt(item, receipt, item.AttemptCount, attemptedAt, summary, profile);
            var attempt = new MesOutboxAttempt
            {
                Id = mapped.Id,
                AttemptCount = mapped.AttemptCount,
                AttemptedAt = mapped.AttemptedAt,
                Succeeded = mapped.Succeeded,
                Outcome = mapped.Outcome,
                CustomerReceiptNo = mapped.CustomerReceiptNo,
                BusinessCode = mapped.BusinessCode,
                Error = mapped.Error,
                ResponseStatusCode = mapped.ResponseStatusCode,
                ResponseSummary = mapped.ResponseSummary,
                FailureKind = mapped.FailureKind,
                ShouldDeadLetter = mapped.ShouldDeadLetter,
                IsStatusCheck = true,
                NextAttemptAt = mapped.Outcome == MesOutboxAttemptOutcome.Retryable
                    ? attemptedAt.AddSeconds(2)
                    : null
            };
            await queue.SaveAttemptsAsync([attempt], token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "MES 已受理回查失败 {Serial}", item.SerialNo);
        }
    }

    private static string? BuildQueryUrl(string endpoint, string idempotencyKey, string? receiptNo)
    {
        if (endpoint.Contains("{idempotencyKey}", StringComparison.OrdinalIgnoreCase)
            || endpoint.Contains("{receiptNo}", StringComparison.OrdinalIgnoreCase))
        {
            return endpoint
                .Replace("{idempotencyKey}", Uri.EscapeDataString(idempotencyKey), StringComparison.OrdinalIgnoreCase)
                .Replace("{receiptNo}", Uri.EscapeDataString(receiptNo ?? ""), StringComparison.OrdinalIgnoreCase);
        }

        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var separator = string.IsNullOrEmpty(uri.Query) ? "?" : "&";
        var url = endpoint + separator + "idempotencyKey=" + Uri.EscapeDataString(idempotencyKey);
        if (!string.IsNullOrWhiteSpace(receiptNo))
        {
            url += "&receiptNo=" + Uri.EscapeDataString(receiptNo);
        }

        return url;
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

    private static DateTime NextAttemptAt(DateTime attemptedAt, int attemptCount, int backoffCapSeconds, int baseDelaySeconds = 2)
    {
        var baseDelay = Math.Max(1, baseDelaySeconds);
        var delay = Math.Min(Math.Max(1, backoffCapSeconds), baseDelay * Math.Pow(2, Math.Max(0, attemptCount - 1)));
        return attemptedAt.AddSeconds(delay);
    }
}
