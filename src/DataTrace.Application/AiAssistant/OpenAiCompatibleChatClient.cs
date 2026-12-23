using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace DataTrace.Application.AiAssistant;

/// <summary>OpenAI 兼容聊天补全接口（本地 llama-server / 云端均可）。</summary>
public interface IAiChatClient
{
    bool IsAvailable { get; }

    Task<string> CompleteAsync(
        IReadOnlyList<(string Role, string Content)> messages,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// OpenAI 风格 <c>POST {base}/chat/completions</c> 适配器。
/// 本地大模型（llama.cpp server、vLLM、Ollama 的 OpenAI 兼容层）与云端同一套调用。
/// </summary>
public sealed class OpenAiCompatibleChatClient : IAiChatClient
{
    private readonly HttpClient _http;
    private readonly AiAssistantOptions _options;
    private readonly ILogger<OpenAiCompatibleChatClient> _logger;

    public OpenAiCompatibleChatClient(
        HttpClient http,
        AiAssistantOptions options,
        ILogger<OpenAiCompatibleChatClient> logger)
    {
        _http = http;
        _options = options;
        _logger = logger;
    }

    public bool IsAvailable => _options.IsConfigured && _options.Mode != AiAssistantMode.RulesOnly;

    public async Task<string> CompleteAsync(
        IReadOnlyList<(string Role, string Content)> messages,
        CancellationToken cancellationToken = default)
    {
        if (!IsAvailable)
        {
            throw new InvalidOperationException("AI 模型未配置或处于纯规则模式");
        }

        var baseUrl = _options.BaseUrl!.TrimEnd('/');
        // 允许配成 .../v1 或根地址，统一补 /chat/completions。
        var url = baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? $"{baseUrl}/chat/completions"
            : $"{baseUrl}/v1/chat/completions";

        var payload = new ChatCompletionRequest
        {
            Model = _options.Model!,
            Messages = messages
                .Select(m => new ChatMessageDto { Role = m.Role, Content = m.Content })
                .ToList(),
            MaxTokens = _options.MaxTokens,
            Temperature = _options.Temperature
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Content = new StringContent(
            JsonSerializer.Serialize(payload, JsonDefaults.Options),
            Encoding.UTF8,
            "application/json");
        if (!string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, _options.TimeoutSeconds)));

        try
        {
            using var response = await _http.SendAsync(request, cts.Token).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("AI 模型返回 {Status}：{Body}", (int)response.StatusCode, Truncate(body));
                throw new HttpRequestException($"AI 模型返回 {(int)response.StatusCode}");
            }

            var parsed = JsonSerializer.Deserialize<ChatCompletionResponse>(body, JsonDefaults.Options);
            var text = parsed?.Choices?.FirstOrDefault()?.Message?.Content;
            if (string.IsNullOrWhiteSpace(text))
            {
                throw new InvalidOperationException("AI 模型返回空内容");
            }

            return text.Trim();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"AI 模型在 {_options.TimeoutSeconds}s 内未响应");
        }
    }

    private static string Truncate(string s)
        => s.Length <= 200 ? s : s[..200] + "…";

    private sealed class ChatCompletionRequest
    {
        [JsonPropertyName("model")]
        public string Model { get; set; } = "";

        [JsonPropertyName("messages")]
        public List<ChatMessageDto> Messages { get; set; } = [];

        [JsonPropertyName("max_tokens")]
        public int MaxTokens { get; set; }

        [JsonPropertyName("temperature")]
        public double Temperature { get; set; }
    }

    private sealed class ChatMessageDto
    {
        [JsonPropertyName("role")]
        public string Role { get; set; } = "user";

        [JsonPropertyName("content")]
        public string Content { get; set; } = "";
    }

    private sealed class ChatCompletionResponse
    {
        [JsonPropertyName("choices")]
        public List<ChoiceDto>? Choices { get; set; }
    }

    private sealed class ChoiceDto
    {
        [JsonPropertyName("message")]
        public ChatMessageDto? Message { get; set; }
    }

    private static class JsonDefaults
    {
        public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
    }
}
