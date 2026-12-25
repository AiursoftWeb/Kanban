using Aiursoft.Kanban.Entities;
using Aiursoft.Kanban.Models.AgentViewModels;
using Aiursoft.Kanban.Services;
using Aiursoft.Kanban.Services.Access;
using Aiursoft.Kanban.Services.Agent;
using Aiursoft.UiStack.Navigation;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.Kanban.Controllers;

[Authorize]
public class AgentController(
    IAgentService agentService,
    AdviceService adviceService,
    KanbanAccessService access,
    TemplateDbContext db,
    UserManager<User> userManager,
    MarkItDownService markItDownService) : Controller
{
    public static bool IsAgentConfigured(string? endpoint, string? model) =>
        !string.IsNullOrWhiteSpace(endpoint) && !string.IsNullOrWhiteSpace(model);

    [HttpGet]
    [LimitPerMin(60)]
    [RenderInNavBar(
        NavGroupName = "Features",
        NavGroupOrder = 2,
        CascadedLinksGroupName = "My Tasks",
        CascadedLinksIcon = "bot",
        CascadedLinksOrder = 3,
        LinkText = "AI Assistant",
        LinkOrder = 2)]
    public async Task<IActionResult> Index(int? boardId)
    {
        var userId = userManager.GetUserId(User)!;

        // Load boards the user owns or has access to
        var ownedBoards = await db.KanbanBoards
            .Where(b => b.UserId == userId)
            .OrderBy(b => b.Order)
            .ToListAsync();

        KanbanBoard? currentBoard = null;
        if (boardId.HasValue)
        {
            currentBoard = await db.KanbanBoards
                .Include(b => b.Columns)
                .FirstOrDefaultAsync(b => b.Id == boardId.Value);

            if (currentBoard != null && !await access.HasReadAccess(currentBoard, userId))
                return Forbid();
        }

        return this.StackView(new AgentIndexViewModel
        {
            CurrentBoard = currentBoard,
            UserBoards = ownedBoards
        });
    }

    [HttpPost]
    [LimitPerMin(60)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ConvertExcel(IFormFile? file)
    {
        if (file == null || file.Length == 0)
            return BadRequest(new { Error = "No file uploaded." });

        var extension = Path.GetExtension(file.FileName).ToLowerInvariant();
        if (extension != ".xlsx")
            return BadRequest(new { Error = "Only .xlsx files are supported. Please convert .xls to .xlsx before uploading." });

        // 10 MB limit
        if (file.Length > 10 * 1024 * 1024)
            return BadRequest(new { Error = "File size exceeds 10 MB limit." });

        try
        {
            using var stream = file.OpenReadStream();
            var markdown = await markItDownService.ConvertExcelToMarkdownAsync(
                stream, file.FileName, HttpContext.RequestAborted);
            return Ok(new { markdown, fileName = file.FileName });
        }
        catch (Exception ex)
        {
            return StatusCode(502, new { Error = $"Excel conversion failed: {ex.Message}" });
        }
    }

    [HttpPost]
    [LimitPerMin(60)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SendMessage([FromBody] SendMessageRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Message))
            return BadRequest(new { Error = "Message is required." });

        var userId = userManager.GetUserId(User)!;

        // Continue existing conversation
        if (request.ConversationId.HasValue)
        {
            var conversationId = await agentService.ContinueRunAsync(
                request.ConversationId.Value, userId, request.Message, request.ExcelMarkdown);
            if (conversationId == null)
                return BadRequest(new { Error = "Conversation not found, not yours, or still processing." });
            return Ok(new { ConversationId = conversationId.Value });
        }

        // Start new conversation
        if (request.BoardId > 0)
        {
            var board = await db.KanbanBoards.FindAsync(request.BoardId);
            if (board == null)
                return NotFound(new { Error = "Board not found." });

            if (!await access.HasReadAccess(board, userId))
                return Forbid();
        }

        var newConversationId = await agentService.StartRun(userId, request.BoardId, request.Message, request.ExcelMarkdown);
        return Ok(new { ConversationId = newConversationId });
    }

    [HttpGet]
    [LimitPerMin(240)]
    public async Task<IActionResult> Status(Guid conversationId)
    {
        var userId = userManager.GetUserId(User)!;
        var conversation = await agentService.GetConversationAsync(conversationId, userId);
        if (conversation == null)
            return NotFound(new { Error = "Conversation not found." });

        return Ok(BuildStatusViewModel(conversation));
    }

    [HttpGet]
    [LimitPerMin(120)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task Stream(Guid conversationId, CancellationToken cancellationToken)
    {
        var userId = userManager.GetUserId(User)!;
        var conversation = await agentService.GetConversationAsync(conversationId, userId);
        if (conversation == null)
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var subscription = conversation.Subscribe();
        using var lease = subscription.Lease;
        Response.Headers.ContentType = "text/event-stream; charset=utf-8";
        Response.Headers.CacheControl = "no-cache, no-transform";
        Response.Headers["X-Accel-Buffering"] = "no";

        var lastSentVersion = conversation.StreamVersion;
        var initial = BuildStatusViewModel(conversation);
        await WriteSseEventAsync("snapshot", initial, cancellationToken);
        if (initial.State != nameof(AgentState.Thinking))
        {
            return;
        }

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                using var keepaliveCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                keepaliveCts.CancelAfter(TimeSpan.FromSeconds(15));
                bool hasNext;
                try
                {
                    hasNext = await subscription.Reader.WaitToReadAsync(keepaliveCts.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    await Response.WriteAsync(": keepalive\n\n", cancellationToken);
                    await Response.Body.FlushAsync(cancellationToken);
                    continue;
                }

                if (!hasNext)
                {
                    if (conversation.StreamVersion != lastSentVersion)
                    {
                        await WriteSseEventAsync("snapshot", BuildStatusViewModel(conversation), cancellationToken);
                    }
                    break;
                }

                while (subscription.Reader.TryRead(out var ev))
                {
                    if (ev.Kind == "delta")
                    {
                        await WriteSseEventAsync("delta", new { ev.Text, ev.Reset }, cancellationToken);
                    }
                    else
                    {
                        var vm = BuildStatusViewModel(conversation);
                        if (conversation.StreamVersion != lastSentVersion)
                        {
                            lastSentVersion = conversation.StreamVersion;
                            await WriteSseEventAsync("snapshot", vm, cancellationToken);
                        }
                    }
                }

                var currentSnapshot = BuildStatusViewModel(conversation);
                if (currentSnapshot.State != nameof(AgentState.Thinking))
                {
                    if (conversation.StreamVersion != lastSentVersion)
                    {
                        await WriteSseEventAsync("snapshot", currentSnapshot, cancellationToken);
                    }
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Client disconnected.
        }
    }

    private async Task WriteSseEventAsync(string eventName, object payload, CancellationToken cancellationToken)
    {
        var json = Newtonsoft.Json.JsonConvert.SerializeObject(payload, new Newtonsoft.Json.JsonSerializerSettings
        {
            ContractResolver = new Newtonsoft.Json.Serialization.DefaultContractResolver()
        });
        await Response.WriteAsync($"event: {eventName}\ndata: {json}\n\n", cancellationToken);
        await Response.Body.FlushAsync(cancellationToken);
    }

    private AgentStatusViewModel BuildStatusViewModel(AgentConversation conversation)
    {
        var conversationId = conversation.Id;
        var messages = conversation.Messages
            .Where(m => m.Role != "system" && !m.IsMeta)
            .Select(m => new ChatMessageViewModel
            {
                Role = m.Role ?? "unknown",
                Content = m.Content,
                ToolCalls = m.ToolCalls?.Select(tc => new ToolCallViewModel
                {
                    Id = tc.Id,
                    Name = tc.Function?.Name,
                    Arguments = tc.Function?.Arguments
                }).ToList(),
                ToolCallId = m.ToolCallId,
                IsMeta = m.IsMeta
            }).ToList();

        // Annotate tool_call messages with their advice status
        var pendingAdvice = adviceService.GetPendingForConversation(conversationId);
        foreach (var msg in messages.Where(m => m.ToolCalls?.Count > 0))
        {
            if (msg.ToolCalls == null) continue;
            foreach (var tc in msg.ToolCalls)
            {
                var matchingAdvice = pendingAdvice.FirstOrDefault(a => a.ToolCallId == tc.Id);
                if (matchingAdvice != null)
                {
                    msg.AdviceId = matchingAdvice.Id;
                    msg.AdviceStatus = matchingAdvice.Status.ToString();
                }
            }
        }

        var adviceViewModels = pendingAdvice.Select(a => new AdviceViewModel
        {
            AdviceId = a.Id,
            ToolDisplayName = a.ToolDisplayName,
            ParameterDisplay = a.ParameterDisplay,
            Status = a.Status.ToString(),
            Parameters = a.DisplayParameters.Select(p => new ParameterItemViewModel
            {
                Key = p.Key,
                DisplayKey = p.DisplayKey,
                Value = p.Value
            }).ToList(),
            ResolvedName = a.ResolvedName
        }).ToList();

        return new AgentStatusViewModel
        {
            ConversationId = conversation.Id,
            State = conversation.State.ToString(),
            Messages = messages,
            PendingAdvice = adviceViewModels,
            ErrorMessage = conversation.ErrorMessage,
            StreamingText = conversation.GetStreamingTextSnapshot()
        };
    }

    [HttpGet]
    [LimitPerMin(120)]
    public async Task<IActionResult> Sessions()
    {
        var userId = userManager.GetUserId(User)!;
        var sessions = await agentService.ListSessionsAsync(userId);
        return Ok(sessions.Select(session => new
        {
            session.Id,
            session.Title,
            session.State,
            session.LastActivity,
            session.BoardId
        }));
    }

    [HttpPost]
    [LimitPerMin(60)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ApproveAdvice(Guid conversationId, Guid adviceId)
    {
        var userId = userManager.GetUserId(User)!;
        if (await agentService.GetConversationAsync(conversationId, userId) == null) return NotFound();

        agentService.ApproveAdvice(conversationId, adviceId);
        return Ok(new { success = true });
    }

    [HttpPost]
    [LimitPerMin(60)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RejectAdvice(Guid conversationId, Guid adviceId)
    {
        var userId = userManager.GetUserId(User)!;
        if (await agentService.GetConversationAsync(conversationId, userId) == null) return NotFound();

        agentService.RejectAdvice(conversationId, adviceId);
        return Ok(new { success = true });
    }

    [HttpPost]
    [LimitPerMin(60)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ApproveAll(Guid conversationId)
    {
        var userId = userManager.GetUserId(User)!;
        if (await agentService.GetConversationAsync(conversationId, userId) == null) return NotFound();

        agentService.ApproveAll(conversationId);
        return Ok(new { success = true });
    }

    [HttpPost]
    [LimitPerMin(60)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Cancel(Guid conversationId)
    {
        var userId = userManager.GetUserId(User)!;
        if (await agentService.GetConversationAsync(conversationId, userId) == null) return NotFound();

        agentService.CancelRun(conversationId);
        return Ok(new { success = true });
    }
}
