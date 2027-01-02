using System.Globalization;
using System.Text;
using Aiursoft.Canon.BackgroundJobs;
using Aiursoft.Kanban.Entities;
using Aiursoft.Kanban.Services.Access;
using Aiursoft.Kanban.Services.Agent.Subagent;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.Kanban.Services.BackgroundJobs;

/// <summary>
/// Background job that scans users every 30 minutes and generates daily plans
/// (before 4pm UTC+8) or daily summaries (after 4pm UTC+8) via LLM subagents.
///
/// Change detection: if any card in the user's boards was created after the
/// last report's GeneratedAt timestamp, the report is regenerated.
/// </summary>
public class DailyReportBackgroundJob : IBackgroundJob
{
    internal const int MaxContextChars = 10_000;
    internal const int MaxBoardsInContext = 20;
    internal const int MaxPlanIncompleteCards = 60;
    internal const int MaxPlanOverdueCards = 25;
    internal const int MaxSummaryIncompleteCards = 40;
    internal const int MaxSummaryOverdueCards = 15;
    internal const int MaxSummaryCompletedTodayCards = 30;
    internal const int MaxCardTitleLength = 120;
    internal const int MaxLabelNameLength = 80;

    private const int BoardsSectionCharBudget = 1_200;
    private const int PlanIncompleteSectionCharBudget = 5_800;
    private const int PlanOverdueSectionCharBudget = 2_300;
    private const int SummaryIncompleteSectionCharBudget = 3_800;
    private const int SummaryOverdueSectionCharBudget = 1_700;
    private const int SummaryCompletedTodaySectionCharBudget = 2_500;
    private const string ClosingContextTag = "</context>";

    private readonly TemplateDbContext _db;
    private readonly UserManager<User> _userManager;
    private readonly DailyPlanningSubagent _planningSubagent;
    private readonly DailySummarySubagent _summarySubagent;
    private readonly ILogger<DailyReportBackgroundJob> _logger;

    private const int MaxUsersPerRun = 20;
    private static readonly TimeSpan ChinaOffset = TimeSpan.FromHours(8);

    public string Name => "Daily Report Generator";

    public string Description =>
        "Every 30 minutes, scans users who need a daily plan (morning, before 4pm UTC+8) " +
        "or daily summary (afternoon, after 4pm UTC+8). Generates content via LLM subagents " +
        "with read-only Kanban tools and stores the reports. Regenerates when board activity " +
        "is detected after the last report.";

    public DailyReportBackgroundJob(
        TemplateDbContext db,
        UserManager<User> userManager,
        DailyPlanningSubagent planningSubagent,
        DailySummarySubagent summarySubagent,
        ILogger<DailyReportBackgroundJob> logger)
    {
        _db = db;
        _userManager = userManager;
        _planningSubagent = planningSubagent;
        _summarySubagent = summarySubagent;
        _logger = logger;
    }

