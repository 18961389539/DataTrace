using System.Text;
using DataTrace.Application.AiAssistant;

namespace DataTrace.Web.Services;

/// <summary>
/// 浏览器会话级 AI 助手 UI 状态：支持多会话切换、图表/确认提案同步与来源页面上下文共享。
/// </summary>
public sealed class AiAssistantUiState
{
    public string ModeDisplay { get; private set; }
    public string ModelLabel { get; private set; }
    public string PromptVersion { get; private set; }

    public AiAssistantUiState(AiAssistantOptions options)
    {
        IsOpen = options.DefaultExpanded;
        ReasoningEffort = options.ReasoningEffort?.Trim() ?? "";
        ModeDisplay = options.ModeDisplay;
        ModelLabel = options.Mode == AiAssistantMode.RulesOnly
            ? "rules-engine"
            : (string.IsNullOrWhiteSpace(options.Model) ? options.ModeDisplay : $"{options.Model} ({options.ModelVersion ?? "default"})");
        PromptVersion = options.PromptVersion;
        var initial = new AiSessionRecord();
        Sessions.Add(initial);
        ActiveSessionId = initial.Id;
    }

    public bool IsOpen { get; private set; }

    public string ReasoningEffort { get; private set; }

    public AiPageContext ContextPage { get; private set; } = AiPageContext.Unknown("/");

    public List<AiSessionRecord> Sessions { get; } = [];

    public string ActiveSessionId { get; private set; }

    public AiSessionRecord ActiveSession
        => Sessions.FirstOrDefault(s => s.Id == ActiveSessionId) ?? Sessions[0];

    public List<AiChatMessage> Messages => ActiveSession.Messages;

    public List<AiChartSpec> LatestCharts { get; } = [];

    public List<AiActionProposal> LatestProposals { get; } = [];

    public string? PendingQuestion { get; private set; }

    public bool HistoryLoaded { get; private set; }

    public int SessionRevision { get; private set; }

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

    public void SetLoadedSessions(IReadOnlyList<AiSessionRecord> loaded)
    {
        if (HistoryLoaded) return;
        HistoryLoaded = true;

        if (loaded.Count > 0 && Messages.Count == 0)
        {
            Sessions.Clear();
            Sessions.AddRange(loaded);
            ActiveSessionId = Sessions[0].Id;
            SessionRevision++;
            Notify();
        }
    }

    public void NewSession()
    {
        if (ActiveSession.Messages.Count == 0)
        {
            return;
        }

        var fresh = new AiSessionRecord();
        Sessions.Insert(0, fresh);
        ActiveSessionId = fresh.Id;
        LatestCharts.Clear();
        LatestProposals.Clear();
        SessionRevision++;
        Notify();
    }

    public void SwitchSession(string sessionId)
    {
        if (string.Equals(ActiveSessionId, sessionId, StringComparison.Ordinal)
            || Sessions.All(s => s.Id != sessionId))
        {
            return;
        }

        ActiveSessionId = sessionId;
        LatestCharts.Clear();
        LatestProposals.Clear();
        SessionRevision++;
        Notify();
    }

    public void DeleteSession(string sessionId)
    {
        var target = Sessions.FirstOrDefault(s => s.Id == sessionId);
        if (target is null) return;

        Sessions.Remove(target);
        if (Sessions.Count == 0)
        {
            Sessions.Add(new AiSessionRecord());
        }

        if (ActiveSessionId == sessionId)
        {
            ActiveSessionId = Sessions[0].Id;
            LatestCharts.Clear();
            LatestProposals.Clear();
            SessionRevision++;
        }

        Notify();
    }

    public void AppendMessage(AiChatMessage message)
    {
        var session = ActiveSession;
        session.Messages.Add(message);
        session.UpdatedAt = DateTime.Now;
        if (session.Title == "新对话" && message.Role == AiChatMessage.RoleUser)
        {
            session.Title = AiConversationStore.TruncateTitle(message.Content);
        }

        Notify();
    }

    public void ClearMessages()
    {
        ActiveSession.Messages.Clear();
        ActiveSession.Title = "新对话";
        ActiveSession.UpdatedAt = DateTime.Now;
        LatestCharts.Clear();
        LatestProposals.Clear();
        PendingQuestion = null;
        SessionRevision++;
        Notify();
    }

    public string ExportActiveSessionMarkdown()
    {
        var session = ActiveSession;
        var sb = new StringBuilder();
        sb.AppendLine($"# DataTrace AI 排障纪要：{session.Title}");
        sb.AppendLine($"- 生成时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"- 来源上下文：{ContextPage.Describe()}");
        sb.AppendLine();
        foreach (var msg in session.Messages)
        {
            var role = msg.Role == AiChatMessage.RoleUser ? "用户" : "AI 助手";
            sb.AppendLine($"## {role}（{msg.At:HH:mm:ss}）");
            sb.AppendLine(msg.Content);
            sb.AppendLine();
        }

        return sb.ToString();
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
