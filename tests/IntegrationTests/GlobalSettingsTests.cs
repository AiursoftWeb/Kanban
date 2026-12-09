using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Aiursoft.DbTools;
using Aiursoft.Kanban.Configuration;
using Aiursoft.Kanban.Entities;
using Aiursoft.Kanban.Services;
using Aiursoft.Kanban.Services.Agent;
using Aiursoft.Kanban.Services.FileStorage;
using Microsoft.EntityFrameworkCore;
using static Aiursoft.WebTools.Extends;

namespace Aiursoft.Kanban.Tests.IntegrationTests;

[TestClass]
public class GlobalSettingsTests : TestBase
{
    [TestMethod]
    [DataRow("en-US")]
    [DataRow("de-DE")]
    [DataRow("tr-TR")]
    public async Task NumericSettingsKeepInvariantValuesAcrossCultures(string cultureName)
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);
            using var scope = Server!.Services.CreateScope();
            var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
            await settings.UpdateSettingAsync(SettingsMap.DummyNumber, "123.45");

            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var stored = await db.GlobalSettings.AsNoTracking()
                .SingleAsync(setting => setting.Key == SettingsMap.DummyNumber);
            Assert.AreEqual("123.45", stored.Value);

            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            Assert.AreEqual("123.45", await settings.GetSettingValueAsync(SettingsMap.DummyNumber));
            await LoginAsAdmin();
            var html = await Http.GetStringAsync("/GlobalSettings/Index");
            Assert.Contains("type=\"number\" step=\"any\" name=\"Value\" value=\"123.45\"", html);

            await settings.UpdateSettingAsync(SettingsMap.DummyNumber, "123");
            Assert.AreEqual(123, await settings.GetIntSettingAsync(SettingsMap.DummyNumber));
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [TestMethod]
    [DataRow("123,45")]
    [DataRow("1,234")]
    [DataRow("NaN")]
    [DataRow("Infinity")]
    [DataRow("-Infinity")]
    [DataRow("1e309")]
    public async Task InvalidNumericSettingsDoNotReplaceStoredValues(string value)
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            using var scope = Server!.Services.CreateScope();
            var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
            await settings.UpdateSettingAsync(SettingsMap.DummyNumber, "12.5");
            foreach (var cultureName in new[] { "en-US", "de-DE" })
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                    settings.UpdateSettingAsync(SettingsMap.DummyNumber, value));
                Assert.AreEqual("12.5", await settings.GetSettingValueAsync(SettingsMap.DummyNumber));
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [TestMethod]
    public async Task SecretSettingsPreserveLegacyValuesAndHideSavedSecrets()
    {
        const string secretKey = "IntegrationTest_Secret";
        const string textKey = "IntegrationTest_LegacyText";
        const string legacySecret = "legacy-test-secret-value";
        const string legacyText = "protected:v1:literal-text-value";
        var secretDefinition = new Models.GlobalSettingDefinition
        {
            Key = secretKey, Name = "Test secret", Description = "Test only", DefaultValue = "",
            Type = Models.SettingType.Secret
        };
        var textDefinition = new Models.GlobalSettingDefinition
        {
            Key = textKey, Name = "Test text", Description = "Test only", DefaultValue = "",
            Type = Models.SettingType.Text
        };
        SettingsMap.Definitions.Add(secretDefinition);
        SettingsMap.Definitions.Add(textDefinition);
        using var scope = Server!.Services.CreateScope();
        var configuration = scope.ServiceProvider.GetRequiredService<IConfiguration>();
        var cache = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>();
        try
        {
            var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            db.GlobalSettings.Add(new GlobalSetting { Key = secretKey, Value = legacySecret });
            db.GlobalSettings.Add(new GlobalSetting { Key = textKey, Value = legacyText });
            await db.SaveChangesAsync();
            Assert.AreEqual(legacySecret, await settings.GetSettingValueAsync(secretKey));
            Assert.AreEqual(legacyText, await settings.GetSettingValueAsync(textKey));
            await settings.SeedSettingsAsync();
            Assert.AreEqual(legacySecret, (await db.GlobalSettings.AsNoTracking().SingleAsync(s => s.Key == secretKey)).Value);
            Assert.AreEqual(legacyText, (await db.GlobalSettings.AsNoTracking().SingleAsync(s => s.Key == textKey)).Value);
            await settings.UpdateSettingAsync(textKey, legacyText);
            Assert.AreEqual(legacyText, (await db.GlobalSettings.AsNoTracking().SingleAsync(s => s.Key == textKey)).Value);
            await LoginAsAdmin();
            Assert.DoesNotContain(legacySecret, await Http.GetStringAsync("/GlobalSettings/Index"));
            await settings.UpdateSettingAsync(secretKey, "replacement-test-secret");
            var storedValue = (await db.GlobalSettings.AsNoTracking().SingleAsync(s => s.Key == secretKey)).Value!;
            Assert.StartsWith("protected:v1:", storedValue);
            Assert.DoesNotContain("replacement-test-secret", storedValue);
            Assert.AreEqual("replacement-test-secret", await settings.GetSettingValueAsync(secretKey));
            var html = await Http.GetStringAsync("/GlobalSettings/Index");
            Assert.Contains(secretKey, html);
            Assert.DoesNotContain("replacement-test-secret", html);
            Assert.DoesNotContain(storedValue, html);
            configuration[$"GlobalSettings:{secretKey}"] = "override-test-secret";
            cache.Remove($"global-setting-{secretKey}");
            Assert.AreEqual("override-test-secret", await settings.GetSettingValueAsync(secretKey));
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => settings.UpdateSettingAsync(secretKey, "replacement"));
            Assert.DoesNotContain("override-test-secret", await Http.GetStringAsync("/GlobalSettings/Index"));
            configuration[$"GlobalSettings:{secretKey}"] = null;
            cache.Remove($"global-setting-{secretKey}");
            await settings.UpdateSettingAsync(secretKey, "");
            Assert.AreEqual("", await settings.GetSettingValueAsync(secretKey));
        }
        finally
        {
            configuration[$"GlobalSettings:{secretKey}"] = null;
            cache.Remove($"global-setting-{secretKey}");
            cache.Remove($"global-setting-{textKey}");
            SettingsMap.Definitions.Remove(secretDefinition);
            SettingsMap.Definitions.Remove(textDefinition);
        }
    }

    [TestMethod]
    public void CardSchedulingDefaultsAreEnabled()
    {
        var autoDueDate = SettingsMap.Definitions.Single(setting => setting.Key == SettingsMap.AutoSetDueDate);
        var dueDateDays = SettingsMap.Definitions.Single(setting => setting.Key == SettingsMap.DueDateAdvanceDays);
        var autoPlannedStart = SettingsMap.Definitions.Single(
            setting => setting.Key == SettingsMap.AutoSetPlannedStartTime);

        Assert.AreEqual("True", autoDueDate.DefaultValue);
        Assert.AreEqual("14", dueDateDays.DefaultValue);
        Assert.AreEqual("True", autoPlannedStart.DefaultValue);
    }

    [TestMethod]
    public async Task TestAllowUserAdjustNicknameSetting()
    {
        // 1. Login as admin
        await LoginAsAdmin();

        // 2. Disable Allow_User_Adjust_Nickname
        using (var scope = Server!.Services.CreateScope())
        {
            var settingsService = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
            await settingsService.UpdateSettingAsync(SettingsMap.AllowUserAdjustNickname, "False");
        }

        // 3. Verify that the "Change your profile" link is NOT visible on Manage/Index
        var manageIndexResponse = await Http.GetAsync("/Manage/Index");
        var manageIndexHtml = await manageIndexResponse.Content.ReadAsStringAsync();
        Assert.DoesNotContain("Change your profile", manageIndexHtml);

        // 4. Verify that accessing /Manage/ChangeProfile directly returns BadRequest
        var changeProfileResponse = await Http.GetAsync("/Manage/ChangeProfile");
        Assert.AreEqual(HttpStatusCode.BadRequest, changeProfileResponse.StatusCode);

        // 5. Enable Allow_User_Adjust_Nickname
        using (var scope = Server!.Services.CreateScope())
        {
            var settingsService = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
            await settingsService.UpdateSettingAsync(SettingsMap.AllowUserAdjustNickname, "True");
        }

        // 6. Verify that the "Change your profile" link IS visible on Manage/Index
        manageIndexResponse = await Http.GetAsync("/Manage/Index");
        manageIndexHtml = await manageIndexResponse.Content.ReadAsStringAsync();
        Assert.Contains("Change your profile", manageIndexHtml);

        // 7. Verify that accessing /Manage/ChangeProfile directly returns OK
        changeProfileResponse = await Http.GetAsync("/Manage/ChangeProfile");
        Assert.AreEqual(HttpStatusCode.OK, changeProfileResponse.StatusCode);
    }

    [TestMethod]
    public async Task TestAdminManageSettings()
    {
        // 1. Login as admin
        await LoginAsAdmin();

        // 2. Access Global Settings Index
        var settingsResponse = await Http.GetAsync("/GlobalSettings/Index");
        settingsResponse.EnsureSuccessStatusCode();
        var settingsHtml = await settingsResponse.Content.ReadAsStringAsync();
        Assert.Contains("Global Settings", settingsHtml);
        Assert.Contains(SettingsMap.AllowUserAdjustNickname, settingsHtml);
        Assert.Contains(SettingsMap.AnthropicModel, settingsHtml);
        Assert.Contains(SettingsMap.AnthropicBackgroundModel, settingsHtml);
        Assert.Contains(SettingsMap.AutoSetDueDate, settingsHtml);
        Assert.Contains(SettingsMap.DueDateAdvanceDays, settingsHtml);

        // 3. Change setting via UI
        var editResponse = await PostForm("/GlobalSettings/Edit", new Dictionary<string, string>
        {
            { "Key", SettingsMap.AllowUserAdjustNickname },
            { "Value", "False" }
        }, tokenUrl: "/GlobalSettings/Index");
        Assert.AreEqual(HttpStatusCode.Found, editResponse.StatusCode);

        // 4. Verify setting changed in DB
        using (var scope = Server!.Services.CreateScope())
        {
            var settingsService = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
            var value = await settingsService.GetBoolSettingAsync(SettingsMap.AllowUserAdjustNickname);
            Assert.IsFalse(value);
        }
    }

    [TestMethod]
    public async Task TestGlobalSettingsServiceValidation()
    {
        using var scope = Server!.Services.CreateScope();
        var settingsService = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();

        // Test non-defined setting
        try
        {
            await settingsService.UpdateSettingAsync("InvalidKey", "Value");
            Assert.Fail("Should have thrown InvalidOperationException");
        }
        catch (InvalidOperationException) { }

        // Test Bool validation
        try
        {
            await settingsService.UpdateSettingAsync(SettingsMap.AllowUserAdjustNickname, "NotABool");
            Assert.Fail("Should have thrown InvalidOperationException");
        }
        catch (InvalidOperationException) { }

        // Test Number validation
        try
        {
            await settingsService.UpdateSettingAsync(SettingsMap.DummyNumber, "NotANumber");
            Assert.Fail("Should have thrown InvalidOperationException");
        }
        catch (InvalidOperationException) { }
        
        await settingsService.UpdateSettingAsync(SettingsMap.DummyNumber, "123.45");
        Assert.AreEqual("123.45", await settingsService.GetSettingValueAsync(SettingsMap.DummyNumber));

        // Test Choice validation
        try
        {
            await settingsService.UpdateSettingAsync(SettingsMap.DummyChoice, "InvalidChoice");
            Assert.Fail("Should have thrown InvalidOperationException");
        }
        catch (InvalidOperationException) { }
        
        await settingsService.UpdateSettingAsync(SettingsMap.DummyChoice, "B");
        Assert.AreEqual("B", await settingsService.GetSettingValueAsync(SettingsMap.DummyChoice));

        // Test File validation (empty)
        try
        {
            await settingsService.UpdateSettingAsync(SettingsMap.ProjectLogo, "");
            Assert.Fail("Should have thrown InvalidOperationException");
        }
        catch (InvalidOperationException) { }

        // Test File validation (not found)
        try
        {
            await settingsService.UpdateSettingAsync(SettingsMap.ProjectLogo, "non-existing-file.png");
            Assert.Fail("Should have thrown InvalidOperationException");
        }
        catch (InvalidOperationException) { }
        
        // Test File validation (valid file)
        var storage = scope.ServiceProvider.GetRequiredService<StorageService>();
        var filePath = await storage.Save("test.png", new FormFile(new MemoryStream([1, 2, 3]), 0, 3, "test", "test.png"), isVault: false);
        await settingsService.UpdateSettingAsync(SettingsMap.ProjectLogo, filePath);
        var logoValue = await settingsService.GetSettingValueAsync(SettingsMap.ProjectLogo);
        Assert.AreEqual(filePath, logoValue);
    }

    [TestMethod]
    public async Task TestDatabaseFallbackAndCache()
    {
        using var scope = Server!.Services.CreateScope();
        var settingsService = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
        var dbContext = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        
        // Since it's not in Definitions, we can't update it via service easily without it being defined.
        // But we can test hitting the database for an existing key after clearing cache.
        
        await settingsService.UpdateSettingAsync(SettingsMap.Icp, "ICP123");
        Assert.AreEqual("ICP123", await settingsService.GetSettingValueAsync(SettingsMap.Icp));
        
        // Modify DB directly
        var setting = await dbContext.GlobalSettings.FirstAsync(s => s.Key == SettingsMap.Icp);
        setting.Value = "ICP456";
        await dbContext.SaveChangesAsync();
        
        // Should still be cached
        Assert.AreEqual("ICP123", await settingsService.GetSettingValueAsync(SettingsMap.Icp));
        
        // In a real scenario, cache expires or is cleared.
        // We can't easily clear the cache here without getting the IMemoryCache.
        var cache = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>();
        cache.Remove($"global-setting-{SettingsMap.Icp}");
        
        Assert.AreEqual("ICP456", await settingsService.GetSettingValueAsync(SettingsMap.Icp));
    }

    [TestMethod]
    public async Task TestGetIntSettingAsync()
    {
        using var scope = Server!.Services.CreateScope();
        var settingsService = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
        
        // Test with non-number value
        var value = await settingsService.GetIntSettingAsync(SettingsMap.ProjectName);
        Assert.AreEqual(0, value);
    }
    
    [TestMethod]
    public async Task TestGetBoolSettingAsyncInvalid()
    {
        using var scope = Server!.Services.CreateScope();
        var settingsService = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
        
        // Test with non-bool value
        var value = await settingsService.GetBoolSettingAsync(SettingsMap.ProjectName);
        Assert.IsFalse(value);
    }

    [TestMethod]
    public async Task TestUpdateSettingOverriddenByConfig()
    {
        // Start a new server with an overridden setting
        using var reservation = new TestPortReservation();
        var port = reservation.Port;
        Environment.SetEnvironmentVariable($"GlobalSettings__{SettingsMap.BrandName}", "OverriddenBrand");
        try
        {
            await using var server = await AppAsync<Startup>([], port: port);
            reservation.ConfigureServer(server);
            await server.UpdateDbAsync<TemplateDbContext>();
            await server.StartAsync();

            using var scope = server.Services.CreateScope();
            var settingsService = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();

            // Verify it is overridden
            Assert.IsTrue(settingsService.IsOverriddenByConfig(SettingsMap.BrandName));
            Assert.AreEqual("OverriddenBrand", await settingsService.GetSettingValueAsync(SettingsMap.BrandName));

            // Try to update it
            try
            {
                await settingsService.UpdateSettingAsync(SettingsMap.BrandName, "NewValue");
                Assert.Fail("Should have thrown InvalidOperationException because it is overridden by config.");
            }
            catch (InvalidOperationException ex)
            {
                Assert.Contains("is overridden by configuration", ex.Message);
            }

            await server.StopAsync();
        }
        finally
        {
            Environment.SetEnvironmentVariable($"GlobalSettings__{SettingsMap.BrandName}", null);
        }
    }

    [TestMethod]
    public async Task AnthropicModelSettings_ResolveChatAndBackgroundWithFallback()
    {
        using var scope = Server!.Services.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
        var configuration = scope.ServiceProvider.GetRequiredService<IConfiguration>();
        var cache = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>();

        try
        {
            // Defaults: Chat uses aiursoft-instruct:latest, Background falls back to Chat when empty
            Assert.AreEqual("aiursoft-instruct:latest", await settings.GetAnthropicModelAsync());
            Assert.AreEqual("aiursoft-instruct:latest", await settings.GetAnthropicModelAsync(AgentModelProfile.Background));

            // Whitespace background model still falls back to Chat model
            await settings.UpdateSettingAsync(SettingsMap.AnthropicBackgroundModel, "   ");
            Assert.AreEqual("aiursoft-instruct:latest", await settings.GetAnthropicModelAsync(AgentModelProfile.Background));

            // Explicit separate chat and background models (trimmed)
            await settings.UpdateSettingAsync(SettingsMap.AnthropicModel, " aiursoft-instruct:latest ");
            await settings.UpdateSettingAsync(SettingsMap.AnthropicBackgroundModel, " aiursoft-localization:latest ");
            Assert.AreEqual("aiursoft-instruct:latest", await settings.GetAnthropicModelAsync());
            Assert.AreEqual("aiursoft-localization:latest", await settings.GetAnthropicModelAsync(AgentModelProfile.Background));

            // Configuration override for background model takes precedence
            configuration[$"GlobalSettings:{SettingsMap.AnthropicBackgroundModel}"] = "override-bg-model:latest";
            cache.Remove($"global-setting-{SettingsMap.AnthropicBackgroundModel}");
            Assert.AreEqual("override-bg-model:latest", await settings.GetAnthropicModelAsync(AgentModelProfile.Background));
            Assert.AreEqual("aiursoft-instruct:latest", await settings.GetAnthropicModelAsync());
        }
        finally
        {
            configuration[$"GlobalSettings:{SettingsMap.AnthropicBackgroundModel}"] = null;
            cache.Remove($"global-setting-{SettingsMap.AnthropicBackgroundModel}");
            await settings.UpdateSettingAsync(SettingsMap.AnthropicModel, "aiursoft-instruct:latest");
            await settings.UpdateSettingAsync(SettingsMap.AnthropicBackgroundModel, "");
        }
    }

    [TestMethod]
    public async Task ClaudeClient_SendsConfiguredModelPerProfileAndFallsBackWhenBackgroundEmpty()
    {
        using var scope = Server!.Services.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
        var scopeFactory = Server.Services.GetRequiredService<IServiceScopeFactory>();
        var logger = Server.Services.GetRequiredService<ILogger<ClaudeClient>>();

        var capturedModels = new List<string>();
        using var handler = new RecordingAnthropicHttpMessageHandler(body =>
        {
            using var doc = JsonDocument.Parse(body);
            capturedModels.Add(doc.RootElement.GetProperty("model").GetString() ?? string.Empty);
        });
        using var httpClient = new HttpClient(handler);
        var claudeClient = new ClaudeClient(scopeFactory, logger, httpClient);

        try
        {
            await settings.UpdateSettingAsync(SettingsMap.AnthropicChatEndpoint, "https://ollama.example.test/v1/messages");
            await settings.UpdateSettingAsync(SettingsMap.AnthropicModel, "aiursoft-instruct:latest");
            await settings.UpdateSettingAsync(SettingsMap.AnthropicBackgroundModel, "");

            await claudeClient.SendAsync("sys", [ClaudeMessage.User("hello")], tools: null);
            await claudeClient.SendAsync("sys", [ClaudeMessage.User("daily")], tools: null, modelProfile: AgentModelProfile.Background);

            await settings.UpdateSettingAsync(SettingsMap.AnthropicBackgroundModel, "aiursoft-localization:latest");

            await claudeClient.SendAsync("sys", [ClaudeMessage.User("hello again")], tools: null);
            await claudeClient.SendAsync("sys", [ClaudeMessage.User("weekly")], tools: null, modelProfile: AgentModelProfile.Background);

            CollectionAssert.AreEqual(
                new[]
                {
                    "aiursoft-instruct:latest",
                    "aiursoft-instruct:latest",
                    "aiursoft-instruct:latest",
                    "aiursoft-localization:latest"
                },
                capturedModels);
        }
        finally
        {
            await settings.UpdateSettingAsync(SettingsMap.AnthropicChatEndpoint, "");
            await settings.UpdateSettingAsync(SettingsMap.AnthropicModel, "aiursoft-instruct:latest");
            await settings.UpdateSettingAsync(SettingsMap.AnthropicBackgroundModel, "");
        }
    }

    private sealed class RecordingAnthropicHttpMessageHandler(Action<string> onRequestBody) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            onRequestBody(body);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"id":"msg_test","type":"message","role":"assistant","stop_reason":"end_turn","content":[{"type":"text","text":"ok"}]}""",
                    Encoding.UTF8,
                    "application/json")
            };
        }
    }
}
