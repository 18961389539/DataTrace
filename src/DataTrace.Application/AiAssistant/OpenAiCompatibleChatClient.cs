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
        var protocol = ResolveProtocol(baseUrl);
        var url = BuildEndpointUrl(baseUrl, protocol);
        var payloadJson = protocol == AiApiProtocol.Responses
            ? BuildResponsesPayload(messages)
            : BuildChatCompletionsPayload(messages);

        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Content = new StringContent(
            payloadJson,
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

            var text = protocol == AiApiProtocol.Responses
                ? ExtractResponsesText(body)
                : ExtractChatCompletionsText(body);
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

    private AiApiProtocol ResolveProtocol(string baseUrl)
    {
        if (_options.ApiProtocol != AiApiProtocol.Auto)
        {
            return _options.ApiProtocol;
        }

        return baseUrl.EndsWith("/responses", StringComparison.OrdinalIgnoreCase)
            ? AiApiProtocol.Responses
            : AiApiProtocol.ChatCompletions;
    }

    private static string BuildEndpointUrl(string baseUrl, AiApiProtocol protocol)
    {
        if (protocol == AiApiProtocol.Responses)
        {
            if (baseUrl.EndsWith("/responses", StringComparison.OrdinalIgnoreCase))
            {
                return baseUrl;
            }

            return baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                ? $"{baseUrl}/responses"
                : $"{baseUrl}/v1/responses";
        }

        if (baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            return baseUrl;
        }

        return baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? $"{baseUrl}/chat/completions"
            : $"{baseUrl}/v1/chat/completions";
    }

    private string BuildChatCompletionsPayload(IReadOnlyList<(string Role, string Content)> messages)
    {
        var payload = new ChatCompletionRequest
        {
            Model = _options.Model!,
            Messages = messages
                .Select(m => new ChatMessageDto { Role = m.Role, Content = m.Content })
                .ToList(),
            MaxTokens = _options.MaxTokens,
            Temperature = _options.Temperature
        };
        return JsonSerializer.Serialize(payload, JsonDefaults.Options);
    }

    private string BuildResponsesPayload(IReadOnlyList<(string Role, string Content)> messages)
    {
        var systemParts = messages
            .Where(m => string.Equals(m.Role, AiChatMessage.RoleSystem, StringComparison.OrdinalIgnoreCase))
            .Select(m => m.Content)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .ToList();

        var inputMessages = messages
            .Where(m => !string.Equals(m.Role, AiChatMessage.RoleSystem, StringComparison.OrdinalIgnoreCase))
            .Select(m => new ChatMessageDto { Role = m.Role, Content = m.Content })
            .ToList();

        if (inputMessages.Count == 0 && systemParts.Count > 0)
        {
            inputMessages.Add(new ChatMessageDto { Role = AiChatMessage.RoleUser, Content = string.Join("\n\n", systemParts) });
            systemParts.Clear();
        }

        var payload = new ResponsesRequest
        {
            Model = _options.Model!,
            Instructions = systemParts.Count > 0 ? string.Join("\n\n", systemParts) : null,
            Input = inputMessages,
            MaxOutputTokens = _options.MaxTokens,
            Temperature = _options.Temperature
        };
        return JsonSerializer.Serialize(payload, JsonDefaults.Options);
    }

    private static string? ExtractChatCompletionsText(string body)
    {
        var parsed = JsonSerializer.Deserialize<ChatCompletionResponse>(body, JsonDefaults.Options);
        return parsed?.Choices?.FirstOrDefault()?.Message?.Content;
    }

    private static string? ExtractResponsesText(string body)
    {
        var parsed = JsonSerializer.Deserialize<ResponsesResponse>(body, JsonDefaults.Options);
        if (parsed is null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(parsed.OutputText))
        {
            return parsed.OutputText;
        }

        if (parsed.Output is null || parsed.Output.Count == 0)
        {
            return null;
        }

        var parts = new List<string>();
        foreach (var item in parsed.Output)
        {
            if (string.Equals(item.Type, "reasoning", StringComparison.OrdinalIgnoreCase) || item.Content is null)
            {
                continue;
            }

            foreach (var content in item.Content)
            {
                if (!string.IsNullOrWhiteSpace(content.Text))
                {
                    parts.Add(content.Text);
                }
            }
        }

        return parts.Count > 0 ? string.Join("\n", parts) : null;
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

    private sealed class ResponsesRequest
    {
        [JsonPropertyName("model")]
        public string Model { get; set; } = "";

        [JsonPropertyName("instructions")]
        public string? Instructions { get; set; }

        [JsonPropertyName("input")]
        public List<ChatMessageDto> Input { get; set; } = [];

        [JsonPropertyName("max_output_tokens")]
        public int MaxOutputTokens { get; set; }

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

    private sealed class ResponsesResponse
    {
        [JsonPropertyName("output_text")]
        public string? OutputText { get; set; }

        [JsonPropertyName("output")]
        public List<ResponsesOutputItem>? Output { get; set; }
    }

    private sealed class ResponsesOutputItem
    {
        [JsonPropertyName("type")]
        public string? Type { get; set; }

        [JsonPropertyName("content")]
        public List<ResponsesContentItem>? Content { get; set; }
    }

    private sealed class ResponsesContentItem
    {
        [JsonPropertyName("type")]
        public string? Type { get; set; }

        [JsonPropertyName("text")]
        public string? Text { get; set; }
    }

    private static class JsonDefaults
    {
        public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
    }
}
