using Aiursoft.Kanban.Entities;
using Aiursoft.Kanban.Events;
using Aiursoft.Kanban.Services.Access;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Server;
using Newtonsoft.Json;

namespace Aiursoft.Kanban.Services.Agent;

public class ProductionAgentExecutor(
    ToolRegistry toolRegistry,
    AdviceService adviceService,
    IAgentModelClient agentModelClient,
    TimeProvider timeProvider,
    ILogger<AgentService> logger)
{
    private readonly ToolRegistry _toolRegistry = toolRegistry;
    private readonly AdviceService _adviceService = adviceService;
    private readonly IAgentModelClient _agentModelClient = agentModelClient;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ILogger<AgentService> _logger = logger;

    private const int MaxLoops = 15;
    private const string FinalSynthesisReminder =
        "<system-reminder>\n" +
        "You have reached the tool step limit for this turn. Do NOT call any tools. " +
        "Synthesize a concise, helpful final answer immediately in the user's language using ONLY the information and tool results already gathered above, and clearly note if anything remains incomplete.\n" +
        "</system-reminder>";

    public async Task<AgentExecutionResult> ExecuteReActLoop(
        IServiceProvider sp,
        AgentConversation conversation,
        AgentExecutionOptions options,
        CancellationToken cancellationToken = default)
    {
        var conversationId = conversation.Id;
        var toolTraces = new List<AgentToolTrace>();

        try
        {
            while (conversation.LoopCount < MaxLoops - 1)
            {
                cancellationToken.ThrowIfCancellationRequested();
                conversation.LoopCount++;
                conversation.State = AgentState.Thinking;
                conversation.LastActivity = _timeProvider.GetUtcNow().UtcDateTime;
                conversation.NotifySnapshot(clearStreamingText: true);

                var response = await CallLlmWithTools(conversation, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();

                var toolUses = response.GetToolUses();
                if (response.StopReason == "max_tokens" && toolUses.Count > 0)
                {
                    // The tool call was cut off mid-arguments, so executing it or
                    // asking the user to approve it would only produce a failed
                    // advice. Feed the truncation back to the model instead.
                    _logger.LogWarning(
                        "Agent tool call truncated by max_tokens for conversation {ConversationId}",
                        conversationId);
                    conversation.Messages.Add(new ToolMessagesItem
                    {
                        Role = "assistant",
                        Content = response.GetText(),
                        ToolCalls = toolUses.Select(tu => new ToolCallData
                        {
                            Id = tu.Id,
                            Type = "function",
                            Function = new ToolCallFunction
                            {
                                Name = tu.Name,
                                Arguments = JsonConvert.SerializeObject(UnwrapJsonElements(tu.Input ?? new()))
                            }
                        }).ToList(),
                        ReasoningContent = response.ReasoningContent
                    });
                    foreach (var tu in toolUses)
                    {
                        conversation.Messages.Add(new ToolMessagesItem
                        {
                            Role = "tool",
                            ToolCallId = tu.Id,
                            Content = "Error: your tool call was cut off because it reached the max_tokens output limit, so its arguments are incomplete. Split the work into smaller batches (for example at most 5-8 cards per call) and retry."
                        });
                    }
                    continue;
                }

                if (toolUses.Count > 0)
                {
                    // Record assistant message with tool calls
                    var assistantToolCalls = toolUses.Select(tu => new ToolCallData
                    {
                        Id = tu.Id,
                        Type = "function",
                        Function = new ToolCallFunction
                        {
                            Name = tu.Name,
                            Arguments = JsonConvert.SerializeObject(UnwrapJsonElements(tu.Input ?? new()))
                        }
                    }).ToList();

                    conversation.Messages.Add(new ToolMessagesItem
                    {
                        Role = "assistant",
                        Content = response.GetText(),
                        ToolCalls = assistantToolCalls,
                        ReasoningContent = response.ReasoningContent
                    });

                    var adviceIds = new List<Guid>();

                    foreach (var tu in toolUses)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (string.IsNullOrEmpty(tu.Name)) continue;
                        var isWrite = _toolRegistry.IsWriteTool(tu.Name);

                        if (isWrite && !options.AutoApproveWrites)
                        {
                            var advice = await CreateAdvice(sp, conversationId, conversation.UserId, tu);
                            cancellationToken.ThrowIfCancellationRequested();
                            adviceIds.Add(advice.Id);
                            continue;
                        }

                        string toolResult;
                        try
                        {
                            toolResult = await ExecuteTool(sp, tu, conversation.UserId, cancellationToken);
                            cancellationToken.ThrowIfCancellationRequested();
                            _logger.LogInformation("{ToolKind} tool executed: {ToolName}",
                                isWrite ? "Write" : "Read",
                                tu.Name);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            toolResult = $"Error executing {tu.Name}: {ex.Message}";
                            _logger.LogWarning(ex, "{ToolKind} tool failed: {ToolName}",
                                isWrite ? "Write" : "Read",
                                tu.Name);
                        }

                        toolTraces.Add(new AgentToolTrace(
                            tu.Id ?? "",
                            tu.Name,
                            UnwrapJsonElements(tu.Input ?? new()),
                            toolResult,
                            conversation.LoopCount));
                        conversation.Messages.Add(new ToolMessagesItem
                        {
                            Role = "tool",
                            ToolCallId = tu.Id,
                            Content = toolResult
                        });
                    }

                    if (adviceIds.Count > 0)
                    {
                        conversation.PendingAdviceIds.AddRange(adviceIds);
                        conversation.State = AgentState.AwaitingApproval;
                        conversation.NotifySnapshot(clearStreamingText: true, completeSubscribers: true);
                        return new AgentExecutionResult(conversation, toolTraces);
                    }

                    conversation.NotifySnapshot(clearStreamingText: true);
                    continue;
                }

                // Text response, conversation complete
                var text = response.GetText();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    conversation.Messages.Add(new ToolMessagesItem
                    {
                        Role = "assistant",
                        Content = text,
                        ReasoningContent = response.ReasoningContent
                    });
                }
                else if (conversation.LoopCount == 1)
                {
                    conversation.Messages.Add(new ToolMessagesItem
                    {
                        Role = "assistant",
                        Content = "I received an empty response from the model. Please check that the LLM endpoint is configured for the Anthropic Messages API format (/v1/messages)."
                    });
                }

                conversation.State = AgentState.Completed;
                conversation.NotifySnapshot(clearStreamingText: true, completeSubscribers: true);
                return new AgentExecutionResult(conversation, toolTraces);
            }

            if (conversation.LoopCount < MaxLoops)
            {
                cancellationToken.ThrowIfCancellationRequested();
                conversation.LoopCount++;
                conversation.State = AgentState.Thinking;
                conversation.LastActivity = _timeProvider.GetUtcNow().UtcDateTime;
                conversation.NotifySnapshot(clearStreamingText: true);

                var synthesisResponse = await CallLlmForFinalSynthesis(conversation, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();

                var synthesizedText = synthesisResponse.GetText();
                if (synthesisResponse.GetToolUses().Count == 0 && !string.IsNullOrWhiteSpace(synthesizedText))
                {
                    conversation.Messages.Add(new ToolMessagesItem
                    {
                        Role = "assistant",
                        Content = synthesizedText,
                        ReasoningContent = synthesisResponse.ReasoningContent
                    });
                    conversation.State = AgentState.Completed;
                    conversation.NotifySnapshot(clearStreamingText: true, completeSubscribers: true);
                    return new AgentExecutionResult(conversation, toolTraces);
                }
            }

            conversation.Messages.Add(new ToolMessagesItem
            {
                Role = "assistant",
                Content = "I've reached the maximum number of steps. Please refine your request or approve pending actions."
            });
            conversation.State = AgentState.Completed;
            conversation.NotifySnapshot(clearStreamingText: true, completeSubscribers: true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            conversation.State = AgentState.Error;
            conversation.ErrorMessage = "Conversation cancelled.";
            conversation.NotifySnapshot(clearStreamingText: true, completeSubscribers: true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Agent ReAct loop failed for conversation {ConversationId}", conversationId);
            conversation.State = AgentState.Error;
            conversation.ErrorMessage = ex.Message;
            conversation.NotifySnapshot(clearStreamingText: true, completeSubscribers: true);
        }

        return new AgentExecutionResult(conversation, toolTraces);
    }

    private async Task<Advice> CreateAdvice(
        IServiceProvider sp,
        Guid conversationId,
        string userId,
        ClaudeContentBlock toolUse)
    {
        var tool = _toolRegistry.GetTool(toolUse.Name ?? "");
        var displayName = tool?.ProtocolTool.Title ?? toolUse.Name ?? "";
        var description = tool?.ProtocolTool.Description ?? "";
        var args = toolUse.Input ?? new Dictionary<string, object?>();
        var result = await BuildParameterDisplay(sp, userId, toolUse.Name ?? "", args);
        var advice = _adviceService.Create(
            conversationId: conversationId,
            toolName: toolUse.Name ?? "",
            toolDisplayName: displayName,
            toolDescription: description,
            parameters: args,
            parameterDisplay: result.DisplayText,
            toolCallId: toolUse.Id,
            displayParameters: result.Parameters,
            resolvedName: result.ResolvedName);
        _logger.LogInformation("Advice created: {AdviceId} for tool {ToolName}", advice.Id, toolUse.Name);
        return advice;
    }

    public async Task ExecuteAdviceAndResume(
        IServiceProvider sp,
        AgentConversation conversation,
        Guid adviceId,
        CancellationToken cancellationToken = default)
    {
        var conversationId = conversation.Id;

        var advice = _adviceService.Get(adviceId);
        if (advice == null || advice.Status != AdviceStatus.Approved) return;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var tool = _toolRegistry.GetTool(advice.ToolName);
            if (tool == null)
            {
                _adviceService.SetResult(adviceId, null, $"Tool not found: {advice.ToolName}");
                return;
            }

            var args = new Dictionary<string, object?>(advice.Parameters);
            // Remove any stale userId that may have been stored in advice params
            args.Remove("userId");

            var result = await ExecuteToolWithArgs(sp, tool, args, conversation.UserId, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            _adviceService.SetResult(adviceId, result, null);

            conversation.Messages.Add(new ToolMessagesItem
            {
                Role = "tool",
                ToolCallId = advice.ToolCallId,
                Content = result
            });

            // Only resume the ReAct loop when ALL pending advice items are resolved.
            // If there are still pending items, stay in AwaitingApproval so the
            // user can approve/reject them. Otherwise the conversation history
            // would have an incomplete tool_calls → tool_result chain.
            var stillPending = _adviceService.GetPendingForConversation(conversationId);
            if (stillPending.Count > 0)
            {
                conversation.State = AgentState.AwaitingApproval;
                return;
            }
            conversation.State = AgentState.Thinking;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            conversation.State = AgentState.Error;
            conversation.ErrorMessage = "Conversation cancelled.";
            return;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Advice execution failed for {AdviceId}", adviceId);
            _adviceService.SetResult(adviceId, null, ex.Message);

            conversation.Messages.Add(new ToolMessagesItem
            {
                Role = "tool",
                ToolCallId = advice.ToolCallId,
                Content = $"Error executing tool: {ex.Message}"
            });

            // Same logic applies after errors: only resume when all pending items resolved
            var stillPending = _adviceService.GetPendingForConversation(conversationId);
            if (stillPending.Count > 0)
            {
                conversation.State = AgentState.AwaitingApproval;
                return;
            }
        }

        await ExecuteReActLoop(sp, conversation, new AgentExecutionOptions(), cancellationToken);
    }

    private async Task<ClaudeResponse> CallLlmWithTools(
        AgentConversation conversation,
        CancellationToken cancellationToken)
    {
        var systemPrompt = conversation.Messages
            .Where(m => m.Role == "system")
            .Select(m => m.Content)
            .FirstOrDefault() ?? "";

        var claudeMessages = ConvertToClaudeMessages(conversation.Messages);
        var tools = BuildClaudeTools();

        _logger.LogDebug("=== Agent request === System: {SystemPrompt}", TruncateDebug(systemPrompt));
        _logger.LogDebug("=== Agent request === Messages ({Count}): {Messages}",
            claudeMessages.Count,
            JsonConvert.SerializeObject(claudeMessages, new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore }));
        _logger.LogDebug("=== Agent request === Tools ({Count}): {Tools}",
            tools.Count,
            JsonConvert.SerializeObject(tools.Select(t => new { t.Name, t.Description })));

        var response = await _agentModelClient.SendStreamingAsync(
            systemPrompt,
            claudeMessages,
            tools,
            (delta, reset, _) =>
            {
                conversation.PublishTextDelta(delta, reset);
                return ValueTask.CompletedTask;
            },
            cancellationToken);

        _logger.LogDebug("=== Agent response === Text: {Text}", TruncateDebug(response.GetText()));
        _logger.LogDebug("=== Agent response === ToolUses ({Count}): {Tools}",
            response.GetToolUses().Count,
            JsonConvert.SerializeObject(response.GetToolUses().Select(t => new { t.Name, t.Input })));
        _logger.LogDebug("=== Agent response === StopReason: {Reason}, Usage: {Usage}",
            response.StopReason,
            JsonConvert.SerializeObject(response.Usage));

        return response;
    }

    private async Task<ClaudeResponse> CallLlmForFinalSynthesis(
        AgentConversation conversation,
        CancellationToken cancellationToken)
    {
        var systemPrompt = conversation.Messages
            .Where(m => m.Role == "system")
            .Select(m => m.Content)
            .FirstOrDefault() ?? "";

        var claudeMessages = ConvertToClaudeMessages(conversation.Messages);
        AppendTransientUserReminder(claudeMessages, FinalSynthesisReminder);

        _logger.LogDebug("=== Agent synthesis request === Messages ({Count})", claudeMessages.Count);

        var response = await _agentModelClient.SendStreamingAsync(
            systemPrompt,
            claudeMessages,
            tools: null,
            (delta, reset, _) =>
            {
                conversation.PublishTextDelta(delta, reset);
                return ValueTask.CompletedTask;
            },
            cancellationToken);

        _logger.LogDebug("=== Agent synthesis response === Text: {Text}, StopReason: {Reason}",
            TruncateDebug(response.GetText()),
            response.StopReason);

        return response;
    }

    private static void AppendTransientUserReminder(List<ClaudeMessage> claudeMessages, string reminder)
    {
        if (claudeMessages.Count > 0 &&
            claudeMessages[^1].Role == "user" &&
            claudeMessages[^1].Content is List<ClaudeContentBlock> existingBlocks)
        {
            claudeMessages[^1] = new ClaudeMessage
            {
                Role = "user",
                Content = new List<ClaudeContentBlock>(existingBlocks) { ClaudeContentBlock.TextBlock(reminder) }
            };
            return;
        }

        claudeMessages.Add(ClaudeMessage.User(reminder));
    }

    private static string TruncateDebug(string? value, int max = 2000)
    {
        if (string.IsNullOrEmpty(value)) return "(empty)";
        return value.Length <= max ? value : value[..max] + $"... (truncated, total {value.Length} chars)";
    }

    private static List<ClaudeMessage> ConvertToClaudeMessages(List<ToolMessagesItem> messages)
    {
        var result = new List<ClaudeMessage>();

        foreach (var msg in messages.Where(m => m.Role != "system"))
        {
            if (msg.Role == "user")
            {
                result.Add(ClaudeMessage.User(msg.Content ?? ""));
            }
            else if (msg.Role == "assistant")
            {
                var blocks = new List<ClaudeContentBlock>();

                if (!string.IsNullOrWhiteSpace(msg.Content))
                    blocks.Add(ClaudeContentBlock.TextBlock(msg.Content));

                if (msg.ToolCalls != null)
                {
                    foreach (var tc in msg.ToolCalls)
                    {
                        var input = TryParseArgs(tc.Function?.Arguments ?? "{}");
                        blocks.Add(ClaudeContentBlock.ToolUse(
                            tc.Id ?? Guid.NewGuid().ToString(),
                            tc.Function?.Name ?? "",
                            input));
                    }
                }

                result.Add(ClaudeMessage.Assistant(blocks, msg.ReasoningContent));
            }
            else if (msg.Role == "tool")
            {
                result.Add(ClaudeMessage.ToolResult(msg.ToolCallId ?? "", msg.Content ?? ""));
            }
        }

        return result;
    }

    private List<ClaudeTool> BuildClaudeTools()
    {
        // CurrentUserService is registered in DI, so MCP's AIFunctionFactory
        // automatically excludes it from InputSchema. No manual stripping needed.
        return _toolRegistry.AllTools.Select(tool =>
        {
            var proto = tool.ProtocolTool;
            return new ClaudeTool
            {
                Name = proto.Name,
                Description = proto.Description,
                InputSchema = System.Text.Json.JsonSerializer.Deserialize<object>(proto.InputSchema.GetRawText())!
            };
        }).ToList();
    }

    private async Task<string> ExecuteTool(
        IServiceProvider sp,
        ClaudeContentBlock toolUse,
        string userId,
        CancellationToken cancellationToken)
    {
        var tool = _toolRegistry.GetTool(toolUse.Name ?? "");
        if (tool == null) return $"Error: Unknown tool '{toolUse.Name}'.";

        var args = UnwrapJsonElements(toolUse.Input ?? new());
        // NEVER include userId in args — user identity is injected via CurrentUserService

        return await ExecuteToolWithArgs(sp, tool, args, userId, cancellationToken);
    }

    private async Task<string> ExecuteToolWithArgs(
        IServiceProvider sp,
        McpServerTool tool,
        Dictionary<string, object?> args,
        string userId,
        CancellationToken cancellationToken = default)
    {
        using var scope = sp.CreateScope();

        // Set the current user on the scoped service before tool invocation.
        // The tool class gets CurrentUserService via constructor injection
        // (or as a method parameter excluded from schema by MCP SDK).
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = userId;

        var jsonArgs = new Dictionary<string, System.Text.Json.JsonElement>();
        foreach (var (key, value) in args)
        {
            // LLMs often send "" for optional parameters instead of omitting them
            // or sending null. Treat empty strings as null so nullable types (int?,
            // bool?, etc.) deserialize correctly.
            var sanitized = value is string s && s.Length == 0 ? null : value;
            var json = System.Text.Json.JsonSerializer.SerializeToElement(sanitized);
            jsonArgs[key] = json;
        }

        var requestParams = new ModelContextProtocol.Protocol.CallToolRequestParams
        {
            Name = tool.ProtocolTool.Name,
            Arguments = jsonArgs
        };

        var request = new RequestContext<ModelContextProtocol.Protocol.CallToolRequestParams>(
            server: NullMcpServer.Instance,
            jsonRpcRequest: new ModelContextProtocol.Protocol.JsonRpcRequest { Method = "tools/call" },
            parameters: requestParams)
        {
            Services = scope.ServiceProvider
        };

        var result = await tool.InvokeAsync(request, cancellationToken);
        var textContent = result.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().FirstOrDefault();
        var resultText = textContent?.Text ?? result.ToString() ?? "Tool executed.";
        if (_toolRegistry.IsWriteTool(tool.ProtocolTool.Name) &&
            !resultText.StartsWith("Error:", StringComparison.OrdinalIgnoreCase))
        {
            var user = await scope.ServiceProvider.GetRequiredService<UserManager<User>>().FindByIdAsync(userId);
            await scope.ServiceProvider.GetRequiredService<IEventPublisher>().Publish(new AgentToolExecutedEvent(
                ToolName: tool.ProtocolTool.Name,
                UserId: userId,
                UserName: user?.DisplayName ?? user?.UserName ?? userId,
                Summary: resultText,
                Arguments: args), cancellationToken);
        }

        return resultText;
    }

    private static Dictionary<string, object?> UnwrapJsonElements(Dictionary<string, object?> args)
    {
        var result = new Dictionary<string, object?>();
        foreach (var (key, value) in args)
        {
            result[key] = value switch
            {
                System.Text.Json.JsonElement el => UnwrapJsonElement(el),
                _ => value
            };
        }
        return result;
    }

    private static object? UnwrapJsonElement(System.Text.Json.JsonElement el)
    {
        return el.ValueKind switch
        {
            System.Text.Json.JsonValueKind.String => el.GetString(),
            System.Text.Json.JsonValueKind.Number => el.TryGetInt64(out var l) ? l : el.GetDouble(),
            System.Text.Json.JsonValueKind.True => true,
            System.Text.Json.JsonValueKind.False => false,
            System.Text.Json.JsonValueKind.Null => null,
            _ => el.GetRawText()
        };
    }

    private static Dictionary<string, object?> TryParseArgs(string json)
    {
        try
        {
            var dict = JsonConvert.DeserializeObject<Dictionary<string, object?>>(json) ?? new();
            return UnwrapJsonElements(dict);
        }
        catch
        {
            return new();
        }
    }

    private sealed record ParameterDisplayResult(
        string DisplayText,
        List<AdviceParameterItem> Parameters,
        string? ResolvedName);

    private static async Task<ParameterDisplayResult> BuildParameterDisplay(
        IServiceProvider sp,
        string userId,
        string toolName,
        Dictionary<string, object?> args)
    {
        var friendlyName = toolName switch
        {
            "CreateBoard" => "Create Board",
            "RenameBoard" => "Rename Board",
            "DeleteBoard" => "Delete Board",
            "CreateColumn" => "Create Column",
            "RenameColumn" => "Rename Column",
            "DeleteColumn" => "Delete Column",
            "UpdateColumnStatus" => "Update Column Status",
            "MoveColumn" => "Move Column",
            "CreateCategory" => "Create Category",
            "RenameCategory" => "Rename Category",
            "DeleteCategory" => "Delete Category",
            "SetCardCategory" => "Set Card Category",
            "CreateCard" => "Create Card",
            "MoveCard" => "Move Card",
            "UpdateCardDetails" => "Update Card Details",
            "AssignCard" => "Assign Card",
            "UpdateCardPriority" => "Update Card Priority",
            "AddLabel" => "Add Label",
            "RemoveLabel" => "Remove Label",
            "BatchCreateCards" => "Batch Create Cards",
            "BatchMoveCards" => "Batch Move Cards",
            "DeleteCard" => "Delete Card",
            _ => toolName
        };

        // Build structured parameter list for UI rendering
        var displayParams = new List<AdviceParameterItem>();
        foreach (var (key, value) in args)
        {
            if (key == "userId") continue;
            var displayKey = key switch
            {
                "columnId" => "Column",
                "targetColumnId" => "Target Column",
                "categoryId" => "Category",
                "boardId" => "Board",
                "cardId" => "Card",
                "assignedUserId" => "Assignee",
                "plannedStartTime" => "Start",
                "dueDate" => "Due",
                "newOrder" => "Position",
                "labelId" => "Label",
                _ => key
            };
            displayParams.Add(new AdviceParameterItem
            {
                Key = key,
                DisplayKey = displayKey,
                Value = value?.ToString()
            });
        }

        // Batch-load entity names for better readability (strictly scoped to caller's readable boards)
        string? resolvedName = null;
        try
        {
            resolvedName = await ResolveDisplayName(sp, userId, toolName, args);
        }
        catch
        {
            // Degrade gracefully — fall back to showing IDs
        }

        // Flat summary string (compact fallback)
        var flatParams = displayParams.Select(p => $"{p.DisplayKey}: {p.Value}");
        var displayText = $"{friendlyName}: {string.Join(", ", flatParams)}";
        if (!string.IsNullOrWhiteSpace(resolvedName))
        {
            displayText += $" | {resolvedName}";
        }

        return new ParameterDisplayResult(displayText, displayParams, resolvedName);
    }

    /// <summary>
    /// Looks up entity names for IDs used in tool arguments,
    /// producing a human-readable summary line (e.g. 'Card "Fix login" on Board "Sprint 1" → Column "Done"').
    /// Only resolves entities belonging to boards the caller can currently read, preventing cross-tenant IDOR.
    /// Returns null when no authorized names could be resolved.
    /// </summary>
    internal static async Task<string?> ResolveDisplayName(
        IServiceProvider sp,
        string userId,
        string toolName,
        Dictionary<string, object?> args)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return null;

        // Only resolve for tools where the context helps
        var relevantTools = new HashSet<string>
        {
            "MoveCard", "UpdateCardDetails", "AssignCard", "UpdateCardPriority",
            "DeleteCard", "AddLabel", "RemoveLabel", "SetCardCategory",
            "MoveColumn", "RenameColumn", "DeleteColumn", "UpdateColumnStatus",
            "CreateCategory", "RenameCategory", "DeleteCategory",
            "RenameBoard", "DeleteBoard",
            "BatchMoveCards"
        };
        if (!relevantTools.Contains(toolName))
            return null;

        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var access = scope.ServiceProvider.GetRequiredService<KanbanAccessService>();
        var readableBoardIds = await KanbanAccessService.GetReadableBoardIdsAsync(db, userId);

        var parts = new List<string>();
        KanbanBoard? authorizedContextBoard = null;

        // Resolve cardId
        if (args.TryGetValue("cardId", out var cardIdObj) && cardIdObj != null)
        {
            if (int.TryParse(cardIdObj.ToString(), out var cardId) && cardId > 0)
            {
                var card = await db.KanbanCards
                    .Include(c => c.Column)
                        .ThenInclude(col => col.Board)
                    .FirstOrDefaultAsync(c => c.Id == cardId);
                if (card != null && readableBoardIds.Contains(card.Column.BoardId))
                {
                    authorizedContextBoard ??= card.Column.Board;
                    parts.Add($"Card \"{card.Title}\"");
                }
            }
        }

        // Resolve cardIds (batch operations)
        var cardIds = new List<int>();
        if (args.TryGetValue("cardIds", out var cardIdsObj) && cardIdsObj != null)
        {
            if (cardIdsObj is System.Text.Json.JsonElement je && je.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var el in je.EnumerateArray())
                {
                    if (el.TryGetInt32(out var cid))
                        cardIds.Add(cid);
                }
            }
            else if (cardIdsObj is IEnumerable<object?> enumerable)
            {
                foreach (var item in enumerable)
                {
                    if (item != null && int.TryParse(item.ToString(), out var cid))
                        cardIds.Add(cid);
                }
            }
        }
        if (cardIds.Count > 0)
        {
            var cards = await db.KanbanCards
                .Include(c => c.Column)
                    .ThenInclude(col => col.Board)
                .Where(c => cardIds.Contains(c.Id) && readableBoardIds.Contains(c.Column.BoardId))
                .ToListAsync();
            if (cards.Count > 0)
            {
                authorizedContextBoard ??= cards[0].Column.Board;
                var titles = cards.Select(c => $"\"{c.Title}\"").ToList();
                parts.Add($"Cards: {string.Join(", ", titles)}");
            }
        }

        // Resolve columnId
        if (args.TryGetValue("columnId", out var colIdObj) && colIdObj != null)
        {
            if (int.TryParse(colIdObj.ToString(), out var colId) && colId > 0)
            {
                var col = await db.KanbanColumns
                    .Include(c => c.Board)
                    .FirstOrDefaultAsync(c => c.Id == colId);
                if (col != null && readableBoardIds.Contains(col.BoardId))
                {
                    authorizedContextBoard ??= col.Board;
                    parts.Add($"Column \"{col.Name}\"");
                }
            }
        }

        // Resolve targetColumnId
        if (args.TryGetValue("targetColumnId", out var tgtColIdObj) && tgtColIdObj != null)
        {
            if (int.TryParse(tgtColIdObj.ToString(), out var tgtColId) && tgtColId > 0)
            {
                var col = await db.KanbanColumns
                    .Include(c => c.Board)
                    .FirstOrDefaultAsync(c => c.Id == tgtColId);
                if (col != null && readableBoardIds.Contains(col.BoardId))
                {
                    authorizedContextBoard ??= col.Board;
                    parts.Add($"Target \"{col.Name}\"");
                }
            }
        }

        // Resolve boardId
        if (args.TryGetValue("boardId", out var boardIdObj) && boardIdObj != null)
        {
            if (int.TryParse(boardIdObj.ToString(), out var boardId) && boardId > 0)
            {
                var board = await db.KanbanBoards.FindAsync(boardId);
                if (board != null && readableBoardIds.Contains(board.Id))
                {
                    authorizedContextBoard ??= board;
                    parts.Add($"Board \"{board.Name}\"");
                }
            }
        }

        // Resolve labelId only when tied to an authorized board context
        if (authorizedContextBoard != null && args.TryGetValue("labelId", out var labelIdObj) && labelIdObj != null)
        {
            if (int.TryParse(labelIdObj.ToString(), out var labelId) && labelId > 0)
            {
                var label = await db.KanbanLabels.FindAsync(labelId);
                if (label != null)
                {
                    parts.Add($"Label \"{label.Name}\"");
                }
            }
        }

        // Resolve categoryId
        if (args.TryGetValue("categoryId", out var catIdObj) && catIdObj != null)
        {
            if (int.TryParse(catIdObj.ToString(), out var catId) && catId > 0)
            {
                var category = await db.KanbanCategories
                    .Include(c => c.Board)
                    .FirstOrDefaultAsync(c => c.Id == catId);
                if (category != null && readableBoardIds.Contains(category.BoardId))
                {
                    authorizedContextBoard ??= category.Board;
                    parts.Add($"Category \"{category.Name}\"");
                }
            }
        }

        // Resolve assignedUserId → user name only for self or assignable members of the authorized board
        if (args.TryGetValue("assignedUserId", out var assigneeIdObj) && assigneeIdObj != null)
        {
            var assigneeId = assigneeIdObj.ToString();
            if (!string.IsNullOrWhiteSpace(assigneeId))
            {
                var canResolveAssignee = assigneeId == userId ||
                    (authorizedContextBoard != null && await access.CanAssignUserToBoardAsync(authorizedContextBoard, assigneeId));
                if (canResolveAssignee)
                {
                    var userManager = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
                    var user = await userManager.FindByIdAsync(assigneeId);
                    if (user != null)
                    {
                        var displayName = KanbanAccessService.GetUserDisplayName(user) ?? assigneeId;
                        parts.Add($"Assignee \"{displayName}\"");
                    }
                }
            }
        }

        return parts.Count > 0 ? string.Join(" → ", parts) : null;
    }
}
