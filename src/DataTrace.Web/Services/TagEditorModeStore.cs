using Microsoft.JSInterop;

namespace DataTrace.Web.Services;

/// <summary>点位编辑器的显示模式：简易模式只展示常用配置，专业模式展示全部参数。</summary>
public enum TagEditorMode
{
    Simple = 0,
    Professional = 1
}

/// <summary>记住工程师上次使用的点位编辑模式（按浏览器本地存储保存，不进入配置库）。</summary>
public interface ITagEditorModeStore
{
    Task<TagEditorMode> LoadAsync(CancellationToken cancellationToken = default);

    Task SaveAsync(TagEditorMode mode, CancellationToken cancellationToken = default);
}

public sealed class BrowserTagEditorModeStore : ITagEditorModeStore
{
    private const string StorageKey = "datatrace.tag-editor.mode";

    private readonly IJSRuntime _js;

    public BrowserTagEditorModeStore(IJSRuntime js) => _js = js;

    public async Task<TagEditorMode> LoadAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var raw = await _js.InvokeAsync<string?>("localStorage.getItem", cancellationToken, StorageKey);
            return string.Equals(raw, "professional", StringComparison.OrdinalIgnoreCase)
                ? TagEditorMode.Professional
                : TagEditorMode.Simple;
        }
        catch (Exception)
        {
            // 浏览器存储不可用（隐私模式、SSR 预渲染、单元测试宿主）时按首次使用处理：简易模式。
            return TagEditorMode.Simple;
        }
    }

    public async Task SaveAsync(TagEditorMode mode, CancellationToken cancellationToken = default)
    {
        try
        {
            await _js.InvokeVoidAsync("localStorage.setItem", cancellationToken, StorageKey,
                mode == TagEditorMode.Professional ? "professional" : "simple");
        }
        catch (Exception)
        {
            // 记不住偏好不影响本次编辑，下次打开退回简易模式。
        }
    }
}
