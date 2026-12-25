using DataTrace.Application.AiAssistant;

namespace DataTrace.Web.Services;

/// <summary>
/// 定时生成当班 AI 巡检简报（供工作台 / AI 助手工作台展示），不自动执行任何写操作。
/// </summary>
public sealed class AiShiftBriefingHostedService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<AiShiftBriefingHostedService> _logger;

    public string? LatestBriefing { get; private set; }
    public DateTime? GeneratedAt { get; private set; }

    public AiShiftBriefingHostedService(
        IServiceScopeFactory scopeFactory,
        ILogger<AiShiftBriefingHostedService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public async Task RefreshNowAsync(CancellationToken ct = default)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var assistant = scope.ServiceProvider.GetRequiredService<IAiAssistantService>();
            var answer = await assistant.AskAsync(
                new AiChatRequest(
                    Question: "请生成一份简明扼要的当前班次巡检简报：包含产量、直通率、主要报警与需要优先处理的事项。",
                    Page: AiPageContextResolver.Resolve("/workbench"),
                    History: []),
                ct).ConfigureAwait(false);

            LatestBriefing = answer.Text;
            GeneratedAt = DateTime.Now;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "生成定时巡检简报失败");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(25), stoppingToken).ConfigureAwait(false);
        while (!stoppingToken.IsCancellationRequested)
        {
            await RefreshNowAsync(stoppingToken).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromHours(4), stoppingToken).ConfigureAwait(false);
        }
    }
}
