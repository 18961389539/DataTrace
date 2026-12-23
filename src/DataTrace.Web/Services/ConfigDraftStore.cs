using System.Text.Json;
using Microsoft.JSInterop;

namespace DataTrace.Web.Services;

/// <summary>本机配置草稿：保存表单当前内容，不写入配置库、不改变在线版本。</summary>
public sealed record ConfigLocalDraft(string Json, DateTime SavedAt);

/// <summary>
/// 配置页面与编辑对话框的本机草稿存储。
/// </summary>
/// <remarks>
/// 草稿只落在浏览器 localStorage，用于“先记下来、稍后再发布”；
/// 真正的发布仍走原有配置保存与审计链路，避免草稿与在线配置版本混淆。
/// </remarks>
public interface IConfigDraftStore
{
    Task<ConfigLocalDraft?> LoadAsync(string key, CancellationToken cancellationToken = default);

    Task SaveAsync(string key, string json, CancellationToken cancellationToken = default);

    Task RemoveAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>是否存在指定前缀（如 plc:、recipe:）的本机草稿，用于页面发布状态提示。</summary>
    Task<bool> HasAnyAsync(string keyPrefix, CancellationToken cancellationToken = default);

    /// <summary>列出指定前缀的本机草稿键（不带前缀存储键），供工作台待办中心统计未完成草稿。</summary>
    Task<IReadOnlyList<string>> ListKeysAsync(string keyPrefix, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<string>>([]);
}

public sealed class BrowserConfigDraftStore : IConfigDraftStore
{
    private const string Prefix = "datatrace.config-draft.";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IJSRuntime _js;

    public BrowserConfigDraftStore(IJSRuntime js) => _js = js;

    public async Task<ConfigLocalDraft?> LoadAsync(string key, CancellationToken cancellationToken = default)
    {
        try
        {
            var raw = await _js.InvokeAsync<string?>("localStorage.getItem", cancellationToken, Prefix + key);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            return JsonSerializer.Deserialize<ConfigLocalDraft>(raw, JsonOptions);
        }
        catch (Exception)
        {
            // 浏览器存储不可用（隐私模式、SSR 预渲染、测试宿主）时按“没有草稿”处理。
            return null;
        }
    }

    public async Task SaveAsync(string key, string json, CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.Serialize(new ConfigLocalDraft(json, DateTime.Now), JsonOptions);
        await _js.InvokeVoidAsync("localStorage.setItem", cancellationToken, Prefix + key, payload);
    }

    public async Task RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        try
        {
            await _js.InvokeVoidAsync("localStorage.removeItem", cancellationToken, Prefix + key);
        }
        catch (Exception)
        {
            // 清理草稿失败不影响主流程：在线配置已经发布成功。
        }
    }

    public async Task<bool> HasAnyAsync(string keyPrefix, CancellationToken cancellationToken = default)
        => (await ListKeysAsync(keyPrefix, cancellationToken).ConfigureAwait(false)).Count > 0;

    public async Task<IReadOnlyList<string>> ListKeysAsync(string keyPrefix, CancellationToken cancellationToken = default)
    {
        try
        {
            var keys = await _js.InvokeAsync<string[]?>("dtConfigDraftKeys", cancellationToken);
            return (keys ?? [])
                .Where(key => string.IsNullOrEmpty(keyPrefix) || key.StartsWith(keyPrefix, StringComparison.Ordinal))
                .ToList();
        }
        catch (Exception)
        {
            return [];
        }
    }
}
