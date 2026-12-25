using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Aiursoft.Kanban.Configuration;
using Aiursoft.Scanner.Abstractions;

namespace Aiursoft.Kanban.Services.Agent;

public class ClaudeClient : IAgentModelClient, ISingletonDependency
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ClaudeClient> _logger;
    private readonly HttpClient _http;

    private static readonly TimeSpan[] ConnectRetryDelays =
    [
        TimeSpan.FromMilliseconds(300),
        TimeSpan.FromMilliseconds(800)
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    public ClaudeClient(IServiceScopeFactory scopeFactory, ILogger<ClaudeClient> logger)
        : this(scopeFactory, logger, new HttpClient { Timeout = TimeSpan.FromMinutes(3) })
    {
    }

    internal ClaudeClient(IServiceScopeFactory scopeFactory, ILogger<ClaudeClient> logger, HttpClient httpClient)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _http = httpClient;
    }

    public Task<ClaudeResponse> SendAsync(
        string systemPrompt,
        List<ClaudeMessage> messages,
        List<ClaudeTool>? tools,
        CancellationToken ct = default,
        int maxTokens = 4096,
        AgentModelProfile modelProfile = AgentModelProfile.Chat) =>
        SendStreamingAsync(systemPrompt, messages, tools, onTextDelta: null, ct, maxTokens, modelProfile);

    public async Task<ClaudeResponse> SendStreamingAsync(
        string systemPrompt,
        List<ClaudeMessage> messages,
        List<ClaudeTool>? tools,
        Func<string, bool, CancellationToken, ValueTask>? onTextDelta,
        CancellationToken ct = default,
        int maxTokens = 4096,
        AgentModelProfile modelProfile = AgentModelProfile.Chat)
    {
        // Resolve per-call so settings changes take effect without restart
        using var scope = _scopeFactory.CreateScope();
        var globalSettings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
        var endpoint = await globalSettings.GetSettingValueAsync(SettingsMap.AnthropicChatEndpoint);
        var model = await globalSettings.GetAnthropicModelAsync(modelProfile);
        var token = await globalSettings.GetSettingValueAsync(SettingsMap.AnthropicApiToken);

        if (string.IsNullOrWhiteSpace(endpoint))
            throw new InvalidOperationException(
                "Anthropic API Endpoint is not configured. Set it in Admin → Global Settings → Anthropic API Endpoint.");

        var streamRequested = onTextDelta is not null;
        var request = new ClaudeRequest
        {
            Model = model,
            MaxTokens = maxTokens,
            System = systemPrompt,
            Messages = messages,
            Tools = tools,
            Stream = streamRequested
        };

        var json = JsonSerializer.Serialize(request, JsonOptions);
        _logger.LogDebug("Claude request ({ModelProfile}): {Json}", modelProfile, json);

        using var response = await SendWithConnectRetryAsync(endpoint, model, token, json, streamRequested, ct);

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(ct);
            var truncated = errorBody.Length > 500 ? errorBody[..500] + "..." : errorBody;
            if (ContextLengthExceededException.IsContextLengthError((int)response.StatusCode, errorBody))
            {
                _logger.LogWarning("Claude API context length exceeded ({StatusCode}): {Body}", (int)response.StatusCode, errorBody);
                throw new ContextLengthExceededException(
                    $"Claude API returned {(int)response.StatusCode}: {truncated}",
                    response.StatusCode);
            }

            _logger.LogError("Claude API error ({StatusCode}): {Body}", (int)response.StatusCode, errorBody);
            throw new HttpRequestException(
                $"Claude API returned {(int)response.StatusCode}: {truncated}",
                inner: null,
                statusCode: response.StatusCode);
        }

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            return await ReadAnthropicSseAsync(response, onTextDelta, ct);
        }

        var responseBody = await response.Content.ReadAsStringAsync(ct);
        _logger.LogDebug("Claude response: {Json}", responseBody);

        var result = JsonSerializer.Deserialize<ClaudeResponse>(responseBody, JsonOptions)
                     ?? throw new InvalidOperationException("Failed to deserialize Claude response.");
        if (onTextDelta is not null && result.GetToolUses().Count == 0)
        {
            var fullText = result.GetText();
            if (!string.IsNullOrEmpty(fullText))
            {
                await onTextDelta(fullText, true, ct);
            }
        }

        return result;
    }

    private async Task<HttpResponseMessage> SendWithConnectRetryAsync(
        string endpoint,
        string model,
        string token,
        string json,
        bool streamRequested,
        CancellationToken ct)
    {
        var endpointAuthority = Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            ? uri.GetLeftPart(UriPartial.Authority)
            : "(invalid)";

        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            using var httpRequest = new HttpRequestMessage(HttpMethod.Post, endpoint);
            httpRequest.Content = new StringContent(json, Encoding.UTF8, "application/json");
            if (streamRequested)
            {
                httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            }

            if (!string.IsNullOrWhiteSpace(token))
            {
                httpRequest.Headers.Add("x-api-key", token);
            }

            try
            {
                return await _http.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (HttpRequestException ex) when (!ct.IsCancellationRequested && attempt < ConnectRetryDelays.Length)
            {
                var delay = ConnectRetryDelays[attempt];
                _logger.LogWarning(
                    ex,
                    "Claude API request failed before receiving response headers (attempt {Attempt}/{MaxAttempts}); retrying in {DelayMs}ms. Endpoint: {Endpoint}; model: {Model}.",
                    attempt + 1,
                    ConnectRetryDelays.Length + 1,
                    (int)delay.TotalMilliseconds,
                    endpointAuthority,
                    model);
                await Task.Delay(delay, ct);
            }
        }
    }

    private static async Task<ClaudeResponse> ReadAnthropicSseAsync(
        HttpResponseMessage response,
        Func<string, bool, CancellationToken, ValueTask>? onTextDelta,
        CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var result = new ClaudeResponse { Role = "assistant" };
        var blocks = new SortedDictionary<int, StreamingBlock>();
        var thinkingBuilder = new StringBuilder();
        var hasToolUse = false;
        var emittedFirstDelta = false;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var line = await reader.ReadLineAsync(ct);
            if (line is null) break;
            if (line.Length == 0 || line[0] == ':') continue;
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;

            var data = line[5..].Trim();
            if (data.Length == 0 || string.Equals(data, "[DONE]", StringComparison.Ordinal)) continue;

            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeProp)) continue;
            var eventType = typeProp.GetString();

            switch (eventType)
            {
                case "message_start":
                    if (root.TryGetProperty("message", out var msg))
                    {
                        if (msg.TryGetProperty("id", out var idProp)) result.Id = idProp.GetString() ?? string.Empty;
                        if (msg.TryGetProperty("role", out var roleProp)) result.Role = roleProp.GetString() ?? "assistant";
                        if (msg.TryGetProperty("usage", out var uProp) && uProp.TryGetProperty("input_tokens", out var inTok))
                        {
                            result.Usage ??= new ClaudeUsage();
                            result.Usage.InputTokens = inTok.GetInt32();
                        }
                    }
                    break;

                case "content_block_start":
                    if (root.TryGetProperty("index", out var idxProp) &&
                        root.TryGetProperty("content_block", out var cb))
                    {
                        var idx = idxProp.GetInt32();
                        var cbType = cb.TryGetProperty("type", out var cbTypeProp) ? cbTypeProp.GetString() ?? string.Empty : string.Empty;
                        var sb = new StreamingBlock { Type = cbType };
                        if (cbType == "tool_use")
                        {
                            if (!hasToolUse && emittedFirstDelta && onTextDelta is not null)
                            {
                                await onTextDelta(string.Empty, true, ct);
                                emittedFirstDelta = false;
                            }
                            hasToolUse = true;
                            if (cb.TryGetProperty("id", out var tid)) sb.Id = tid.GetString();
                            if (cb.TryGetProperty("name", out var tname)) sb.Name = tname.GetString();
                        }
                        else if (cbType == "text" && cb.TryGetProperty("text", out var initText))
                        {
                            var initial = initText.GetString();
                            if (!string.IsNullOrEmpty(initial))
                            {
                                sb.Text.Append(initial);
                                if (onTextDelta is not null && !hasToolUse)
                                {
                                    await onTextDelta(initial, !emittedFirstDelta, ct);
                                    emittedFirstDelta = true;
                                }
                            }
                        }

                        blocks[idx] = sb;
                    }
                    break;

                case "content_block_delta":
                    if (root.TryGetProperty("index", out var dIdxProp) &&
                        root.TryGetProperty("delta", out var deltaProp))
                    {
                        var dIdx = dIdxProp.GetInt32();
                        if (!blocks.TryGetValue(dIdx, out var sb))
                        {
                            sb = new StreamingBlock();
                            blocks[dIdx] = sb;
                        }

                        var deltaType = deltaProp.TryGetProperty("type", out var dtProp) ? dtProp.GetString() : null;
                        if (deltaType == "text_delta" && deltaProp.TryGetProperty("text", out var textProp))
                        {
                            var textChunk = textProp.GetString();
                            if (!string.IsNullOrEmpty(textChunk))
                            {
                                sb.Type = "text";
                                sb.Text.Append(textChunk);
                                if (onTextDelta is not null && !hasToolUse)
                                {
                                    await onTextDelta(textChunk, !emittedFirstDelta, ct);
                                    emittedFirstDelta = true;
                                }
                            }
                        }
                        else if (deltaType == "input_json_delta" && deltaProp.TryGetProperty("partial_json", out var pjProp))
                        {
                            var partial = pjProp.GetString();
                            if (!string.IsNullOrEmpty(partial))
                            {
                                sb.InputJson.Append(partial);
                            }
                        }
                        else if (deltaType == "thinking_delta" && deltaProp.TryGetProperty("thinking", out var thProp))
                        {
                            var thinking = thProp.GetString();
                            if (!string.IsNullOrEmpty(thinking))
                            {
                                thinkingBuilder.Append(thinking);
                            }
                        }
                    }
                    break;

                case "message_delta":
                    if (root.TryGetProperty("delta", out var mdProp) &&
                        mdProp.TryGetProperty("stop_reason", out var srProp) &&
                        srProp.ValueKind == JsonValueKind.String)
                    {
                        result.StopReason = srProp.GetString();
                    }

                    if (root.TryGetProperty("usage", out var duProp) && duProp.TryGetProperty("output_tokens", out var outTok))
                    {
                        result.Usage ??= new ClaudeUsage();
                        result.Usage.OutputTokens = outTok.GetInt32();
                    }
                    break;
            }
        }

        if (thinkingBuilder.Length > 0)
        {
            result.ReasoningContent = thinkingBuilder.ToString();
        }

        foreach (var sb in blocks.Values)
        {
            if (sb.Type == "text")
            {
                result.Content.Add(ClaudeContentBlock.TextBlock(sb.Text.ToString()));
            }
            else if (sb.Type == "tool_use")
            {
                var rawJson = sb.InputJson.ToString();
                Dictionary<string, object?>? parsedInput = null;
                if (!string.IsNullOrWhiteSpace(rawJson))
                {
                    parsedInput = JsonSerializer.Deserialize<Dictionary<string, object?>>(rawJson, JsonOptions);
                }

                result.Content.Add(ClaudeContentBlock.ToolUse(
                    sb.Id ?? string.Empty,
                    sb.Name ?? string.Empty,
                    parsedInput ?? new Dictionary<string, object?>()));
            }
        }

        return result;
    }

    private sealed class StreamingBlock
    {
        public string Type { get; set; } = string.Empty;
        public string? Id { get; set; }
        public string? Name { get; set; }
        public StringBuilder Text { get; } = new();
        public StringBuilder InputJson { get; } = new();
    }
}