    public async Task ExecuteAsync()
    {
        var nowUtc = DateTime.UtcNow;
        var chinaNow = nowUtc + ChinaOffset;
        var todayChina = chinaNow.Date;

        _logger.LogInformation(
            "DailyReportBackgroundJob starting: UTC={UtcNow}, China={ChinaNow}, ChinaDate={ChinaDate}",
            nowUtc.ToString("O", CultureInfo.InvariantCulture), chinaNow.ToString("O", CultureInfo.InvariantCulture), todayChina.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

        // Planning window: before 4pm UTC+8
        if (chinaNow.Hour < 16)
        {
            await ProcessGeneration(DailyReportType.Plan, todayChina);
        }

        // Summary window: after 4pm UTC+8
        if (chinaNow.Hour >= 16)
        {
            await ProcessGeneration(DailyReportType.Summary, todayChina);
        }

        _logger.LogInformation("DailyReportBackgroundJob completed.");
    }

    private async Task ProcessGeneration(DailyReportType reportType, DateTime todayChina)
    {
        var usersNeedingGeneration = await GetUsersNeedingGeneration(reportType, todayChina);

        _logger.LogInformation(
            "Found {Count} users needing {ReportType} generation for {Date}",
            usersNeedingGeneration.Count, reportType, todayChina.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

        var processed = 0;
        foreach (var userId in usersNeedingGeneration)
        {
            if (processed >= MaxUsersPerRun) break;

            try
            {
                if (await GenerateAndSaveReport(userId, reportType, todayChina))
                {
                    processed++;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Failed to generate {ReportType} for user {UserId}", reportType, userId);
            }
        }

        _logger.LogInformation(
            "Processed {Count} {ReportType} generation(s)", processed, reportType);
    }

    /// <summary>
    /// Finds users who need a report generated for a given type and date.
    /// A user needs generation if:
    /// 1. No report exists for that type + date, OR
    /// 2. Cards were created after the report's GeneratedAt timestamp.
    /// </summary>
    private async Task<List<string>> GetUsersNeedingGeneration(
        DailyReportType reportType, DateTime todayChina)
    {
        // Collect all users who have any stake in the Kanban system:
        // board owners, card assignees, direct share recipients, and role-based share recipients.
        var userIds = new HashSet<string>();

        // 1. Board owners
        var ownerIds = await _db.KanbanBoards
            .Where(b => b.UserId != null)
            .Select(b => b.UserId!)
            .ToListAsync();
        foreach (var id in ownerIds) userIds.Add(id);

        // 2. Card assignees
        var assigneeIds = await _db.KanbanCards
            .Where(c => c.AssignedUserId != null)
            .Select(c => c.AssignedUserId!)
            .Distinct()
            .ToListAsync();
        foreach (var id in assigneeIds) userIds.Add(id);

        // 3. Direct share recipients
        var sharedUserIds = await _db.BoardShares
            .Where(s => s.SharedWithUserId != null)
            .Select(s => s.SharedWithUserId!)
            .ToListAsync();
        foreach (var id in sharedUserIds) userIds.Add(id);

        // 4. Role-based share recipients
        var sharedRoleIds = await _db.BoardShares
            .Where(s => s.SharedWithRoleId != null)
            .Select(s => s.SharedWithRoleId!)
            .Distinct()
            .ToListAsync();

        if (sharedRoleIds.Count > 0)
        {
            var roleUserIds = await _db.UserRoles
                .Where(ur => sharedRoleIds.Contains(ur.RoleId))
                .Select(ur => ur.UserId)
                .Distinct()
                .ToListAsync();
            foreach (var id in roleUserIds) userIds.Add(id);
        }

        // 5. Check existing reports and change detection for each candidate

        // Pre-fetch users who opted in to daily reports (default true, users may opt out)
        var optedInUserIds = await _db.Users
            .Where(u => userIds.Contains(u.Id) && u.EnableDailyReport)
            .Select(u => u.Id)
            .ToListAsync();
        var optedInSet = new HashSet<string>(optedInUserIds);

        var needingGeneration = new List<string>();

        foreach (var userId in userIds)
        {
            if (!optedInSet.Contains(userId)) continue;

            var existingReport = await _db.DailyReports
                .Where(r => r.UserId == userId
                         && r.Date == todayChina
                         && r.ReportType == reportType)
                .FirstOrDefaultAsync();

            if (existingReport == null)
            {
                // No report for today yet — always generate
                needingGeneration.Add(userId);
                continue;
            }

            // Check if any cards were created after the report was generated
            // across ALL boards accessible to this user (owned + shared).
            var ownedBoardIds = await _db.KanbanBoards
                .Where(b => b.UserId == userId)
                .Select(b => b.Id)
                .ToListAsync();

            var sharedBoardIds = await _db.BoardShares
                .Where(s => s.SharedWithUserId == userId)
                .Select(s => s.BoardId)
                .ToListAsync();

            var allBoardIds = ownedBoardIds
                .Concat(sharedBoardIds)
                .Distinct()
                .ToList();

            if (allBoardIds.Count == 0) continue;

            var columnIds = await _db.KanbanColumns
                .Where(c => allBoardIds.Contains(c.BoardId))
                .Select(c => c.Id)
                .ToListAsync();

            var hasNewerCards = await _db.KanbanCards
                .AnyAsync(c => columnIds.Contains(c.ColumnId)
                            && c.CreationTime > existingReport.GeneratedAt);

            if (hasNewerCards)
            {
                needingGeneration.Add(userId);
            }
        }

        return needingGeneration;
    }

    /// <summary>
    /// Builds a bounded context block with cards assigned to the user, sorted by priority.
    /// Injected into the subagent prompt so it doesn't need to spend iterations on
    /// tool calls to discover basic card data, while staying within model context limits.
    /// </summary>
    internal static Task<string> BuildCardContextAsync(
        TemplateDbContext db, UserManager<User> userManager, string userId, DailyReportType reportType) =>
        BuildCardContextWithBudgetAsync(db, userManager, userId, reportType, contextScale: 1.0, maxContextChars: MaxContextChars);

    internal static async Task<string> BuildCardContextWithBudgetAsync(
        TemplateDbContext db,
        UserManager<User> userManager,
        string userId,
        DailyReportType reportType,
        double contextScale,
        int maxContextChars)
    {
        var scale = Math.Clamp(contextScale, 0.25, 1.0);
        var effectiveMaxChars = Math.Clamp(maxContextChars, ReportGenerationRetryHelper.MinContextChars, MaxContextChars);
        var budgetRatio = Math.Min(scale, (double)effectiveMaxChars / MaxContextChars);

        var maxBoards = ReportGenerationRetryHelper.ScaleLimit(MaxBoardsInContext, scale, 3);
        var maxTitleLen = ReportGenerationRetryHelper.ScaleLimit(MaxCardTitleLength, scale, 32);
        var maxLabelLen = ReportGenerationRetryHelper.ScaleLimit(MaxLabelNameLength, scale, 24);
        var boardsBudget = ReportGenerationRetryHelper.ScaleLimit(BoardsSectionCharBudget, budgetRatio, 180);

        var sb = new StringBuilder();
        sb.AppendLine("<context>");
        sb.AppendLine("The following is the current state of the user's Kanban boards and assigned cards.");
        sb.AppendLine("Use this data directly — you do NOT need to call tools (GetMyTasks, GetUserBoards,");
        sb.AppendLine("GetOverdueCards, GetCardsByPriority, etc.) to discover this basic information.");
        sb.AppendLine("Skip directly to analyzing and producing the report.");
        sb.AppendLine();

        // ── User's boards (owned + shared) with ≥1 card assigned to this user ──
        var user = await userManager.FindByIdAsync(userId);
        var userRoleIds = user != null
            ? (await userManager.GetRolesAsync(user))
                .Select(rn => db.Roles.FirstOrDefault(r => r.Name == rn)?.Id)
                .Where(id => id != null)
                .Select(id => id!)
                .ToList()
            : [];

        var ownedBoardIds = await db.KanbanBoards
            .Where(b => b.UserId == userId)
            .Select(b => b.Id)
            .ToListAsync();

        var sharedBoardIds = await db.BoardShares
            .Where(s => s.SharedWithUserId == userId ||
                        (s.SharedWithRoleId != null && userRoleIds.Contains(s.SharedWithRoleId)))
            .Select(s => s.BoardId)
            .Distinct()
            .ToListAsync();

        var allAccessibleBoardIds = ownedBoardIds
            .Concat(sharedBoardIds)
            .Distinct()
            .ToList();

        // Only include boards that have at least 1 incomplete card assigned to this user
        var relevantBoards = await db.KanbanBoards
            .Where(b => allAccessibleBoardIds.Contains(b.Id)
                && db.KanbanCards.Any(c => c.Column.BoardId == b.Id
                    && c.AssignedUserId == userId
                    && c.Column.ColumnStatus != ColumnStatus.Completed))
            .Select(b => new { b.Id, b.Name })
            .ToListAsync();

        if (relevantBoards.Count > 0)
        {
            var boardEntries = new List<(int Id, string Name, int AssignedCount)>(relevantBoards.Count);
            foreach (var board in relevantBoards)
            {
                var assignedToYou = await db.KanbanCards
                    .CountAsync(c => c.Column.BoardId == board.Id
                        && c.AssignedUserId == userId
                        && c.Column.ColumnStatus != ColumnStatus.Completed);
                boardEntries.Add((board.Id, board.Name, assignedToYou));
            }

            boardEntries.Sort((a, b) => b.AssignedCount.CompareTo(a.AssignedCount));

            AppendBoundedLines(
                sb,
                header: string.Create(CultureInfo.InvariantCulture, $"## Your Boards ({boardEntries.Count} with cards assigned to you)"),
                items: boardEntries,
                maxItems: maxBoards,
                sectionCharBudget: boardsBudget,
                maxTotalChars: effectiveMaxChars,
                formatLine: entry => string.Create(
                    CultureInfo.InvariantCulture,
                    $"- **{SanitizeSingleLine(entry.Name, maxLabelLen)}** (ID: {entry.Id}): {entry.AssignedCount} card(s) assigned to you"),
                formatOmissionLine: omitted => string.Create(
                    CultureInfo.InvariantCulture,
                    $"- ... and {omitted} more board(s) omitted to fit context budget."));
        }

        var readableBoardIds = await KanbanAccessService.GetReadableBoardIdsAsync(db, userId);

        // ── Incomplete cards assigned to user, sorted by priority then due date ──
        var now = DateTime.UtcNow;
        var incompleteCards = await db.KanbanCards
            .Include(c => c.Column).ThenInclude(col => col.Board)
            .Include(c => c.Category)
            .Where(c => c.AssignedUserId == userId
                && readableBoardIds.Contains(c.Column.BoardId)
                && c.Column.ColumnStatus != ColumnStatus.Completed)
            .OrderBy(c => c.Priority)
            .ThenBy(c => c.DueDate == null ? 1 : 0)
            .ThenBy(c => c.DueDate)
            .ThenBy(c => c.Title)
            .ToListAsync();

        var isSummary = reportType == DailyReportType.Summary;
        var maxIncomplete = ReportGenerationRetryHelper.ScaleLimit(
            isSummary ? MaxSummaryIncompleteCards : MaxPlanIncompleteCards, scale, 3);
        var incompleteBudget = ReportGenerationRetryHelper.ScaleLimit(
            isSummary ? SummaryIncompleteSectionCharBudget : PlanIncompleteSectionCharBudget, budgetRatio, 350);

        AppendBoundedLines(
            sb,
            header: incompleteCards.Count > 0
                ? string.Create(CultureInfo.InvariantCulture, $"## Incomplete Cards Assigned to You ({incompleteCards.Count} total, sorted by priority)")
                : "## Incomplete Cards Assigned to You",
            items: incompleteCards,
            maxItems: maxIncomplete,
            sectionCharBudget: incompleteBudget,
            maxTotalChars: effectiveMaxChars,
            formatLine: card =>
            {
                var dueStr = card.DueDate.HasValue
                    ? string.Create(CultureInfo.InvariantCulture, $" (Due: {card.DueDate:yyyy-MM-dd})")
                    : "";
                var overdue = card.DueDate.HasValue && card.DueDate.Value < now.Date
                    ? " ⚠️ OVERDUE"
                    : "";
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"- [Card #{card.Id}] [P{card.Priority}] \"{SanitizeSingleLine(card.Title, maxTitleLen)}\" in **{SanitizeSingleLine(card.Column.Name, maxLabelLen)}** on board **{SanitizeSingleLine(card.Column.Board.Name, maxLabelLen)}** (Category: {SanitizeSingleLine(card.Category.Name, maxLabelLen)}, ID: {card.CategoryId}){dueStr}{overdue}");
            },
            formatOmissionLine: omitted => string.Create(
                CultureInfo.InvariantCulture,
                $"- ... and {omitted} more incomplete card(s) omitted to fit context budget."),
            emptyLine: "(none)");

        // ── Overdue highlights ──
        var overdueCards = incompleteCards
            .Where(c => c.DueDate.HasValue && c.DueDate.Value < now.Date)
            .ToList();

        if (overdueCards.Count > 0)
        {
            var maxOverdue = ReportGenerationRetryHelper.ScaleLimit(
                isSummary ? MaxSummaryOverdueCards : MaxPlanOverdueCards, scale, 2);
            var overdueBudget = ReportGenerationRetryHelper.ScaleLimit(
                isSummary ? SummaryOverdueSectionCharBudget : PlanOverdueSectionCharBudget, budgetRatio, 250);

            AppendBoundedLines(
                sb,
                header: string.Create(CultureInfo.InvariantCulture, $"## ⚠️ Overdue Cards ({overdueCards.Count} total, past due date, needs immediate attention)"),
                items: overdueCards,
                maxItems: maxOverdue,
                sectionCharBudget: overdueBudget,
                maxTotalChars: effectiveMaxChars,
                formatLine: card =>
                {
                    var daysOverdue = (now.Date - card.DueDate!.Value.Date).Days;
                    return string.Create(
                        CultureInfo.InvariantCulture,
                        $"- [Card #{card.Id}] [P{card.Priority}] \"{SanitizeSingleLine(card.Title, maxTitleLen)}\" on board **{SanitizeSingleLine(card.Column.Board.Name, maxLabelLen)}** (Category: {SanitizeSingleLine(card.Category.Name, maxLabelLen)}, ID: {card.CategoryId}) — Due {card.DueDate:yyyy-MM-dd} ({daysOverdue} day(s) overdue!)");
                },
                formatOmissionLine: omitted => string.Create(
                    CultureInfo.InvariantCulture,
                    $"- ... and {omitted} more overdue card(s) omitted to fit context budget."));
        }

        // ── Summary: recently completed cards ──
        if (isSummary)
        {
            var todayStart = now.Date;
            var completedToday = await db.KanbanCards
                .Include(c => c.Column).ThenInclude(col => col.Board)
                .Include(c => c.Category)
                .Where(c => c.AssignedUserId == userId
                    && readableBoardIds.Contains(c.Column.BoardId)
                    && c.Column.ColumnStatus == ColumnStatus.Completed
                    && c.ActualEndTime >= todayStart)
                .OrderByDescending(c => c.ActualEndTime)
                .ToListAsync();

            var maxCompletedToday = ReportGenerationRetryHelper.ScaleLimit(
                MaxSummaryCompletedTodayCards, scale, 2);
            var completedTodayBudget = ReportGenerationRetryHelper.ScaleLimit(
                SummaryCompletedTodaySectionCharBudget, budgetRatio, 250);

            AppendBoundedLines(
                sb,
                header: completedToday.Count > 0
                    ? string.Create(CultureInfo.InvariantCulture, $"## Completed Today ({completedToday.Count} total)")
                    : "## Completed Today",
                items: completedToday,
                maxItems: maxCompletedToday,
                sectionCharBudget: completedTodayBudget,
                maxTotalChars: effectiveMaxChars,
                formatLine: card => string.Create(
                    CultureInfo.InvariantCulture,
                    $"- [Card #{card.Id}] [P{card.Priority}] \"{SanitizeSingleLine(card.Title, maxTitleLen)}\" in **{SanitizeSingleLine(card.Column.Name, maxLabelLen)}** on board **{SanitizeSingleLine(card.Column.Board.Name, maxLabelLen)}** (Category: {SanitizeSingleLine(card.Category.Name, maxLabelLen)}, ID: {card.CategoryId})"),
                formatOmissionLine: omitted => string.Create(
                    CultureInfo.InvariantCulture,
                    $"- ... and {omitted} more completed card(s) omitted to fit context budget."),
                emptyLine: "(none)");
        }

        sb.AppendLine(ClosingContextTag);
        return sb.ToString();
    }

    internal static string BuildPrompt(
        string cardContext,
        DailyReportType reportType,
        DateTime chinaNow,
        string language) => reportType == DailyReportType.Plan
        ? cardContext +
          string.Create(
              CultureInfo.InvariantCulture,
              $"\nGenerate a daily plan for {chinaNow:yyyy-MM-dd HH:mm} (UTC+8). Analyze the user's boards and tasks above, then produce a structured plan essay in {language}.")
        : cardContext +
          string.Create(
              CultureInfo.InvariantCulture,
              $"\nGenerate a daily summary for {chinaNow:yyyy-MM-dd HH:mm} (UTC+8). Review the data above to understand what the user completed and what remains, then produce a structured summary essay in {language}.");

    internal async Task<bool> GenerateAndSaveReport(
        string userId, DailyReportType reportType, DateTime todayChina)
    {
        var subagent = reportType == DailyReportType.Plan
            ? (ISubagent)_planningSubagent
            : _summarySubagent;

        var user = await _userManager.FindByIdAsync(userId);
        var language = GetLanguageName(user?.DailyReportLanguage ?? "en");

        var chinaNow = DateTime.UtcNow + ChinaOffset;

        _logger.LogInformation(
            "Calling subagent {SubagentName} for user {UserId}",
            subagent.Name, userId);

        SubagentExecutionResult result;
        try
        {
            result = await ReportGenerationRetryHelper.ExecuteWithContextShrinkAsync(
                subagent,
                userId,
                MaxContextChars,
                (scale, maxChars) => BuildCardContextWithBudgetAsync(_db, _userManager, userId, reportType, scale, maxChars),
                context => BuildPrompt(context, reportType, chinaNow, language),
                _logger);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Subagent {SubagentName} threw an exception for user {UserId}; skipping report save",
                subagent.Name, userId);
            return false;
        }

        if (!result.Succeeded || string.IsNullOrWhiteSpace(result.Output))
        {
            _logger.LogWarning(
                "Skipping saving {ReportType} for user {UserId} because subagent {SubagentName} failed: {Error}",
                reportType, userId, subagent.Name, result.ErrorMessage ?? "Empty output.");
            return false;
        }

        // Upsert: remove existing report for this user + date + type, then insert new one.
        var existing = await _db.DailyReports
            .Where(r => r.UserId == userId
                     && r.Date == todayChina
                     && r.ReportType == reportType)
            .ToListAsync();

        if (existing.Count > 0)
        {
            _db.DailyReports.RemoveRange(existing);
        }

        var report = new DailyReport
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            ReportType = reportType,
            Content = result.Output,
            Date = todayChina,
            GeneratedAt = DateTime.UtcNow
        };

        _db.DailyReports.Add(report);
        await _db.SaveChangesAsync();

        _logger.LogInformation(
            "Saved {ReportType} for user {UserId}, content length={Length} chars",
            reportType, userId, result.Output.Length);
        return true;
    }

