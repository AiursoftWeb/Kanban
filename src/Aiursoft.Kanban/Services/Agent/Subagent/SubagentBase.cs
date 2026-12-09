using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Aiursoft.Kanban.Services.Agent.Subagent;

/// <summary>
/// Base class for subagents implementing a mini ReAct (Reasoning + Acting) loop.
/// Each subagent has its own system prompt, filtered tool set, and isolated context
/// (messages are NOT shared with the main agent conversation).
/// </summary>
public abstract class SubagentBase : ISubagent
{
    internal const int MaxToolResultChars = 8_000;
    internal const double ToolResultShrinkFactor = 0.8;
    internal const int MaxToolContextCompactionRetries = 4;
    internal const int MinCompactedToolResultChars = 200;

    internal const string ForcedSummaryUserInstruction =
        "You have reached the maximum number of tool steps and tools are now disabled. " +
        "Do NOT call any tools or emit <tool_call> tags. " +
        "Using only the context and tool results already gathered above, write the complete final response in plain text now.";

    private readonly ToolRegistry _toolRegistry;
    private readonly IAgentModelClient _modelClient;
    private readonly IServiceProvider _rootServices;
    private readonly ILogger _logger;

    // ── Subagent definition (override in derived classes) ──

    public abstract string Name { get; }
    public abstract string Description { get; }
    protected abstract string SystemPrompt { get; }

    /// <summary>Tool names this subagent is allowed to use. Must be read-only tools.</summary>
    public abstract string[] ToolNames { get; }

    /// <summary>Maximum ReAct loop iterations for this subagent.</summary>
    protected abstract int MaxIterations { get; }

    /// <summary>
    /// Selects which configured LLM model profile this subagent uses.
    /// Interactive subagents inherit <see cref="AgentModelProfile.Chat"/>, while background
    /// report subagents override this to <see cref="AgentModelProfile.Background"/>.
    /// </summary>
    protected virtual AgentModelProfile ModelProfile => AgentModelProfile.Chat;

    /// <summary>
    /// Optional concurrency limit. When not null, <see cref="ExecuteWithResultAsync"/> acquires this
    /// semaphore before running. Shared by daily subagents to cap parallel LLM API calls.
    /// </summary>
    protected virtual SemaphoreSlim? ConcurrencyLimit => null;

    /// <summary>Shared semaphore for daily report subagents, initialized lazily with max 2.</summary>
    private static readonly Lazy<SemaphoreSlim> _dailySubagentSemaphore = new(() => new SemaphoreSlim(2, 2));
    protected static SemaphoreSlim DailySubagentSemaphore => _dailySubagentSemaphore.Value;

    protected SubagentBase(
        ToolRegistry toolRegistry,
        IAgentModelClient modelClient,
        IServiceProvider rootServices,
        ILoggerFactory loggerFactory)
    {
        _toolRegistry = toolRegistry;
        _modelClient = modelClient;
        _rootServices = rootServices;
        _logger = loggerFactory.CreateLogger(GetType());
    }

    /// <inheritdoc />
    public async Task<string> ExecuteAsync(string userId, string input, CancellationToken ct)
    {
        var result = await ExecuteWithResultAsync(userId, input, ct);
        return result.Output;
    }

    /// <inheritdoc />
    public async Task<SubagentExecutionResult> ExecuteWithResultAsync(string userId, string input, CancellationToken ct)
    {
        var limit = ConcurrencyLimit;
        if (limit != null)
        {
            await limit.WaitAsync(ct);
            try
            {
                return await ExecuteCoreAsync(userId, input, ct);
            }
            finally
            {
                limit.Release();
            }
        }
        return await ExecuteCoreAsync(userId, input, ct);
    }

