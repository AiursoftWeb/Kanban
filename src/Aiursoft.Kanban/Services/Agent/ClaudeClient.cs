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

    public async Task<ClaudeResponse> SendAsync(
        string systemPrompt,
        List<ClaudeMessage> messages,
        List<ClaudeTool>? tools,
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

        var request = new ClaudeRequest
        {
            Model = model,
            MaxTokens = maxTokens,
            System = systemPrompt,
            Messages = messages,
            Tools = tools,
            Stream = false
        };

        var json = JsonSerializer.Serialize(request, JsonOptions);
        _logger.LogDebug("Claude request ({ModelProfile}): {Json}", modelProfile, json);

        var httpRequest = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

        if (!string.IsNullOrWhiteSpace(token))
        {
            httpRequest.Headers.Add("x-api-key", token);
        }

        var response = await _http.SendAsync(httpRequest, ct);
        var responseBody = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode)
        {
            var truncated = responseBody.Length > 500 ? responseBody[..500] + "..." : responseBody;
            if (ContextLengthExceededException.IsContextLengthError((int)response.StatusCode, responseBody))
            {
                _logger.LogWarning("Claude API context length exceeded ({StatusCode}): {Body}", (int)response.StatusCode, responseBody);
                throw new ContextLengthExceededException(
                    $"Claude API returned {(int)response.StatusCode}: {truncated}",
                    response.StatusCode);
            }

            _logger.LogError("Claude API error ({StatusCode}): {Body}", (int)response.StatusCode, responseBody);
            throw new HttpRequestException(
                $"Claude API returned {(int)response.StatusCode}: {truncated}",
                inner: null,
                statusCode: response.StatusCode);
        }

        _logger.LogDebug("Claude response: {Json}", responseBody);

        var result = JsonSerializer.Deserialize<ClaudeResponse>(responseBody, JsonOptions);
        return result ?? throw new InvalidOperationException("Failed to deserialize Claude response.");
    }
}
