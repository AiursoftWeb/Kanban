using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Aiursoft.Kanban.Configuration;
using Aiursoft.Kanban.Entities;
using Aiursoft.Kanban.Services;
using Aiursoft.Kanban.Services.Agent;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aiursoft.Kanban.Tests;

[TestClass]
public class ClaudeClientRetryTests
{
    private sealed class TestTemplateDbContext(DbContextOptions<TemplateDbContext> options)
        : TemplateDbContext(options);

    private sealed class SequenceHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request, cancellationToken);
    }

    private sealed class FaultySseStream(string initialChunk) : Stream
    {
        private readonly byte[] _chunk = Encoding.UTF8.GetBytes(initialChunk);
        private bool _sentChunk;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sentChunk)
            {
                _sentChunk = true;
                _chunk.CopyTo(buffer);
                return ValueTask.FromResult(_chunk.Length);
            }

            throw new IOException("Connection reset mid-stream.");
        }
    }

    private static ServiceProvider CreateServices(string dbName)
    {
        var services = new ServiceCollection();
        services.AddScoped<TemplateDbContext>(_ => new TestTemplateDbContext(
            new DbContextOptionsBuilder<TemplateDbContext>().UseInMemoryDatabase(dbName).Options));
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"GlobalSettings:{SettingsMap.AnthropicChatEndpoint}"] = "https://ollama.example.com/v1/messages",
                [$"GlobalSettings:{SettingsMap.AnthropicModel}"] = "aiursoft-instruct:latest"
            })
            .Build());
        services.AddSingleton<IMemoryCache>(new MemoryCache(new MemoryCacheOptions()));
        services.AddSingleton(DataProtectionProvider.Create("KanbanRetryTests"));
        services.AddScoped(sp => new GlobalSettingsService(
            sp.GetRequiredService<TemplateDbContext>(),
            sp.GetRequiredService<IConfiguration>(),
            null!,
            sp.GetRequiredService<IMemoryCache>(),
            sp.GetRequiredService<IDataProtectionProvider>(),
            NullLogger<GlobalSettingsService>.Instance));
        return services.BuildServiceProvider();
    }

    [TestMethod]
    public async Task RetriesPreHeaderHttpRequestException_UpToTwoTimes_AndStreams()
    {
        using var sp = CreateServices(nameof(RetriesPreHeaderHttpRequestException_UpToTwoTimes_AndStreams));
        var attempts = 0;
        var ssePayload = string.Join("\n", [
            "event: message_start",
            "data: {\"type\":\"message_start\",\"message\":{\"id\":\"msg_1\",\"role\":\"assistant\"}}",
            "",
            "event: content_block_start",
            "data: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}",
            "",
            "event: content_block_delta",
            "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"Recovered!\"}}",
            "",
            "event: message_delta",
            "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"}}",
            "",
            "event: message_stop",
            "data: {\"type\":\"message_stop\"}",
            ""
        ]);

        var handler = new SequenceHandler((_, _) =>
        {
            attempts++;
            if (attempts <= 2)
            {
                throw new HttpRequestException("The SSL connection could not be established.");
            }

            var msg = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ssePayload, Encoding.UTF8)
            };
            msg.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(msg);
        });

        var client = new ClaudeClient(
            sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ClaudeClient>.Instance,
            new HttpClient(handler));

        var received = new List<string>();
        var response = await client.SendStreamingAsync(
            "system",
            [ClaudeMessage.User("Retry test")],
            null,
            (delta, _, _) =>
            {
                received.Add(delta);
                return ValueTask.CompletedTask;
            },
            CancellationToken.None);

        Assert.AreEqual(3, attempts);
        Assert.AreEqual("Recovered!", response.GetText());
        Assert.AreEqual("Recovered!", string.Concat(received));
    }

    [TestMethod]
    public async Task StopsAfterTwoRetries_WhenPreHeaderFailurePersists()
    {
        using var sp = CreateServices(nameof(StopsAfterTwoRetries_WhenPreHeaderFailurePersists));
        var attempts = 0;
        var handler = new SequenceHandler((_, _) =>
        {
            attempts++;
            throw new HttpRequestException("Connection reset by peer.");
        });

        var client = new ClaudeClient(
            sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ClaudeClient>.Instance,
            new HttpClient(handler));

        await Assert.ThrowsAsync<HttpRequestException>(async () =>
            await client.SendStreamingAsync("system", [ClaudeMessage.User("Fail test")], null, (_, _, _) => ValueTask.CompletedTask, CancellationToken.None));
        Assert.AreEqual(3, attempts);
    }

    [TestMethod]
    public async Task DoesNotRetry_WhenStreamFailsAfterHeadersReceived()
    {
        using var sp = CreateServices(nameof(DoesNotRetry_WhenStreamFailsAfterHeadersReceived));
        var attempts = 0;
        var handler = new SequenceHandler((_, _) =>
        {
            attempts++;
            var msg = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new FaultySseStream(
                    "data: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}\n\n" +
                    "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"Partial\"}}\n\n"))
            };
            msg.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(msg);
        });

        var client = new ClaudeClient(
            sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ClaudeClient>.Instance,
            new HttpClient(handler));

        var received = new List<string>();
        await Assert.ThrowsAsync<IOException>(async () =>
            await client.SendStreamingAsync(
                "system",
                [ClaudeMessage.User("Mid-stream fail")],
                null,
                (delta, _, _) =>
                {
                    received.Add(delta);
                    return ValueTask.CompletedTask;
                },
                CancellationToken.None));
        Assert.AreEqual(1, attempts);
        Assert.AreEqual("Partial", string.Concat(received));
    }

    [TestMethod]
    public async Task RespectsCancellationToken_DuringConnectRetryBackoff()
    {
        using var sp = CreateServices(nameof(RespectsCancellationToken_DuringConnectRetryBackoff));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(80));
        var attempts = 0;
        var handler = new SequenceHandler((_, _) =>
        {
            attempts++;
            throw new HttpRequestException("Transient TLS reset.");
        });

        var client = new ClaudeClient(
            sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ClaudeClient>.Instance,
            new HttpClient(handler));

        await Assert.ThrowsAsync<TaskCanceledException>(async () =>
            await client.SendStreamingAsync("system", [ClaudeMessage.User("Cancel during backoff")], null, (_, _, _) => ValueTask.CompletedTask, cts.Token));
        Assert.AreEqual(1, attempts);
    }
}