    private async Task<SubagentExecutionResult> ExecuteCoreAsync(string userId, string input, CancellationToken ct)
    {
        var totalStopwatch = Stopwatch.StartNew();
        var totalInputTokens = 0;
        var totalOutputTokens = 0;
        var toolContextCompactionAttempts = 0;

        _logger.LogInformation(
            "[Subagent:{Name}] Started | InputLength={InputLen} chars | Tools=[{ToolList}] | MaxIterations={MaxIter}",
            Name, input.Length, string.Join(", ", ToolNames), MaxIterations);

        // Subagent has its own isolated conversation — it never mixes with the
        // main agent's messages. This keeps the subagent focused on its task.
        var messages = new List<ClaudeMessage>
        {
            ClaudeMessage.User(input)
        };

        var tools = BuildTools();

        for (int i = 0; i < MaxIterations; i++)
        {
            ct.ThrowIfCancellationRequested();

            var iterStopwatch = Stopwatch.StartNew();

            _logger.LogDebug("[Subagent:{Name}] Iteration {Iter}/{Max} starting", Name, i + 1, MaxIterations);

            var sendOutcome = await SendWithToolContextCompactionAsync(
                SystemPrompt,
                messages,
                tools,
                maxTokens: 2048,
                phase: string.Create(CultureInfo.InvariantCulture, $"iteration {i + 1}/{MaxIterations}"),
                toolContextCompactionAttempts,
                ct);
            toolContextCompactionAttempts = sendOutcome.CompactionAttempts;

            if (sendOutcome.FailureResult != null)
            {
                return sendOutcome.FailureResult;
            }

            var response = sendOutcome.Response!;
            iterStopwatch.Stop();

            // Track token usage for observability
            var iterInputTokens = response.Usage?.InputTokens ?? 0;
            var iterOutputTokens = response.Usage?.OutputTokens ?? 0;
            totalInputTokens += iterInputTokens;
            totalOutputTokens += iterOutputTokens;

            _logger.LogInformation(
                "[Subagent:{Name}] Iteration {Iter}/{Max} | LLM: {InputTok}+{OutputTok} tokens | {Elapsed}ms | StopReason={StopReason}",
                Name, i + 1, MaxIterations, iterInputTokens, iterOutputTokens,
                iterStopwatch.ElapsedMilliseconds, response.StopReason);

            var validToolUses = response.GetToolUses()
                .Where(tu => !string.IsNullOrEmpty(tu.Name))
                .ToList();
            if (validToolUses.Count > 0)
            {
                var thoughtText = response.GetText();
                if (!string.IsNullOrWhiteSpace(thoughtText))
                {
                    _logger.LogDebug("[Subagent:{Name}] Thought: {Thought}",
                        Name, Truncate(thoughtText, 300));
                }

                // Append assistant message with tool_call blocks and execute all tools in a single user turn
                var assistantBlocks = new List<ClaudeContentBlock>();
                if (!string.IsNullOrWhiteSpace(thoughtText))
                    assistantBlocks.Add(ClaudeContentBlock.TextBlock(thoughtText));

                var toolCalls = new List<(string Id, ClaudeContentBlock ToolUse)>(validToolUses.Count);
                foreach (var tu in validToolUses)
                {
                    var toolCallId = string.IsNullOrEmpty(tu.Id) ? Guid.NewGuid().ToString() : tu.Id;
                    toolCalls.Add((toolCallId, tu));
                    assistantBlocks.Add(ClaudeContentBlock.ToolUse(
                        toolCallId,
                        tu.Name!,
                        tu.Input ?? new Dictionary<string, object?>()));
                }
                messages.Add(ClaudeMessage.Assistant(assistantBlocks, response.ReasoningContent));

                // Execute each tool synchronously (no advice — subagents only use read tools)
                var toolResultBlocks = new List<ClaudeContentBlock>(toolCalls.Count);
                foreach (var (toolCallId, tu) in toolCalls)
                {
                    var toolStopwatch = Stopwatch.StartNew();
                    string toolResult;
                    try
                    {
                        toolResult = await ExecuteTool(userId, tu);
                        toolStopwatch.Stop();

                        _logger.LogInformation(
                            "[Subagent:{Name}] Tool call: {ToolName}({Args}) → {ResultLen} chars | {Elapsed}ms",
                            Name, tu.Name, SummarizeArgs(tu.Input), toolResult.Length,
                            toolStopwatch.ElapsedMilliseconds);
                    }
                    catch (Exception ex)
                    {
                        toolStopwatch.Stop();
                        _logger.LogError(ex,
                            "[Subagent:{Name}] Tool call FAILED: {ToolName} | {Elapsed}ms",
                            Name, tu.Name, toolStopwatch.ElapsedMilliseconds);
                        toolResult = $"Error executing {tu.Name}: {ex.Message}";
                    }

                    toolResultBlocks.Add(ClaudeContentBlock.ToolResultBlock(toolCallId, TruncateToolResult(toolResult)));
                }

                messages.Add(ClaudeMessage.ToolResults(toolResultBlocks));
                continue;
            }

            // No tool calls — subagent produced a final text response
            var finalText = response.GetText();
            if (!string.IsNullOrWhiteSpace(finalText))
            {
                totalStopwatch.Stop();
                _logger.LogInformation(
                    "[Subagent:{Name}] COMPLETED | Iterations={Iter} | Total tokens: {InTok}+{OutTok} | Output={OutLen} chars | Total {TotalMs}ms",
                    Name, i + 1, totalInputTokens, totalOutputTokens,
                    finalText.Length, totalStopwatch.ElapsedMilliseconds);
                _logger.LogInformation(
                    "[Subagent:{Name}] Output: {Output}",
                    Name, Truncate(finalText, 2000));
                return SubagentExecutionResult.Success(finalText);
            }

            // Empty response without tool calls — shouldn't normally happen
            _logger.LogWarning("[Subagent:{Name}] Empty response at iteration {Iter}", Name, i + 1);
            return SubagentExecutionResult.Failure(
                $"Subagent '{Name}' returned an empty response.",
                "LLM returned an empty response.");
        }

        // Max iterations reached — ask the LLM one final time using accumulated context
        _logger.LogWarning(
            "[Subagent:{Name}] MAX ITERATIONS ({Max}) reached | Total tokens so far: {InTok}+{OutTok}",
            Name, MaxIterations, totalInputTokens, totalOutputTokens);

        AppendTrailingUserInstruction(messages, ForcedSummaryUserInstruction);

        var finalSystemPrompt = SystemPrompt + "\n\n" + ForcedSummaryUserInstruction;

        // Try to get one final summary without tools
        var finalOutcome = await SendWithToolContextCompactionAsync(
            finalSystemPrompt,
            messages,
            tools: null,
            maxTokens: 2048,
            phase: "final summary",
            toolContextCompactionAttempts,
            ct);
        toolContextCompactionAttempts = finalOutcome.CompactionAttempts;

        if (finalOutcome.FailureResult != null)
        {
            if (finalOutcome.FailureResult.ContextLengthExceeded)
            {
                return finalOutcome.FailureResult;
            }

            totalStopwatch.Stop();
            _logger.LogError(
                "[Subagent:{Name}] FAILED — no output after {Max} iterations and forced summary | Total {TotalMs}ms",
                Name, MaxIterations, totalStopwatch.ElapsedMilliseconds);
            return SubagentExecutionResult.Failure(
                $"Subagent '{Name}' reached the maximum number of steps without producing a complete plan.",
                finalOutcome.FailureResult.ErrorMessage ?? $"No output after {MaxIterations} iterations and forced summary.");
        }

        var finalResponse = finalOutcome.Response!;
        totalInputTokens += finalResponse.Usage?.InputTokens ?? 0;
        totalOutputTokens += finalResponse.Usage?.OutputTokens ?? 0;

        var summary = finalResponse.GetText();
        if (string.IsNullOrWhiteSpace(summary))
        {
            var strayToolUses = finalResponse.GetToolUses()
                .Where(tu => !string.IsNullOrEmpty(tu.Name))
                .ToList();
            if (strayToolUses.Count > 0)
            {
                _logger.LogWarning(
                    "[Subagent:{Name}] Forced summary returned {Count} tool_use block(s) with empty text; running plain-text recovery",
                    Name, strayToolUses.Count);

                var strayAssistantBlocks = new List<ClaudeContentBlock>(strayToolUses.Count);
                var disabledResultBlocks = new List<ClaudeContentBlock>(strayToolUses.Count + 1);
                foreach (var tu in strayToolUses)
                {
                    var strayId = string.IsNullOrEmpty(tu.Id) ? Guid.NewGuid().ToString() : tu.Id;
                    strayAssistantBlocks.Add(ClaudeContentBlock.ToolUse(
                        strayId,
                        tu.Name!,
                        tu.Input ?? new Dictionary<string, object?>()));
                    disabledResultBlocks.Add(ClaudeContentBlock.ToolResultBlock(
                        strayId,
                        "Tool execution is disabled because the maximum step limit has been reached. Do not call any tools."));
                }

                disabledResultBlocks.Add(ClaudeContentBlock.TextBlock(
                    "Tools are disabled. Write your final response in plain text immediately."));

                messages.Add(ClaudeMessage.Assistant(strayAssistantBlocks, finalResponse.ReasoningContent));
                messages.Add(ClaudeMessage.ToolResults(disabledResultBlocks));

                var recoveryOutcome = await SendWithToolContextCompactionAsync(
                    finalSystemPrompt,
                    messages,
                    tools: null,
                    maxTokens: 2048,
                    phase: "final summary recovery",
                    toolContextCompactionAttempts,
                    ct);
                if (recoveryOutcome.FailureResult?.ContextLengthExceeded == true)
                {
                    return recoveryOutcome.FailureResult;
                }

                if (recoveryOutcome.Response != null)
                {
                    totalInputTokens += recoveryOutcome.Response.Usage?.InputTokens ?? 0;
                    totalOutputTokens += recoveryOutcome.Response.Usage?.OutputTokens ?? 0;
                    summary = recoveryOutcome.Response.GetText();
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(summary))
        {
            totalStopwatch.Stop();
            _logger.LogInformation(
                "[Subagent:{Name}] COMPLETED (forced summary) | Total iterations={Iter} | Total tokens: {InTok}+{OutTok} | Output={OutLen} chars | Total {TotalMs}ms",
                Name, MaxIterations, totalInputTokens, totalOutputTokens,
                summary.Length, totalStopwatch.ElapsedMilliseconds);
            _logger.LogInformation(
                "[Subagent:{Name}] Output: {Output}",
                Name, Truncate(summary, 2000));
            return SubagentExecutionResult.Success(summary);
        }

        totalStopwatch.Stop();
        _logger.LogError(
            "[Subagent:{Name}] FAILED — no output after {Max} iterations and forced summary | Total {TotalMs}ms",
            Name, MaxIterations, totalStopwatch.ElapsedMilliseconds);
        return SubagentExecutionResult.Failure(
            $"Subagent '{Name}' reached the maximum number of steps without producing a complete plan.",
            $"No output after {MaxIterations} iterations and forced summary.");
    }

    private static void AppendTrailingUserInstruction(List<ClaudeMessage> messages, string instruction)
    {
        if (messages.Count > 0 &&
            string.Equals(messages[^1].Role, "user", StringComparison.Ordinal))
        {
            if (messages[^1].Content is List<ClaudeContentBlock> blocks)
            {
                blocks.Add(ClaudeContentBlock.TextBlock(instruction));
                return;
            }

            if (messages[^1].Content is string existingText)
            {
                messages[^1].Content = string.IsNullOrEmpty(existingText)
                    ? instruction
                    : existingText + "\n\n" + instruction;
                return;
            }
        }

        messages.Add(ClaudeMessage.User(instruction));
    }

    private async Task<(ClaudeResponse? Response, SubagentExecutionResult? FailureResult, int CompactionAttempts)>
        SendWithToolContextCompactionAsync(
            string systemPrompt,
            List<ClaudeMessage> messages,
            List<ClaudeTool>? tools,
            int maxTokens,
            string phase,
            int compactionAttempts,
            CancellationToken ct)
    {
        while (true)
        {
            var stopwatch = Stopwatch.StartNew();
            try
            {
                var response = await _modelClient.SendAsync(systemPrompt, messages, tools, ct, maxTokens, ModelProfile);
                return (response, null, compactionAttempts);
            }
            catch (Exception ex) when (IsContextLengthError(ex))
            {
                if (compactionAttempts < MaxToolContextCompactionRetries &&
                    TryCompactMessagesForContextOverflow(messages))
                {
                    compactionAttempts++;
                    _logger.LogWarning(
                        "[Subagent:{Name}] Context length exceeded at {Phase} after {Elapsed}ms; compacted tool history (attempt {Attempt}/{MaxAttempts}) and retrying",
                        Name, phase, stopwatch.ElapsedMilliseconds, compactionAttempts, MaxToolContextCompactionRetries);
                    continue;
                }

                _logger.LogWarning(
                    "[Subagent:{Name}] Context length exceeded at {Phase} after {Elapsed}ms (compactions={Compactions}): {Error}",
                    Name, phase, stopwatch.ElapsedMilliseconds, compactionAttempts, ex.Message);
                return (null, SubagentExecutionResult.Failure(
                    $"Subagent '{Name}' failed: {ex.Message}",
                    ex.Message,
                    contextLengthExceeded: true), compactionAttempts);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "[Subagent:{Name}] LLM call FAILED at {Phase} after {Elapsed}ms",
                    Name, phase, stopwatch.ElapsedMilliseconds);
                return (null, SubagentExecutionResult.Failure(
                    $"Subagent '{Name}' failed: {ex.Message}",
                    ex.Message), compactionAttempts);
            }
        }
    }

    private static bool IsContextLengthError(Exception ex) =>
        ex is ContextLengthExceededException ||
        ContextLengthExceededException.IsContextLengthErrorMessage(ex.Message);

    internal static bool TryCompactMessagesForContextOverflow(List<ClaudeMessage> messages)
    {
        if (messages.Count <= 1)
        {
            return false;
        }

        // First pass: shrink every tool_result block above the minimum length to 80% of its current length.
        var shrunkAny = false;
        for (var i = 1; i < messages.Count; i++)
        {
            if (messages[i].Content is not List<ClaudeContentBlock> blocks)
            {
                continue;
            }

            foreach (var block in blocks)
            {
                if (!string.Equals(block.Type, "tool_result", StringComparison.Ordinal) ||
                    block.Content is not string text ||
                    text.Length <= MinCompactedToolResultChars)
                {
                    continue;
                }

                var targetLen = Math.Max(MinCompactedToolResultChars, (int)Math.Floor(text.Length * ToolResultShrinkFactor));
                if (targetLen >= text.Length)
                {
                    targetLen = text.Length - 1;
                }

                const string suffix = "\n... [compacted to fit context budget]";
                var keep = Math.Max(0, targetLen - suffix.Length);
                var compacted = keep > 0 ? text[..keep] + suffix : text[..targetLen];
                if (compacted.Length < text.Length)
                {
                    block.Content = compacted;
                    shrunkAny = true;
                }
            }
        }

        if (shrunkAny)
        {
            return true;
        }

        // Second pass: if tool results are already at floor and there are multiple tool turns, drop the oldest turn.
        if (messages.Count > 3 && string.Equals(messages[1].Role, "assistant", StringComparison.Ordinal))
        {
            for (var i = 2; i < messages.Count; i++)
            {
                if (string.Equals(messages[i].Role, "assistant", StringComparison.Ordinal))
                {
                    messages.RemoveRange(1, i - 1);
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Build the Claude tool definitions filtered to only this subagent's allowed tools.
    /// </summary>
    private List<ClaudeTool> BuildTools()
    {
        return _toolRegistry.AllTools
            .Where(t => ToolNames.Contains(t.ProtocolTool.Name))
            .Select(t =>
            {
                var proto = t.ProtocolTool;
                return new ClaudeTool
                {
                    Name = proto.Name,
                    Description = proto.Description,
                    InputSchema = JsonSerializer.Deserialize<object>(proto.InputSchema.GetRawText())!
                };
            }).ToList();
    }

    /// <summary>
    /// Execute a single read tool on behalf of the subagent. Mirrors the pattern in
    /// AgentService.ExecuteToolWithArgs: creates a scoped container, sets the current
    /// user, serializes arguments, and invokes the MCP tool.
    /// </summary>
    private async Task<string> ExecuteTool(string userId, ClaudeContentBlock toolUse)
    {
        var tool = _toolRegistry.GetTool(toolUse.Name ?? "");
        if (tool == null)
            return $"Error: Unknown tool '{toolUse.Name}'.";

        var rawArgs = toolUse.Input ?? new Dictionary<string, object?>();

        // Sanitize empty strings to null (LLMs often pass "" for optional params)
        var sanitized = new Dictionary<string, object?>();
        foreach (var (key, value) in rawArgs)
        {
            sanitized[key] = value is string s && s.Length == 0 ? null : value;
        }

        using var scope = _rootServices.CreateScope();

        // Set the current user on the scoped service before tool invocation
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = userId;

        var jsonArgs = new Dictionary<string, JsonElement>();
        foreach (var (key, value) in sanitized)
        {
            var json = JsonSerializer.SerializeToElement(value);
            jsonArgs[key] = json;
        }

        var requestParams = new CallToolRequestParams
        {
            Name = tool.ProtocolTool.Name,
            Arguments = jsonArgs
        };

        var request = new RequestContext<CallToolRequestParams>(
            server: NullMcpServer.Instance,
            jsonRpcRequest: new JsonRpcRequest { Method = "tools/call" },
            parameters: requestParams)
        {
            Services = scope.ServiceProvider
        };

        var result = await tool.InvokeAsync(request);
        var textContent = result.Content.OfType<TextContentBlock>().FirstOrDefault();
        return textContent?.Text ?? result.ToString() ?? "Tool executed.";
    }

    // ── Helpers ─────────────────────────────────────────────

    private static string TruncateToolResult(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= MaxToolResultChars)
        {
            return value;
        }

        var suffix = string.Create(
            CultureInfo.InvariantCulture,
            $"\n... [truncated from {value.Length} chars to fit context budget]");
        var keep = Math.Max(0, MaxToolResultChars - suffix.Length);
        return value[..keep] + suffix;
    }

    /// <summary>Truncate a string for log display, adding "…" when cut.</summary>
    private static string Truncate(string value, int maxLen)
    {
        if (string.IsNullOrEmpty(value)) return "(empty)";
        return value.Length <= maxLen ? value : value[..maxLen] + "…";
    }

    /// <summary>Build a compact human-readable summary of tool arguments.</summary>
    private static string SummarizeArgs(Dictionary<string, object?>? args)
    {
        if (args == null || args.Count == 0) return "";
        var parts = new List<string>();
        foreach (var (k, v) in args)
        {
            var valStr = v switch
            {
                null => "null",
                string s when s.Length == 0 => "\"\"",
                string s when s.Length > 60 => $"\"{s[..60]}…\"",
                string s => $"\"{s}\"",
                _ => v.ToString() ?? "?"
            };
            parts.Add($"{k}={valStr}");
        }
        return string.Join(", ", parts);
    }
}
