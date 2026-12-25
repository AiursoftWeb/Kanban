namespace Aiursoft.Kanban.Services.Agent;

/// <summary>
/// Selects which configured LLM model profile should handle a request.
/// </summary>
public enum AgentModelProfile
{
    /// <summary>
    /// Interactive user chat and chat-triggered task planning.
    /// </summary>
    Chat = 0,

    /// <summary>
    /// Background system tasks such as daily planning, daily summary, and weekly report generation.
    /// </summary>
    Background = 1
}

/// <summary>
/// Sends model requests for the production Kanban agent.
/// </summary>
public interface IAgentModelClient
{
    Task<ClaudeResponse> SendAsync(
        string systemPrompt,
        List<ClaudeMessage> messages,
        List<ClaudeTool>? tools,
        CancellationToken cancellationToken = default,
        int maxTokens = 4096,
        AgentModelProfile modelProfile = AgentModelProfile.Chat);

    async Task<ClaudeResponse> SendStreamingAsync(
        string systemPrompt,
        List<ClaudeMessage> messages,
        List<ClaudeTool>? tools,
        Func<string, bool, CancellationToken, ValueTask>? onTextDelta,
        CancellationToken cancellationToken = default,
        int maxTokens = 4096,
        AgentModelProfile modelProfile = AgentModelProfile.Chat)
    {
        var response = await SendAsync(systemPrompt, messages, tools, cancellationToken, maxTokens, modelProfile);
        if (onTextDelta is not null && response.GetToolUses().Count == 0)
        {
            var fullText = response.GetText();
            if (!string.IsNullOrEmpty(fullText))
            {
                await onTextDelta(fullText, true, cancellationToken);
            }
        }

        return response;
    }
}
