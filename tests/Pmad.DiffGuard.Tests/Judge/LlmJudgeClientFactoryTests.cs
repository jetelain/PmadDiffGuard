using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Pmad.DiffGuard.Llm;

namespace Pmad.DiffGuard.Tests.Judge;

public class LlmJudgeClientFactoryTests
{
    private sealed class RecordingHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<(string Path, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? body = request.Content != null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : null;
            string path = request.RequestUri?.AbsolutePath ?? string.Empty;
            Requests.Add((path, body));
            return responder(request, body);
        }
    }

    private sealed class CapturingChatClient : IChatClient
    {
        public ChatOptions? LastOptions { get; private set; }
        public ChatClientMetadata Metadata => new("CapturingChatClient");
        public void Dispose() { }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            LastOptions = options;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, """{"status":"OK","findings":[]}""")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    [Fact]
    public async Task OllamaClient_ThinkingModelWithStringLevels_SendsLowThinkAndFalseForProbe()
    {
        const string showJson = """
            {
              "capabilities": ["completion", "thinking"],
              "thinking": {
                "values": [false, "off", "low", "high", "xhigh"],
                "default": "high"
              }
            }
            """;
        const string chatJson = """{"model":"Qwen4-35B-A3B:latest","created_at":"2026-12-28T12:00:00Z","message":{"role":"assistant","content":"{\"status\":\"OK\",\"findings\":[]}"},"done":true,"done_reason":"stop"}""";

        using var handler = new RecordingHandler((req, _) =>
            req.RequestUri!.AbsolutePath.EndsWith("/api/show", StringComparison.OrdinalIgnoreCase)
                ? JsonResponse(showJson)
                : JsonResponse(chatJson));

        var (client, disposable) = LlmJudgeClientFactory.CreateOllamaClient(
            "http://localhost:11434",
            "Qwen4-35B-A3B:latest",
            ReasoningEffort.Low,
            handler);

        using (disposable)
        {
            await client.GetResponseAsync([new ChatMessage(ChatRole.User, "scan")], new ChatOptions
            {
                ModelId = "Qwen4-35B-A3B:latest",
                Temperature = 0.0f,
                ResponseFormat = ChatResponseFormat.Json,
                Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Low }
            });

            await client.GetResponseAsync([new ChatMessage(ChatRole.User, "ping")], new ChatOptions
            {
                ModelId = "Qwen4-35B-A3B:latest",
                Temperature = 0.0f,
                ResponseFormat = ChatResponseFormat.Json,
                Reasoning = new ReasoningOptions { Effort = ReasoningEffort.None }
            });
        }

        Assert.Single(handler.Requests, r => r.Path.EndsWith("/api/show", StringComparison.OrdinalIgnoreCase));
        var chatRequests = handler.Requests.Where(r => r.Path.EndsWith("/api/chat", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Equal(2, chatRequests.Count);

        using var doc1 = JsonDocument.Parse(chatRequests[0].Body!);
        Assert.True(doc1.RootElement.TryGetProperty("think", out var think1), $"Expected 'think' property in body: {chatRequests[0].Body}");
        Assert.Equal("low", think1.GetString());

        using var doc2 = JsonDocument.Parse(chatRequests[1].Body!);
        Assert.True(doc2.RootElement.TryGetProperty("think", out var think2), $"Expected 'think' property in probe body: {chatRequests[1].Body}");
        Assert.Equal(JsonValueKind.False, think2.ValueKind);
    }

    [Fact]
    public async Task OllamaClient_NonThinkingModel_OmitsThinkProperty()
    {
        const string showJson = """
            {
              "capabilities": ["completion"]
            }
            """;
        const string chatJson = """{"model":"qwen2.5-coder:7b","created_at":"2026-12-28T12:00:00Z","message":{"role":"assistant","content":"{\"status\":\"OK\",\"findings\":[]}"},"done":true,"done_reason":"stop"}""";

        using var handler = new RecordingHandler((req, _) =>
            req.RequestUri!.AbsolutePath.EndsWith("/api/show", StringComparison.OrdinalIgnoreCase)
                ? JsonResponse(showJson)
                : JsonResponse(chatJson));

        var (client, disposable) = LlmJudgeClientFactory.CreateOllamaClient(
            "http://localhost:11434",
            "qwen2.5-coder:7b",
            ReasoningEffort.Low,
            handler);

        using (disposable)
        {
            await client.GetResponseAsync([new ChatMessage(ChatRole.User, "scan")], new ChatOptions
            {
                ModelId = "qwen2.5-coder:7b",
                Temperature = 0.0f,
                ResponseFormat = ChatResponseFormat.Json,
                Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Low }
            });
        }

        var chatReq = Assert.Single(handler.Requests, r => r.Path.EndsWith("/api/chat", StringComparison.OrdinalIgnoreCase));
        using var doc = JsonDocument.Parse(chatReq.Body!);
        Assert.False(doc.RootElement.TryGetProperty("think", out _), $"Did not expect 'think' for non-thinking model: {chatReq.Body}");
    }

    [Fact]
    public async Task WrapOpenAiClientWithReasoning_SetsLowEffortAndSuppressesTemperatureOnReasoningModels()
    {
        var capturing = new CapturingChatClient();
        using var wrapped = LlmJudgeClientFactory.WrapOpenAiClientWithReasoning(capturing, "gpt-5", ReasoningEffort.Low);

        await wrapped.GetResponseAsync([new ChatMessage(ChatRole.User, "scan")], new ChatOptions
        {
            ModelId = "gpt-5",
            Temperature = 0.0f
        });

        Assert.NotNull(capturing.LastOptions);
        Assert.Equal(ReasoningEffort.Low, capturing.LastOptions!.Reasoning?.Effort);
        Assert.Null(capturing.LastOptions.Temperature);
    }

    [Fact]
    public async Task WrapOpenAiClientWithReasoning_NormalizesExtraHighToHigh()
    {
        var capturing = new CapturingChatClient();
        using var wrapped = LlmJudgeClientFactory.WrapOpenAiClientWithReasoning(capturing, "o3", ReasoningEffort.ExtraHigh);

        await wrapped.GetResponseAsync([new ChatMessage(ChatRole.User, "scan")], new ChatOptions
        {
            ModelId = "o3",
            Temperature = 0.0f
        });

        Assert.NotNull(capturing.LastOptions);
        Assert.Equal(ReasoningEffort.High, capturing.LastOptions!.Reasoning?.Effort);
        Assert.Null(capturing.LastOptions.Temperature);
    }
}
