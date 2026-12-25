using System.Text.Json;
using DataTrace.Application.AiAssistant;

namespace DataTrace.Web.Services;

/// <summary>
/// 轻量级 AI 对话历史持久化（按用户名存放在 DataRoot/ai-conversations/ 下，刷新页面或跨设备不丢失）。
/// </summary>
public sealed class AiConversationStore
{
    private readonly string _dir;
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web) { WriteIndented = false };

    public AiConversationStore(string dataRoot)
    {
        _dir = Path.Combine(dataRoot, "ai-conversations");
        Directory.CreateDirectory(_dir);
    }

    public async Task<List<AiChatMessage>> LoadAsync(string userName, CancellationToken ct = default)
    {
        var path = PathFor(userName);
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            var json = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
            return JsonSerializer.Deserialize<List<AiChatMessage>>(json, JsonOpts) ?? [];
        }
        catch
        {
            return [];
        }
    }

    public async Task SaveAsync(string userName, IReadOnlyList<AiChatMessage> messages, CancellationToken ct = default)
    {
        try
        {
            var trimmed = messages.TakeLast(40).ToList();
            var json = JsonSerializer.Serialize(trimmed, JsonOpts);
            await File.WriteAllTextAsync(PathFor(userName), json, ct).ConfigureAwait(false);
        }
        catch
        {
            // 对话持久化失败不影响主对话。
        }
    }

    public void Clear(string userName)
    {
        try
        {
            var path = PathFor(userName);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private string PathFor(string userName)
    {
        var safe = string.Concat((string.IsNullOrWhiteSpace(userName) ? "default" : userName)
            .Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
        return Path.Combine(_dir, $"{safe}.json");
    }
}
