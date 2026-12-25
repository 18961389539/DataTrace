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
    }

    public bool IsOpen { get; private set; }

    public AiPageContext ContextPage { get; private set; } = AiPageContext.Unknown("/");

    public List<AiChatMessage> Messages { get; } = [];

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

    public void ClearMessages()
    {
        Messages.Clear();
        Notify();
    }

    public void Notify() => Changed?.Invoke();
}
