using System.Collections.Concurrent;
using DataTrace.Application.AiAssistant;
using DataTrace.Application.Alarms;
using DataTrace.Domain.Enums;

namespace DataTrace.Web.Services;

/// <summary>
/// 高危（Critical）未接手报警后台 AI 预诊断服务：
/// 报警持续超过 1 分钟无人接手时，自动用 low 深度生成只读排查第一步提示并缓存，供报警中心直接展示。
/// </summary>
public sealed class AiAlarmPreDiagnosisHostedService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<AiAlarmPreDiagnosisHostedService> _logger;
    private readonly ConcurrentDictionary<long, string> _cache = new();
    private readonly TimeProvider _clock;

    public AiAlarmPreDiagnosisHostedService(
        IServiceScopeFactory scopeFactory,
        ILogger<AiAlarmPreDiagnosisHostedService> logger,
        TimeProvider? timeProvider = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _clock = timeProvider ?? TimeProvider.System;
    }

    public string? TryGetPreDiagnosis(long alarmId)
        => _cache.TryGetValue(alarmId, out var text) ? text : null;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(35), _clock, stoppingToken).ConfigureAwait(false);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "高危报警后台预诊断轮询异常");
            }

            await Task.Delay(TimeSpan.FromMinutes(2), _clock, stoppingToken).ConfigureAwait(false);
        }
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var incidents = scope.ServiceProvider.GetService<IAlarmIncidents>();
        var assistant = scope.ServiceProvider.GetService<IAiAssistantService>();
        if (incidents is null || assistant is null || !assistant.ModelAvailable)
        {
            return;
        }

        var attention = await incidents.ListAttentionAsync(ct).ConfigureAwait(false);
        var now = _clock.GetUtcNow().UtcDateTime;
        var candidates = attention
            .Where(a => a.AcknowledgedAt is null
                        && a.Severity == AlarmSeverity.Critical
                        && (now - a.RaisedAt) >= TimeSpan.FromMinutes(1)
                        && !_cache.ContainsKey(a.Id))
            .Take(2)
            .ToList();

        foreach (var alarm in candidates)
        {
            var answer = await assistant.AskAsync(new AiChatRequest(
                Question: $"高危报警 #{alarm.Id}（{alarm.Message}，发生于 {alarm.RaisedAt:HH:mm:ss}）持续未接手，请用不超过 80 字给出最可能原因和现场第一步检查项。",
                Page: AiPageContextResolver.Resolve("/alarms"),
                History: [],
                ReasoningEffort: "low"), ct).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(answer.Text))
            {
                _cache[alarm.Id] = answer.Text.Trim();
            }
        }
    }
}
