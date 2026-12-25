using System.Text.Json;
using DataTrace.Application.AiAssistant;

namespace DataTrace.Web.Services;

public sealed class AiSessionRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Title { get; set; } = "新对话";
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
    public List<AiChatMessage> Messages { get; set; } = [];
}

/// <summary>
/// AI 多会话历史持久化（按用户名存放在 DataRoot/ai-conversations/{user}.sessions.json，支持旧版单文件迁移）。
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

    public async Task<List<AiSessionRecord>> LoadSessionsAsync(string userName, CancellationToken ct = default)
    {
        var sessionsPath = SessionsPathFor(userName);
        if (File.Exists(sessionsPath))
        {
            try
            {
                var json = await File.ReadAllTextAsync(sessionsPath, ct).ConfigureAwait(false);
                var list = JsonSerializer.Deserialize<List<AiSessionRecord>>(json, JsonOpts);
                if (list is { Count: > 0 })
                {
                    return list.OrderByDescending(s => s.UpdatedAt).Take(20).ToList();
                }
            }
            catch
            {
            }
        }

        var legacyPath = LegacyPathFor(userName);
        if (File.Exists(legacyPath))
        {
            try
            {
                var json = await File.ReadAllTextAsync(legacyPath, ct).ConfigureAwait(false);
                var oldMsgs = JsonSerializer.Deserialize<List<AiChatMessage>>(json, JsonOpts) ?? [];
                if (oldMsgs.Count > 0)
                {
                    var firstUser = oldMsgs.FirstOrDefault(m => m.Role == AiChatMessage.RoleUser)?.Content;
                    var migrated = new AiSessionRecord
                    {
                        Title = TruncateTitle(firstUser),
                        CreatedAt = oldMsgs.First().At,
                        UpdatedAt = oldMsgs.Last().At,
                        Messages = oldMsgs
                    };
                    var list = new List<AiSessionRecord> { migrated };
                    await SaveSessionsAsync(userName, list, ct).ConfigureAwait(false);
                    return list;
                }
            }
            catch
            {
            }
        }

        return [];
    }

    public async Task SaveSessionsAsync(string userName, IReadOnlyList<AiSessionRecord> sessions, CancellationToken ct = default)
    {
        try
        {
            var trimmed = sessions
                .OrderByDescending(s => s.UpdatedAt)
                .Take(20)
                .Select(s => new AiSessionRecord
                {
                    Id = s.Id,
                    Title = s.Title,
                    CreatedAt = s.CreatedAt,
                    UpdatedAt = s.UpdatedAt,
                    Messages = s.Messages.TakeLast(40).ToList()
                })
                .ToList();
            var json = JsonSerializer.Serialize(trimmed, JsonOpts);
            await File.WriteAllTextAsync(SessionsPathFor(userName), json, ct).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    public static string TruncateTitle(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "新对话";
        }

        var clean = text.ReplaceLineEndings(" ").Trim();
        return clean.Length <= 18 ? clean : clean[..18] + "…";
    }

    private string SessionsPathFor(string userName) => Path.Combine(_dir, $"{SafeName(userName)}.sessions.json");
    private string LegacyPathFor(string userName) => Path.Combine(_dir, $"{SafeName(userName)}.json");

    private static string SafeName(string userName)
        => string.Concat((string.IsNullOrWhiteSpace(userName) ? "default" : userName)
            .Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
}
