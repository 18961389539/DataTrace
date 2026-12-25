using System.Text.Json;
using DataTrace.Application.AiAssistant;
using DataTrace.Security;

namespace DataTrace.Web.Services;

/// <summary>
/// 运行时 AI 助手配置持久化（保存在 DataRoot/ai-assistant.json）：
/// 允许在「系统设置」页面在线切换规则/本地/云端模型并即时生效，无需手工改 appsettings.json。
/// ApiKey 落盘前通过 ProductionSecretStore 加密（Windows DPAPI / Linux 受限密钥环），绝不明文落盘或写入普通日志。
/// </summary>
public sealed class AiOptionsStore
{
    private readonly string _path;
    private readonly ProductionSecretStore _secrets;
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public AiOptionsStore(string dataRoot, ProductionSecretStore? secrets = null)
    {
        Directory.CreateDirectory(dataRoot);
        _path = Path.Combine(dataRoot, "ai-assistant.json");
        _secrets = secrets ?? new ProductionSecretStore(dataRoot);
    }

    public void ApplyPersistedOverrides(AiAssistantOptions target)
    {
        // 优先支持外部环境变量 / Linux /run/secrets 注入，避免配置文件出现真实密钥
        var externalKey = _secrets.ReadExternalSecret("DATATRACE_AI_API_KEY", "ai_api_key");
        if (!string.IsNullOrWhiteSpace(externalKey))
        {
            target.ApiKey = externalKey;
        }
        else if (!string.IsNullOrWhiteSpace(target.ApiKey))
        {
            SecretRedactor.RegisterRuntimeSecret(target.ApiKey);
        }

        if (!File.Exists(_path))
        {
            return;
        }

        try
        {
            var json = File.ReadAllText(_path);
            var saved = JsonSerializer.Deserialize<PersistedAiOptions>(json, JsonOpts);
            if (saved is null)
            {
                return;
            }

            target.Mode = saved.Mode;
            target.ApiProtocol = saved.ApiProtocol;
            if (saved.BaseUrl is not null) target.BaseUrl = saved.BaseUrl;
            if (string.IsNullOrWhiteSpace(externalKey) && !string.IsNullOrWhiteSpace(saved.ApiKey))
            {
                var unprotected = _secrets.Unprotect(saved.ApiKey);
                if (!string.IsNullOrWhiteSpace(unprotected))
                {
                    target.ApiKey = unprotected;
                }
            }
            if (saved.Model is not null) target.Model = saved.Model;
            if (saved.MaxTokens > 0) target.MaxTokens = saved.MaxTokens;
            if (saved.TimeoutSeconds > 0) target.TimeoutSeconds = saved.TimeoutSeconds;
            target.Temperature = saved.Temperature;
            target.ReasoningEffort = saved.ReasoningEffort;
        }
        catch
        {
        }
    }

    public async Task SaveAndApplyAsync(AiAssistantOptions target, PersistedAiOptions next, CancellationToken ct = default)
    {
        target.Mode = next.Mode;
        target.ApiProtocol = next.ApiProtocol;
        target.BaseUrl = next.BaseUrl?.Trim();
        if (!string.IsNullOrWhiteSpace(next.ApiKey))
        {
            target.ApiKey = next.ApiKey.Trim();
            SecretRedactor.RegisterRuntimeSecret(target.ApiKey);
        }
        else if (next.ClearApiKey)
        {
            target.ApiKey = null;
        }

        target.Model = next.Model?.Trim();
        target.MaxTokens = Math.Clamp(next.MaxTokens, 128, 32768);
        target.Temperature = Math.Clamp(next.Temperature, 0, 2);
        target.TimeoutSeconds = Math.Clamp(next.TimeoutSeconds, 5, 300);
        target.ReasoningEffort = string.IsNullOrWhiteSpace(next.ReasoningEffort) ? null : next.ReasoningEffort.Trim();

        var toWrite = new PersistedAiOptions
        {
            Mode = target.Mode,
            ApiProtocol = target.ApiProtocol,
            BaseUrl = target.BaseUrl,
            ApiKey = string.IsNullOrWhiteSpace(target.ApiKey) ? null : _secrets.Protect(target.ApiKey),
            Model = target.Model,
            MaxTokens = target.MaxTokens,
            Temperature = target.Temperature,
            TimeoutSeconds = target.TimeoutSeconds,
            ReasoningEffort = target.ReasoningEffort
        };
        var json = JsonSerializer.Serialize(toWrite, JsonOpts);
        await File.WriteAllTextAsync(_path, json, ct).ConfigureAwait(false);
        ProductionSecretStore.EnsureRestrictedFile(_path);
    }
}

public sealed class PersistedAiOptions
{
    public AiAssistantMode Mode { get; set; }
    public AiApiProtocol ApiProtocol { get; set; }
    public string? BaseUrl { get; set; }
    public string? ApiKey { get; set; }
    public bool ClearApiKey { get; set; }
    public string? Model { get; set; }
    public int MaxTokens { get; set; } = 2048;
    public double Temperature { get; set; } = 0.2;
    public int TimeoutSeconds { get; set; } = 60;
    public string? ReasoningEffort { get; set; }
}
