using System.Security.Cryptography;
using System.Text;
using Aiursoft.Kanban.Entities;
using Aiursoft.Kanban.Models.ApiKeysViewModels;
using Aiursoft.Kanban.Services;
using Aiursoft.Kanban.Services.Authentication;
using Aiursoft.UiStack.Navigation;
using EFCoreSecondLevelCacheInterceptor;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace Aiursoft.Kanban.Controllers;

[Authorize]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public class ApiKeysController(
    TemplateDbContext db,
    UserManager<User> userManager,
    IStringLocalizer<ApiKeysController> localizer) : Controller
{
    [RenderInNavBar(
        NavGroupName = "Settings", NavGroupOrder = 9998,
        CascadedLinksGroupName = "Personal", CascadedLinksIcon = "user", CascadedLinksOrder = 1,
        LinkText = "API Keys", LinkOrder = 2)]
    [HttpGet]
    public async Task<IActionResult> Index()
    {
        var userId = userManager.GetUserId(User)!;
        var keys = await db.PersonalApiKeys
            .AsNoTracking()
            .NotCacheable()
            .Where(k => k.UserId == userId)
            .OrderByDescending(k => k.CreatedAt)
            .ToListAsync();

        return this.StackView(new IndexViewModel
        {
            ApiKeys = keys
        });
    }

    [HttpGet]
    public async Task<IActionResult> Usage(int id)
    {
        var key = await FindKeyAsync(id);
        if (key == null)
        {
            return NotFound();
        }

        return this.StackView(new UsageViewModel
        {
            Key = key,
            RawKey = TempData[$"NewApiKey:{id}"] as string,
            BaseUrl = $"{Request.Scheme}://{Request.Host}"
        });
    }

    [HttpGet]
    public IActionResult Create() => this.StackView(new CreateViewModel());

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(CreateViewModel model)
    {
        if (!ModelState.IsValid)
        {
            return this.StackView(model);
        }

        var now = DateTime.UtcNow;
        var rawKey = ApiKeyAuthenticationHandler.TokenPrefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var apiKey = new PersonalApiKey
        {
            Name = model.Name.Trim(),
            KeyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawKey))),
            Prefix = rawKey[..15],
            UserId = userManager.GetUserId(User)!,
            CreatedAt = now,
            ExpirationTime = now.AddDays(model.ExpirationDays)
        };
        db.PersonalApiKeys.Add(apiKey);
        await db.SaveChangesAsync();

        TempData[$"NewApiKey:{apiKey.Id}"] = rawKey;
        return RedirectToAction(nameof(Usage), new { id = apiKey.Id });
    }

    [HttpGet]
    public async Task<IActionResult> Edit(int id)
    {
        var key = await FindKeyAsync(id);
        if (key == null)
        {
            return NotFound();
        }

        return this.StackView(new EditViewModel
        {
            Id = key.Id,
            Prefix = key.Prefix,
            CreatedAt = key.CreatedAt,
            LastUsedAt = key.LastUsedAt,
            TotalUses = key.TotalUses,
            Name = key.Name,
            ExpirationTime = key.ExpirationTime
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(int id, EditViewModel model)
    {
        var key = await FindKeyAsync(id);
        if (key == null)
        {
            return NotFound();
        }

        DateTime utcExpiration = default;
        if (model.ExpirationTime.HasValue)
        {
            utcExpiration = model.ExpirationTime.Value.Kind switch
            {
                DateTimeKind.Utc => model.ExpirationTime.Value,
                DateTimeKind.Local => model.ExpirationTime.Value.ToUniversalTime(),
                _ => DateTime.SpecifyKind(model.ExpirationTime.Value, DateTimeKind.Utc)
            };

            if (utcExpiration > DateTime.UtcNow.AddDays(CreateViewModel.MaxExpirationDays).AddMinutes(5))
            {
                ModelState.AddModelError(nameof(model.ExpirationTime),
                    localizer["Expiration cannot be more than 100 years from now."]);
            }
        }

        if (!ModelState.IsValid)
        {
            model.Id = key.Id;
            model.Prefix = key.Prefix;
            model.CreatedAt = key.CreatedAt;
            model.LastUsedAt = key.LastUsedAt;
            model.TotalUses = key.TotalUses;
            return this.StackView(model);
        }

        key.Name = model.Name.Trim();
        key.ExpirationTime = utcExpiration;
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            return NotFound();
        }

        TempData["SuccessMessage"] = "API key updated.";
        return RedirectToAction(nameof(Index));
    }

    [HttpGet]
    public async Task<IActionResult> Delete(int id)
    {
        var key = await FindKeyAsync(id);
        if (key == null)
        {
            return NotFound();
        }

        return this.StackView(new DeleteViewModel
        {
            Key = key
        });
    }

    [HttpPost, ActionName(nameof(Delete))]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteConfirmed(int id)
    {
        var key = await FindKeyAsync(id);
        if (key == null)
        {
            return NotFound();
        }

        db.PersonalApiKeys.Remove(key);
        await db.SaveChangesAsync();
        TempData["SuccessMessage"] = "API key revoked.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> Revoke(int id) => DeleteConfirmed(id);

    private Task<PersonalApiKey?> FindKeyAsync(int id) =>
        db.PersonalApiKeys.NotCacheable().SingleOrDefaultAsync(k => k.Id == id && k.UserId == userManager.GetUserId(User));
}
