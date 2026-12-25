using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LinKit.AI;
using LinKit.AI.Providers;
using Microsoft.Extensions.Options;
using Xunit;

namespace LinKit.AI.Tests;

public sealed class AiProviderTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            LastRequest = request;
            LastBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return responder(request);
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static IOptions<LinKitAiOptions> Options(Action<LinKitAiOptions>? configure = null)
    {
        var options = new LinKitAiOptions
        {
            Provider = "OpenAiCompatible",
            BaseUrl = "https://ai.example.test/v1/",
            ApiKey = "secret",
            ChatModel = "test-model",
            EmbeddingModel = "test-embedding",
        };
        configure?.Invoke(options);
        return Microsoft.Extensions.Options.Options.Create(options);
    }

    [Fact]
    public async Task ChatClientSendsMessagesToolsAndParsesToolCalls()
    {
        var handler = new StubHandler(_ =>
            Json(
                """
                {
                  "choices": [{
                    "message": {
                      "role": "assistant",
                      "content": null,
                      "tool_calls": [{
                        "id": "call_42",
                        "type": "function",
                        "function": { "name": "list_modules", "arguments": "{\"limit\":5}" }
                      }]
                    },
                    "finish_reason": "tool_calls"
                  }],
                  "usage": { "prompt_tokens": 12, "completion_tokens": 3, "total_tokens": 15 }
                }
                """
            )
        );
        using var http = new HttpClient(handler);
        var client = new OpenAiCompatibleChatClient(http, Options());

        AiChatResponse response = await client.CompleteAsync(
            new AiChatRequest(
                [
                    new AiMessage(AiRole.System, "You are helpful."),
                    new AiMessage(AiRole.User, "What changed?"),
                ],
                Tools: [new AiToolDefinition("list_modules", "List modules", """{"type":"object"}""")],
                Temperature: 0.2,
                MaxTokens: 256
            )
        );

        Assert.Equal("https://ai.example.test/v1/chat/completions", handler.LastRequest!.RequestUri!.ToString());
        Assert.Equal("Bearer", handler.LastRequest.Headers.Authorization!.Scheme);
        Assert.Equal("secret", handler.LastRequest.Headers.Authorization.Parameter);
        using JsonDocument sent = JsonDocument.Parse(handler.LastBody!);
        Assert.Equal("test-model", sent.RootElement.GetProperty("model").GetString());
        Assert.Equal("function", sent.RootElement.GetProperty("tools")[0].GetProperty("type").GetString());
        Assert.Equal(2, sent.RootElement.GetProperty("messages").GetArrayLength());

        Assert.Equal("OpenAiCompatible", response.Provider);
        Assert.Equal("test-model", response.Model);
        Assert.Equal("tool_calls", response.FinishReason);
        Assert.Equal(12, response.Usage.PromptTokens);
        Assert.Equal(3, response.Usage.CompletionTokens);
        Assert.Equal(15, response.Usage.TotalTokens);
        AiToolCall call = Assert.Single(response.Message.ToolCalls!);
        Assert.Equal("call_42", call.Id);
        Assert.Equal("list_modules", call.Name);
        Assert.Equal("{\"limit\":5}", call.ArgumentsJson);
    }

    [Fact]
    public async Task ChatClientThrowsProviderExceptionOnHttpError()
    {
        using var http = new HttpClient(new StubHandler(_ =>
            Json("{\"error\":\"bad key\"}", HttpStatusCode.Unauthorized)
        ));
        var client = new OpenAiCompatibleChatClient(http, Options());

        AiProviderException error = await Assert.ThrowsAsync<AiProviderException>(() =>
            client.CompleteAsync(new AiChatRequest([new AiMessage(AiRole.User, "hi")]))
        );
        Assert.Contains("401", error.Message);
        Assert.Contains("bad key", error.Message);
    }

    [Fact]
    public async Task EmbeddingGeneratorOrdersVectorsByIndex()
    {
        var handler = new StubHandler(_ =>
            Json(
                """
                {
                  "data": [
                    { "embedding": [0, 1, 0], "index": 1 },
                    { "embedding": [1, 0, 0], "index": 0 }
                  ]
                }
                """
            )
        );
        using var http = new HttpClient(handler);
        var generator = new OpenAiCompatibleEmbeddingGenerator(http, Options());

        IReadOnlyList<float[]> vectors = await generator.EmbedBatchAsync(["first", "second"]);

        Assert.Equal(2, vectors.Count);
        Assert.Equal([1f, 0f, 0f], vectors[0]);
        Assert.Equal([0f, 1f, 0f], vectors[1]);
        Assert.Equal(3, generator.Dimensions);
        using JsonDocument sent = JsonDocument.Parse(handler.LastBody!);
        Assert.Equal("test-embedding", sent.RootElement.GetProperty("model").GetString());
        Assert.Equal("first", sent.RootElement.GetProperty("input")[0].GetString());
    }

    [Fact]
    public async Task AgentRunsToolLoopAndAccumulatesUsage()
    {
        int calls = 0;
        var handler = new StubHandler(_ =>
        {
            calls++;
            return calls == 1
                ? Json(
                    """
                    {
                      "choices": [{
                        "message": {
                          "role": "assistant",
                          "content": "",
                          "tool_calls": [{
                            "id": "c1", "type": "function",
                            "function": { "name": "echo", "arguments": "{\"text\":\"hello\"}" }
                          }]
                        },
                        "finish_reason": "tool_calls"
                      }],
                      "usage": { "prompt_tokens": 10, "completion_tokens": 2 }
                    }
                    """
                )
                : Json(
                    """
                    {
                      "choices": [{
                        "message": { "role": "assistant", "content": "Final answer." },
                        "finish_reason": "stop"
                      }],
                      "usage": { "prompt_tokens": 20, "completion_tokens": 4 }
                    }
                    """
                );
        });
        using var http = new HttpClient(handler);
        var chat = new OpenAiCompatibleChatClient(http, Options());
        var catalog = new AiToolCatalog([new EchoTool()]);
        var agent = new AiAgent(chat, catalog, Options());

        AiAgentResult result = await agent.RunAsync(
            new AiAgentRequest("say hello", SystemPrompt: "be nice", AllowedTools: ["echo"])
        );

        Assert.Equal("Final answer.", result.Reply);
        Assert.Equal(2, result.Iterations);
        Assert.Equal(36, result.Usage.TotalTokens);
        AiAgentToolCall toolCall = Assert.Single(result.ToolCalls);
        Assert.True(toolCall.Succeeded);
        Assert.Equal("echo:hello", toolCall.Result);
        Assert.Equal(2, result.NewMessages.Count);
        Assert.Equal(AiRole.Tool, result.NewMessages[1].Role);
        Assert.Equal("c1", result.NewMessages[1].ToolCallId);
    }

    [Fact]
    public async Task AgentTurnsUnknownToolAndToolFailureIntoErrorResults()
    {
        int calls = 0;
        var handler = new StubHandler(_ =>
        {
            calls++;
            if (calls == 1)
            {
                return Json(
                    """
                    {
                      "choices": [{
                        "message": {
                          "role": "assistant",
                          "content": "",
                          "tool_calls": [
                            { "id": "u1", "type": "function", "function": { "name": "missing", "arguments": "{}" } },
                            { "id": "f1", "type": "function", "function": { "name": "explode", "arguments": "{}" } }
                          ]
                        },
                        "finish_reason": "tool_calls"
                      }]
                    }
                    """
                );
            }
            return Json(
                """
                { "choices": [{ "message": { "role": "assistant", "content": "Handled." }, "finish_reason": "stop" }] }
                """
            );
        });
        using var http = new HttpClient(handler);
        var agent = new AiAgent(
            new OpenAiCompatibleChatClient(http, Options()),
            new AiToolCatalog([new ExplodingTool()]),
            Options()
        );

        AiAgentResult result = await agent.RunAsync(new AiAgentRequest("try tools"));

        Assert.Equal("Handled.", result.Reply);
        Assert.Equal(2, result.ToolCalls.Count);
        Assert.False(result.ToolCalls[0].Succeeded);
        Assert.Contains("Unknown tool", result.ToolCalls[0].Result);
        Assert.False(result.ToolCalls[1].Succeeded);
        Assert.Contains("boom", result.ToolCalls[1].Result);
    }

    [Fact]
    public async Task AgentStopsAtMaxToolIterations()
    {
        var handler = new StubHandler(_ =>
            Json(
                """
                {
                  "choices": [{
                    "message": {
                      "role": "assistant",
                      "content": "",
                      "tool_calls": [
                        { "id": "c1", "type": "function", "function": { "name": "echo", "arguments": "{\"text\":\"x\"}" } }
                      ]
                    },
                    "finish_reason": "tool_calls"
                  }]
                }
                """
            )
        );
        using var http = new HttpClient(handler);
        var agent = new AiAgent(
            new OpenAiCompatibleChatClient(http, Options()),
            new AiToolCatalog([new EchoTool()]),
            Options(o => o.MaxToolIterations = 2)
        );

        AiAgentResult result = await agent.RunAsync(new AiAgentRequest("loop"));

        Assert.Equal(2, result.Iterations);
        Assert.Contains("maximum number of tool iterations", result.Reply);
        Assert.Equal(2, result.ToolCalls.Count);
    }

    [Fact]
    public async Task LocalClientUsesPlannerThenFallsBackToToolResults()
    {
        var planner = new KeywordPlanner();
        var client = new LocalChatClient(Options(), [planner]);

        AiChatResponse planned = await client.CompleteAsync(
            new AiChatRequest(
                [new AiMessage(AiRole.User, "show modules")],
                Tools: [new AiToolDefinition("list_modules", "List modules", "{}")]
            )
        );
        Assert.Single(planned.Message.ToolCalls!);
        Assert.Equal("Local", planned.Provider);

        var fallbackOnly = new LocalChatClient(Options());
        AiChatResponse fallback = await fallbackOnly.CompleteAsync(
            new AiChatRequest([
                new AiMessage(AiRole.User, "question"),
                new AiMessage(AiRole.Tool, "42", ToolCallId: "c1", Name: "answer"),
            ])
        );
        Assert.Contains("answer: 42", fallback.Message.Content);
    }

    [Fact]
    public async Task HashingEmbeddingsAndVectorIndexRankRelevantChunkFirst()
    {
        var generator = new HashingEmbeddingGenerator(256);
        float[] doc1 = await generator.EmbedAsync("Employee travel policy: book flights 14 days ahead.");
        float[] doc2 = await generator.EmbedAsync("Laptop provisioning checklist for new engineers.");
        float[] query = await generator.EmbedAsync("How early should I book a flight?");

        Assert.Equal(256, generator.Dimensions);
        Assert.True(VectorMath.Cosine(query, doc1) > VectorMath.Cosine(query, doc2));
        Assert.Equal(1, VectorMath.Cosine(doc1, doc1), 6);

        var index = new InMemoryVectorIndex();
        index.ReplaceDocument("travel", [new VectorChunk("travel#0", "travel", "policy.md", "Travel", "Book flights 14 days ahead.", doc1)]);
        index.ReplaceDocument("it", [new VectorChunk("it#0", "it", "it.md", "IT", "Laptop provisioning.", doc2)]);
        Assert.Equal(2, index.Count);

        IReadOnlyList<VectorSearchResult> hits = index.Search(query, 2);
        Assert.Equal("travel#0", hits[0].Chunk.Id);
        Assert.True(index.RemoveDocument("travel"));
        Assert.Equal(1, index.Count);
        index.Clear();
        Assert.Empty(index.Search(query, 3));
    }

    [Fact]
    public async Task AddLinKitAiRegistersLocalProviderByDefault()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<IAiTool>(services, new EchoTool());
        services.AddLinKitAi(options =>
        {
            options.Provider = "Local";
            options.EmbeddingProvider = "Local";
        });

        using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions
            .BuildServiceProvider(services);
        var client = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
            .GetRequiredService<IAiChatClient>(provider);
        Assert.Equal("Local", client.Provider);
        var embeddings = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
            .GetRequiredService<IAiEmbeddingGenerator>(provider);
        Assert.Equal(512, embeddings.Dimensions);
        var index = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
            .GetRequiredService<InMemoryVectorIndex>(provider);
        Assert.NotNull(index);

        using var scope = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
            .CreateScope(provider);
        var agent = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
            .GetRequiredService<IAiAgent>(scope.ServiceProvider);
        var catalog = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
            .GetRequiredService<IAiToolCatalog>(scope.ServiceProvider);
        Assert.Contains(catalog.Tools, tool => tool.Name == "echo");
        AiAgentResult result = await agent.RunAsync(new AiAgentRequest("ping"));
        Assert.Contains("ping", result.Reply);
    }

    [Fact]
    public async Task ChatClientStreamsSseContentDeltasAndToolCallChunks()
    {
        string sse =
            "data: {\"choices\":[{\"delta\":{\"content\":\"Hel\"}}]}\n\n"
            + "data: {\"choices\":[{\"delta\":{\"content\":\"lo\"}}]}\n\n"
            + "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":5,\"completion_tokens\":2}}\n\n"
            + "data: [DONE]\n\n";
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
        });
        using var http = new HttpClient(handler);
        var client = new OpenAiCompatibleChatClient(http, Options());
        var tokens = new List<string>();

        AiChatResponse response = await client.CompleteStreamingAsync(
            new AiChatRequest([new AiMessage(AiRole.User, "hi")]),
            token =>
            {
                tokens.Add(token);
                return ValueTask.CompletedTask;
            }
        );

        Assert.Equal(["Hel", "lo"], tokens);
        Assert.Equal("Hello", response.Message.Content);
        Assert.Equal(5, response.Usage.PromptTokens);
        Assert.Equal(2, response.Usage.CompletionTokens);
        Assert.Equal("stop", response.FinishReason);
        using JsonDocument sent = JsonDocument.Parse(handler.LastBody!);
        Assert.True(sent.RootElement.GetProperty("stream").GetBoolean());

        string toolSse =
            "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_9\",\"type\":\"function\",\"function\":{\"name\":\"list_modules\",\"arguments\":\"{\\\"lim\"}}]}}]}\n\n"
            + "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"it\\\":5}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\n"
            + "data: [DONE]\n\n";
        using var toolHttp = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(toolSse, Encoding.UTF8, "text/event-stream"),
        }));
        var toolClient = new OpenAiCompatibleChatClient(toolHttp, Options());
        AiChatResponse toolResponse = await toolClient.CompleteStreamingAsync(
            new AiChatRequest([new AiMessage(AiRole.User, "modules")])
        );
        AiToolCall toolCall = Assert.Single(toolResponse.Message.ToolCalls!);
        Assert.Equal("call_9", toolCall.Id);
        Assert.Equal("list_modules", toolCall.Name);
        Assert.Equal("{\"limit\":5}", toolCall.ArgumentsJson);
        Assert.Equal("tool_calls", toolResponse.FinishReason);
    }

    private sealed class EchoTool : IAiTool
    {
        public string Name => "echo";
        public string Description => "Echoes text.";
        public string ParametersJsonSchema => """{"type":"object","properties":{"text":{"type":"string"}}}""";

        public Task<string> ExecuteAsync(string argumentsJson, CancellationToken cancellationToken = default)
        {
            using JsonDocument document = JsonDocument.Parse(argumentsJson);
            return Task.FromResult("echo:" + document.RootElement.GetProperty("text").GetString());
        }
    }

    private sealed class ExplodingTool : IAiTool
    {
        public string Name => "explode";
        public string Description => "Always throws.";
        public string ParametersJsonSchema => "{}";

        public Task<string> ExecuteAsync(string argumentsJson, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("boom");
    }

    private sealed class KeywordPlanner : ILocalAiPlanner
    {
        public bool TryRespond(AiChatRequest request, out AiChatResponse response)
        {
            AiMessage last = request.Messages[^1];
            if (
                last.Role == AiRole.User
                && last.Content.Contains("modules", StringComparison.OrdinalIgnoreCase)
                && request.Tools is { Count: > 0 }
            )
            {
                response = new AiChatResponse(
                    new AiMessage(
                        AiRole.Assistant,
                        string.Empty,
                        ToolCalls: [new AiToolCall("call_1", request.Tools[0].Name, "{}")]
                    ),
                    AiUsage.Zero,
                    "Local",
                    "local",
                    "tool_calls"
                );
                return true;
            }

            response = null!;
            return false;
        }
    }
}
