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

    Task<(string Text, IReadOnlyList<AiToolTrace> Traces)> CompleteWithToolsAsync(
        IReadOnlyList<(string Role, string Content)> messages,
        IAiToolExecutor? toolExecutor,
        CancellationToken cancellationToken = default,
        Func<string, Task>? onToolStatus = null)
        => CompleteAsync(messages, cancellationToken)
            .ContinueWith(t => (t.GetAwaiter().GetResult(), (IReadOnlyList<AiToolTrace>)[]), cancellationToken);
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

    public Task<string> CompleteAsync(
        IReadOnlyList<(string Role, string Content)> messages,
        CancellationToken cancellationToken = default)
        => CompleteWithToolsAsync(messages, null, cancellationToken, null)
            .ContinueWith(t => t.GetAwaiter().GetResult().Text, cancellationToken);

    public async Task<(string Text, IReadOnlyList<AiToolTrace> Traces)> CompleteWithToolsAsync(
        IReadOnlyList<(string Role, string Content)> messages,
        IAiToolExecutor? toolExecutor,
        CancellationToken cancellationToken = default,
        Func<string, Task>? onToolStatus = null)
    {
        if (!IsAvailable)
        {
            throw new InvalidOperationException("AI 模型未配置或处于纯规则模式");
        }

        var baseUrl = _options.BaseUrl!.TrimEnd('/');
        var protocol = ResolveProtocol(baseUrl);
        var url = BuildEndpointUrl(baseUrl, protocol);
        var tools = toolExecutor?.Tools ?? [];
        var traces = new List<AiToolTrace>();

        const int maxToolRounds = 5;

        if (protocol == AiApiProtocol.Responses)
        {
            var (instructions, inputItems) = PrepareResponsesInput(messages);
            var toolDtos = tools.Count > 0
                ? tools.Select(t => new ResponsesToolDto
                {
                    Name = t.Name,
                    Description = t.Description,
                    Parameters = t.ParametersSchema
                }).ToList()
                : null;

            for (var round = 0; round <= maxToolRounds; round++)
            {
                var payload = new ResponsesRequest
                {
                    Model = _options.Model!,
                    Instructions = instructions,
                    Input = inputItems,
                    Tools = round < maxToolRounds ? toolDtos : null,
                    MaxOutputTokens = _options.MaxTokens,
                    Temperature = _options.Temperature
                };
                var body = await SendPostAsync(url, JsonSerializer.Serialize(payload, JsonDefaults.Options), cancellationToken)
                    .ConfigureAwait(false);

                var parsed = JsonSerializer.Deserialize<ResponsesResponse>(body, JsonDefaults.Options);
                var calls = ExtractResponsesToolCalls(parsed);
                if (calls.Count == 0 || toolExecutor is null || round == maxToolRounds)
                {
                    var text = ExtractResponsesText(parsed);
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        throw new InvalidOperationException("AI 模型返回空内容");
                    }

                    return (text.Trim(), traces);
                }

                foreach (var call in calls)
                {
                    if (onToolStatus is not null)
                    {
                        await onToolStatus(call.Name).ConfigureAwait(false);
                    }

                    var (resultJson, trace) = await toolExecutor
                        .ExecuteAsync(call.Name, call.ArgumentsJson, cancellationToken)
                        .ConfigureAwait(false);
                    traces.Add(trace);

                    inputItems.Add(new
                    {
                        type = "function_call",
                        call_id = call.CallId,
                        name = call.Name,
                        arguments = call.ArgumentsJson
                    });
                    inputItems.Add(new
                    {
                        type = "function_call_output",
                        call_id = call.CallId,
                        output = resultJson
                    });
                }
            }
        }
        else
        {
            var chatMessages = messages
                .Select(m => (object)new ChatMessageDto { Role = m.Role, Content = m.Content })
                .ToList();
            var toolDtos = tools.Count > 0
                ? tools.Select(t => new ChatToolDto
                {
                    Function = new ChatFunctionDefDto
                    {
                        Name = t.Name,
                        Description = t.Description,
                        Parameters = t.ParametersSchema
                    }
                }).ToList()
                : null;

            for (var round = 0; round <= maxToolRounds; round++)
            {
                var payload = new ChatCompletionRequest
                {
                    Model = _options.Model!,
                    Messages = chatMessages,
                    Tools = round < maxToolRounds ? toolDtos : null,
                    MaxTokens = _options.MaxTokens,
                    Temperature = _options.Temperature
                };
                var body = await SendPostAsync(url, JsonSerializer.Serialize(payload, JsonDefaults.Options), cancellationToken)
                    .ConfigureAwait(false);

                var parsed = JsonSerializer.Deserialize<ChatCompletionResponse>(body, JsonDefaults.Options);
                var msg = parsed?.Choices?.FirstOrDefault()?.Message;
                if (msg?.ToolCalls is not { Count: > 0 } calls || toolExecutor is null || round == maxToolRounds)
                {
                    var text = msg?.Content;
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        throw new InvalidOperationException("AI 模型返回空内容");
                    }

                    return (text.Trim(), traces);
                }

                chatMessages.Add(new
                {
                    role = "assistant",
                    content = msg.Content,
                    tool_calls = calls
                });

                foreach (var call in calls)
                {
                    var name = call.Function?.Name ?? "";
                    var args = call.Function?.Arguments ?? "{}";
                    if (onToolStatus is not null)
                    {
                        await onToolStatus(name).ConfigureAwait(false);
                    }

                    var (resultJson, trace) = await toolExecutor
                        .ExecuteAsync(name, args, cancellationToken)
                        .ConfigureAwait(false);
                    traces.Add(trace);

                    chatMessages.Add(new
                    {
                        role = "tool",
                        tool_call_id = call.Id,
                        content = resultJson
                    });
                }
            }
        }

        throw new InvalidOperationException("AI 模型工具调用轮次超限");
    }

    private async Task<string> SendPostAsync(string url, string payloadJson, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Content = new StringContent(payloadJson, Encoding.UTF8, "application/json");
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

            return body;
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

    private static (string? Instructions, List<object> InputItems) PrepareResponsesInput(
        IReadOnlyList<(string Role, string Content)> messages)
    {
        var systemParts = messages
            .Where(m => string.Equals(m.Role, AiChatMessage.RoleSystem, StringComparison.OrdinalIgnoreCase))
            .Select(m => m.Content)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .ToList();

        var inputItems = messages
            .Where(m => !string.Equals(m.Role, AiChatMessage.RoleSystem, StringComparison.OrdinalIgnoreCase))
            .Select(m => (object)new ChatMessageDto { Role = m.Role, Content = m.Content })
            .ToList();

        if (inputItems.Count == 0 && systemParts.Count > 0)
        {
            inputItems.Add(new ChatMessageDto { Role = AiChatMessage.RoleUser, Content = string.Join("\n\n", systemParts) });
            systemParts.Clear();
        }

        return (systemParts.Count > 0 ? string.Join("\n\n", systemParts) : null, inputItems);
    }

    private static List<AiToolCall> ExtractResponsesToolCalls(ResponsesResponse? parsed)
    {
        if (parsed?.Output is null || parsed.Output.Count == 0)
        {
            return [];
        }

        var calls = new List<AiToolCall>();
        foreach (var item in parsed.Output)
        {
            if (!string.Equals(item.Type, "function_call", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(item.Name))
            {
                continue;
            }

            calls.Add(new AiToolCall(
                item.CallId ?? item.Id ?? Guid.NewGuid().ToString("N"),
                item.Name,
                string.IsNullOrWhiteSpace(item.Arguments) ? "{}" : item.Arguments));
        }

        return calls;
    }

    private static string? ExtractResponsesText(ResponsesResponse? parsed)
    {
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
            if (string.Equals(item.Type, "reasoning", StringComparison.OrdinalIgnoreCase)
                || string.Equals(item.Type, "function_call", StringComparison.OrdinalIgnoreCase)
                || item.Content is null)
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
        public List<object> Messages { get; set; } = [];

        [JsonPropertyName("tools")]
        public List<ChatToolDto>? Tools { get; set; }

        [JsonPropertyName("max_tokens")]
        public int MaxTokens { get; set; }

        [JsonPropertyName("temperature")]
        public double Temperature { get; set; }
    }

    private sealed class ChatToolDto
    {
        [JsonPropertyName("type")]
        public string Type { get; set; } = "function";

        [JsonPropertyName("function")]
        public ChatFunctionDefDto Function { get; set; } = new();
    }

    private sealed class ChatFunctionDefDto
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = "";

        [JsonPropertyName("description")]
        public string Description { get; set; } = "";

        [JsonPropertyName("parameters")]
        public JsonElement Parameters { get; set; }
    }

    private sealed class ResponsesRequest
    {
        [JsonPropertyName("model")]
        public string Model { get; set; } = "";

        [JsonPropertyName("instructions")]
        public string? Instructions { get; set; }

        [JsonPropertyName("input")]
        public List<object> Input { get; set; } = [];

        [JsonPropertyName("tools")]
        public List<ResponsesToolDto>? Tools { get; set; }

        [JsonPropertyName("max_output_tokens")]
        public int MaxOutputTokens { get; set; }

        [JsonPropertyName("temperature")]
        public double Temperature { get; set; }
    }

    private sealed class ResponsesToolDto
    {
        [JsonPropertyName("type")]
        public string Type { get; set; } = "function";

        [JsonPropertyName("name")]
        public string Name { get; set; } = "";

        [JsonPropertyName("description")]
        public string Description { get; set; } = "";

        [JsonPropertyName("parameters")]
        public JsonElement Parameters { get; set; }
    }

    private sealed class ChatMessageDto
    {
        [JsonPropertyName("role")]
        public string Role { get; set; } = "user";

        [JsonPropertyName("content")]
        public string Content { get; set; } = "";

        [JsonPropertyName("tool_calls")]
        public List<ChatToolCallDto>? ToolCalls { get; set; }
    }

    private sealed class ChatToolCallDto
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = "";

        [JsonPropertyName("type")]
        public string Type { get; set; } = "function";

        [JsonPropertyName("function")]
        public ChatFunctionCallDto? Function { get; set; }
    }

    private sealed class ChatFunctionCallDto
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = "";

        [JsonPropertyName("arguments")]
        public string Arguments { get; set; } = "{}";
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
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("type")]
        public string? Type { get; set; }

        [JsonPropertyName("call_id")]
        public string? CallId { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("arguments")]
        public string? Arguments { get; set; }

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
