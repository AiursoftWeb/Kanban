using System.Diagnostics.CodeAnalysis;
using Aiursoft.Kanban.Authorization;
using Aiursoft.Kanban.Entities;
using Aiursoft.Kanban.Models.DailyReportViewModels;
using Aiursoft.Kanban.Services;
using Aiursoft.Kanban.Services.Agent.Subagent;
using Aiursoft.Kanban.Services.BackgroundJobs;
using Aiursoft.UiStack.Navigation;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.Kanban.Controllers;

[Authorize]
[LimitPerMin]
[ExcludeFromCodeCoverage]
public class DailyReportController : Controller
{
    private readonly TemplateDbContext _db;
    private readonly DailyPlanningSubagent _planningSubagent;
    private readonly DailySummarySubagent _summarySubagent;
    private readonly UserManager<User> _userManager;
    private readonly IAuthorizationService _authorizationService;
    private readonly ILogger<DailyReportController> _logger;

    private const int PageSize = 10;
    private const int MaxDisplayItems = 100;
    private static readonly TimeSpan ChinaOffset = TimeSpan.FromHours(8);

    public DailyReportController(
        TemplateDbContext db,
        DailyPlanningSubagent planningSubagent,
        DailySummarySubagent summarySubagent,
        UserManager<User> userManager,
        IAuthorizationService authorizationService,
        ILogger<DailyReportController> logger)
    {
        _db = db;
        _planningSubagent = planningSubagent;
        _summarySubagent = summarySubagent;
        _userManager = userManager;
        _authorizationService = authorizationService;
        _logger = logger;
    }

    [RenderInNavBar(
        NavGroupName = "Features",
        NavGroupOrder = 2,
        CascadedLinksGroupName = "My Tasks",
        CascadedLinksIcon = "sparkles",
        CascadedLinksOrder = 3,
        LinkText = "Daily Assistant",
        LinkOrder = 3)]
    public async Task<IActionResult> Index(int page = 1)
    {
        var userId = _userManager.GetUserId(User)!;
        var todayChina = (DateTime.UtcNow + ChinaOffset).Date;
        var chinaNow = DateTime.UtcNow + ChinaOffset;

        var query = _db.DailyReports
            .Where(r => r.UserId == userId)
            .OrderByDescending(r => r.Date)
            .ThenBy(r => r.ReportType);

        var totalCount = await query.CountAsync();
        var clampedTotal = Math.Min(totalCount, MaxDisplayItems);
        var totalPages = (int)Math.Ceiling((double)clampedTotal / PageSize);
        page = Math.Clamp(page, 1, Math.Max(1, totalPages));

        var reports = await query
            .Skip((page - 1) * PageSize)
            .Take(PageSize)
            .Select(r => new DailyReportItemViewModel
            {
                Id = r.Id,
                ReportType = r.ReportType,
                Content = r.Content,
                Date = r.Date,
                GeneratedAt = r.GeneratedAt
            })
            .ToListAsync();

        var todayPlan = reports.FirstOrDefault(r =>
            r.Date.Date == todayChina && r.ReportType == DailyReportType.Plan);
        var todaySummary = reports.FirstOrDefault(r =>
            r.Date.Date == todayChina && r.ReportType == DailyReportType.Summary);

        return this.StackView(new DailyReportIndexViewModel
        {
            Reports = reports,
            TodayPlan = todayPlan,
            TodaySummary = todaySummary,
            CurrentPage = page,
            TotalPages = totalPages,
            CanPlan = chinaNow.Hour < 16 && await HasAccessibleBoardsAsync(userId),
            CanSummarize = chinaNow.Hour >= 16 && await HasAccessibleBoardsAsync(userId)
        });
    }

    public async Task<IActionResult> Details(Guid id)
    {
        var userId = _userManager.GetUserId(User)!;
        var report = await _db.DailyReports.FindAsync(id);

        if (report == null) return NotFound();
        if (report.UserId != userId)
        {
            var authResult = await _authorizationService.AuthorizeAsync(
                User, AppPermissionNames.CanManageAnyDailyReport);
            if (!authResult.Succeeded) return Forbid();
        }

        return this.StackView(new DailyReportDetailsViewModel
        {
            Report = report
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Regenerate(string type)
    {
        var userId = _userManager.GetUserId(User)!;
        var todayChina = (DateTime.UtcNow + ChinaOffset).Date;
        var chinaNow = DateTime.UtcNow + ChinaOffset;

        DailyReportType reportType;
        if (type == "plan" && chinaNow.Hour < 16)
        {
            reportType = DailyReportType.Plan;
        }
        else if (type == "summary" && chinaNow.Hour >= 16)
        {
            reportType = DailyReportType.Summary;
        }
        else
        {
            return RedirectToAction(nameof(Index));
        }

        if (!await HasAccessibleBoardsAsync(userId))
        {
            return RedirectToAction(nameof(Index));
        }

        var subagent = reportType == DailyReportType.Plan
            ? (ISubagent)_planningSubagent
            : _summarySubagent;

        var user = await _userManager.FindByIdAsync(userId);
        var language = DailyReportBackgroundJob.GetLanguageName(user?.DailyReportLanguage ?? "en");

        SubagentExecutionResult result;
        try
        {
            result = await ReportGenerationRetryHelper.ExecuteWithContextShrinkAsync(
                subagent,
                userId,
                DailyReportBackgroundJob.MaxContextChars,
                (scale, maxChars) => DailyReportBackgroundJob.BuildCardContextWithBudgetAsync(_db, _userManager, userId, reportType, scale, maxChars),
                context => DailyReportBackgroundJob.BuildPrompt(context, reportType, chinaNow, language),
                _logger);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Failed to regenerate {ReportType} for user {UserId}; keeping existing report intact",
                reportType, userId);
            return RedirectToAction(nameof(Index));
        }

        if (!result.Succeeded || string.IsNullOrWhiteSpace(result.Output))
        {
            _logger.LogWarning(
                "Skipping saving regenerated {ReportType} for user {UserId} because subagent {SubagentName} failed: {Error}",
                reportType, userId, subagent.Name, result.ErrorMessage ?? "Empty output.");
            return RedirectToAction(nameof(Index));
        }

        // Remove existing report for today only after the new one succeeded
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

        return RedirectToAction(nameof(Index));
    }

    private async Task<bool> HasAccessibleBoardsAsync(string userId)
    {
        var owned = await _db.KanbanBoards
            .AnyAsync(b => b.UserId == userId);

        if (owned) return true;

        var shared = await _db.BoardShares
            .AnyAsync(s => s.SharedWithUserId == userId);

        return shared;
    }
}