    internal static void AppendBoundedLines<T>(
        StringBuilder sb,
        string header,
        IReadOnlyList<T> items,
        int maxItems,
        int sectionCharBudget,
        int maxTotalChars,
        Func<T, string> formatLine,
        Func<int, string> formatOmissionLine,
        string? emptyLine = null)
    {
        var newlineLen = Environment.NewLine.Length;
        var closingReserve = ClosingContextTag.Length + newlineLen;
        var availableTotal = maxTotalChars - closingReserve - sb.Length;
        if (availableTotal < header.Length + newlineLen)
        {
            return;
        }

        var effectiveBudget = Math.Min(sectionCharBudget, availableTotal);
        var sectionStart = sb.Length;
        sb.AppendLine(header);

        if (items.Count == 0)
        {
            if (emptyLine != null && sb.Length - sectionStart + emptyLine.Length + newlineLen <= effectiveBudget)
            {
                sb.AppendLine(emptyLine);
            }

            if (sb.Length - sectionStart + newlineLen <= effectiveBudget)
            {
                sb.AppendLine();
            }

            return;
        }

        var included = 0;
        var limit = Math.Min(items.Count, maxItems);
        for (var i = 0; i < limit; i++)
        {
            var line = formatLine(items[i]);
            var remainingAfterThis = items.Count - (i + 1);
            var omissionReserve = remainingAfterThis > 0
                ? formatOmissionLine(remainingAfterThis).Length + newlineLen
                : 0;
            var needed = line.Length + newlineLen + omissionReserve + newlineLen;

            if (sb.Length - sectionStart + needed > effectiveBudget)
            {
                break;
            }

            sb.AppendLine(line);
            included++;
        }

        var omitted = items.Count - included;
        if (omitted > 0)
        {
            var omissionLine = formatOmissionLine(omitted);
            if (sb.Length - sectionStart + omissionLine.Length + newlineLen <= effectiveBudget)
            {
                sb.AppendLine(omissionLine);
            }
        }

        if (sb.Length - sectionStart + newlineLen <= effectiveBudget)
        {
            sb.AppendLine();
        }
    }

    internal static string SanitizeSingleLine(string? value, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var normalized = value.Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Trim();
        return normalized.Length <= maxLen ? normalized : normalized[..maxLen] + "…";
    }

    /// <summary>
    /// Maps a DailyReportLanguage code to a human-readable language name for LLM prompts.
    /// </summary>
    internal static string GetLanguageName(string code) => code switch
    {
        "zh" => "Chinese (中文)",
        "ja" => "Japanese (日本語)",
        "ko" => "Korean (한국어)",
        "hr" => "Croatian (Hrvatski)",
        _ => "English"
    };
}
