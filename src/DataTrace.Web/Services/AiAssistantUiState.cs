using DataTrace.Application.AiAssistant;

namespace DataTrace.Web.Services;

/// <summary>
/// 浏览器会话级 AI 助手 UI 状态：在顶栏抽屉与 /assistant 独立工作台之间共享对话历史与来源页面上下文。
/// </summary>
public sealed class AiAssistantUiState
{
    public AiAssistantUiState(AiAssistantOptions options)
    {
        IsOpen = options.DefaultExpanded;
        ReasoningEffort = options.ReasoningEffort?.Trim() ?? "";
    }

    public bool IsOpen { get; private set; }

    public string ReasoningEffort { get; private set; }

    public AiPageContext ContextPage { get; private set; } = AiPageContext.Unknown("/");

    public List<AiChatMessage> Messages { get; } = [];

    public List<AiChartSpec> LatestCharts { get; } = [];

    public List<AiActionProposal> LatestProposals { get; } = [];

    public string? PendingQuestion { get; private set; }

    public bool HistoryLoaded { get; private set; }

    public event Action? Changed;

    public void Toggle()
    {
        IsOpen = !IsOpen;
        Notify();
    }

    public void Open()
    {
        if (IsOpen)
        {
            return;
        }

        IsOpen = true;
        Notify();
    }

    public void Close()
    {
        if (!IsOpen)
        {
            return;
        }

        IsOpen = false;
        Notify();
    }

    public void UpdatePageContext(string uri)
    {
        var resolved = AiPageContextResolver.Refine(AiPageContextResolver.Resolve(uri));
        // 进入独立工作台 /assistant 时保留来源业务页面的上下文，方便继续追问。
        if (!string.Equals(resolved.Route, "/assistant", StringComparison.OrdinalIgnoreCase))
        {
            ContextPage = resolved;
        }
    }

    public void AskQuestion(string question, string? overrideUri = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideUri))
        {
            UpdatePageContext(overrideUri);
        }

        PendingQuestion = question.Trim();
        IsOpen = true;
        Notify();
    }

    public string? ConsumePendingQuestion()
    {
        var q = PendingQuestion;
        PendingQuestion = null;
        return q;
    }

    public void SetLoadedHistory(IReadOnlyList<AiChatMessage> messages)
    {
        if (HistoryLoaded)
        {
            return;
        }

        HistoryLoaded = true;
        if (Messages.Count == 0 && messages.Count > 0)
        {
            Messages.AddRange(messages);
            Notify();
        }
    }

    public void ClearMessages()
    {
        Messages.Clear();
        LatestCharts.Clear();
        LatestProposals.Clear();
        PendingQuestion = null;
        Notify();
    }

    public void SetExtras(IReadOnlyList<AiChartSpec>? charts, IReadOnlyList<AiActionProposal>? proposals)
    {
        LatestCharts.Clear();
        if (charts is { Count: > 0 })
        {
            LatestCharts.AddRange(charts);
        }

        LatestProposals.Clear();
        if (proposals is { Count: > 0 })
        {
            LatestProposals.AddRange(proposals);
        }

        Notify();
    }

    public void SetReasoningEffort(string? effort)
    {
        var next = effort?.Trim() ?? "";
        if (string.Equals(ReasoningEffort, next, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        ReasoningEffort = next;
        Notify();
    }

    public void Notify() => Changed?.Invoke();
}
