using System.Net;
using System.Text;
using System.Text.Json;
using Aiursoft.Kanban.Configuration;
using Aiursoft.Kanban.Services;

namespace Aiursoft.Kanban.Tests.IntegrationTests;

[TestClass]
public class AgentStreamTests : TestBase
{
    [TestMethod]
    public async Task StreamEndpoint_PushesAnthropicSseDeltas_HidesThinking_AndIsolatesOwners()
    {
        var streamOpened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var providerBuilder = WebApplication.CreateSlimBuilder();
        providerBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var provider = providerBuilder.Build();
        provider.MapPost("/v1/messages", async ctx =>
        {
            await streamOpened.Task.WaitAsync(TimeSpan.FromSeconds(10));
            ctx.Response.ContentType = "text/event-stream; charset=utf-8";
            await ctx.Response.WriteAsync(
                "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"id\":\"msg_kb_1\",\"type\":\"message\",\"role\":\"assistant\",\"content\":[]}}\n\n");
            await ctx.Response.WriteAsync(
                "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"thinking\",\"thinking\":\"\"}}\n\n");
            await ctx.Response.WriteAsync(
                "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"thinking_delta\",\"thinking\":\"private chain of thought\"}}\n\n");
            await ctx.Response.WriteAsync(
                "event: content_block_stop\ndata: {\"type\":\"content_block_stop\",\"index\":0}\n\n");
            await ctx.Response.WriteAsync(
                "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":1,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}\n\n");
            await ctx.Response.WriteAsync(
                "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":1,\"delta\":{\"type\":\"text_delta\",\"text\":\"Your board has \"}}\n\n");
            await ctx.Response.Body.FlushAsync();
            await Task.Delay(30);
            await ctx.Response.WriteAsync(
                "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":1,\"delta\":{\"type\":\"text_delta\",\"text\":\"**3 tasks**.\"}}\n\n");
            await ctx.Response.WriteAsync(
                "event: content_block_stop\ndata: {\"type\":\"content_block_stop\",\"index\":1}\n\n");
            await ctx.Response.WriteAsync(
                "event: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"}}\n\n");
            await ctx.Response.WriteAsync(
                "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n");
            await ctx.Response.Body.FlushAsync();
        });
        await provider.StartAsync();

        var originalEndpoint = string.Empty;
        var originalModel = string.Empty;
        var originalToken = string.Empty;
        try
        {
            using (var scope = Server!.Services.CreateScope())
            {
                var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
                originalEndpoint = await settings.GetSettingValueAsync(SettingsMap.AnthropicChatEndpoint);
                originalModel = await settings.GetSettingValueAsync(SettingsMap.AnthropicModel);
                originalToken = await settings.GetSettingValueAsync(SettingsMap.AnthropicApiToken);
                await settings.UpdateSettingAsync(SettingsMap.AnthropicChatEndpoint, $"{provider.Urls.Single()}/v1/messages");
                await settings.UpdateSettingAsync(SettingsMap.AnthropicModel, "sse-kanban-model");
                await settings.UpdateSettingAsync(SettingsMap.AnthropicApiToken, string.Empty);
            }

            await LoginAsAdmin();
            var csrf = await GetAntiCsrfToken("/");
            using var sendReq = new HttpRequestMessage(HttpMethod.Post, "/Agent/SendMessage");
            sendReq.Headers.Add("RequestVerificationToken", csrf);
            sendReq.Content = JsonContent.Create(new { BoardId = 0, Message = "Summarize my tasks" });
            var sendResp = await Http.SendAsync(sendReq);
            Assert.AreEqual(HttpStatusCode.OK, sendResp.StatusCode);

            using var sendDoc = JsonDocument.Parse(await sendResp.Content.ReadAsStringAsync());
            var conversationId = sendDoc.RootElement.GetProperty("ConversationId").GetGuid();

            using var streamReq = new HttpRequestMessage(HttpMethod.Get, $"/Agent/Stream?conversationId={conversationId}");
            using var streamResp = await Http.SendAsync(streamReq, HttpCompletionOption.ResponseHeadersRead);
            Assert.AreEqual(HttpStatusCode.OK, streamResp.StatusCode);
            Assert.AreEqual("text/event-stream", streamResp.Content.Headers.ContentType?.MediaType);
            Assert.IsTrue(streamResp.Headers.TryGetValues("X-Accel-Buffering", out var buffering) && buffering.Contains("no"));

            streamOpened.TrySetResult();

            var events = new List<(string EventName, string Data)>();
            await using var bodyStream = await streamResp.Content.ReadAsStreamAsync();
            using var reader = new StreamReader(bodyStream, Encoding.UTF8);
            string? currentEvent = null;
            using var readTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (await reader.ReadLineAsync(readTimeout.Token) is { } line)
            {
                if (line.StartsWith("event:", StringComparison.Ordinal))
                {
                    currentEvent = line[6..].Trim();
                }
                else if (line.StartsWith("data:", StringComparison.Ordinal) && currentEvent is not null)
                {
                    events.Add((currentEvent, line[5..].Trim()));
                    currentEvent = null;
                }
            }

            var deltas = events.Where(e => e.EventName == "delta")
                .Select(e => JsonDocument.Parse(e.Data).RootElement)
                .ToList();
            var snapshots = events.Where(e => e.EventName == "snapshot")
                .Select(e => JsonDocument.Parse(e.Data).RootElement)
                .ToList();

            var streamedText = string.Concat(deltas
                .Where(d => d.TryGetProperty("Text", out var t) && t.ValueKind == JsonValueKind.String)
                .Select(d => d.GetProperty("Text").GetString()));
            Assert.Contains("Your board has ", streamedText,
                $"Events ({events.Count}): {string.Join(" | ", events.Select(e => $"{e.EventName}:{e.Data}"))}");
            Assert.Contains("**3 tasks**.", streamedText);
            Assert.DoesNotContain("private chain of thought", streamedText);

            var finalSnapshot = snapshots.Last();
            Assert.AreEqual("Completed", finalSnapshot.GetProperty("State").GetString());
            var assistantMsg = finalSnapshot.GetProperty("Messages").EnumerateArray().Last();
            Assert.AreEqual("assistant", assistantMsg.GetProperty("Role").GetString());
            Assert.AreEqual("Your board has **3 tasks**.", assistantMsg.GetProperty("Content").GetString());

            // Another signed-in user must get 404 on admin's SSE stream.
            await Http.GetAsync("/Account/LogOff");
            await RegisterAndLoginAsync();
            var idorResp = await Http.GetAsync($"/Agent/Stream?conversationId={conversationId}");
            Assert.AreEqual(HttpStatusCode.NotFound, idorResp.StatusCode);
        }
        finally
        {
            streamOpened.TrySetResult();
            if (Server is not null)
            {
                using var scope = Server.Services.CreateScope();
                var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
                await settings.UpdateSettingAsync(SettingsMap.AnthropicChatEndpoint, originalEndpoint);
                await settings.UpdateSettingAsync(SettingsMap.AnthropicModel, originalModel);
                await settings.UpdateSettingAsync(SettingsMap.AnthropicApiToken, originalToken);
            }
        }
    }
}
