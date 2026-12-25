# LinKit.AI

Provider-agnostic AI building blocks for LinKit: chat completions, a tool-calling agent loop, embeddings, an in-memory vector index and an offline deterministic provider. It follows LinKit's principles: small contracts, no reflection-based JSON, trim/AOT-friendly source-generated serialization, and an offline default so tests and local development need no API key.

```shell
dotnet add package LinKit.AI
```

## Features

| Type | Purpose |
| --- | --- |
| `IAiChatClient` | Chat completion contract with messages, tool definitions and usage reporting; `CompleteStreamingAsync` streams content deltas (default implementation chunks the final reply, OpenAI-compatible provider parses SSE natively). |
| `OpenAiCompatibleChatClient` | Works with OpenAI, Azure OpenAI-compatible gateways, DeepSeek, Ollama, LM Studio, vLLM and similar `/chat/completions` endpoints, including tool calls and native `stream: true` SSE streaming (content deltas + fragmented tool-call chunks). |
| `LocalChatClient` | Deterministic offline provider. `ILocalAiPlanner` implementations can drive tool calls or produce grounded answers for demos/tests. |
| `IAiTool` / `IAiToolCatalog` | Executable tools exposed to the model. |
| `IAiAgent` / `AiAgent` | Runs the tool-calling loop (execute tools, feed results back, repeat up to `MaxToolIterations`). |
| `IAiEmbeddingGenerator` | Embedding contract. `HashingEmbeddingGenerator` is a deterministic offline lexical embedding; `OpenAiCompatibleEmbeddingGenerator` calls `/embeddings`. |
| `InMemoryVectorIndex` | Thread-safe document/chunk vector index with cosine search. |
| `AddLinKitAi` | Registers the provider selected by `LinKitAiOptions`, the vector index, tool catalog and agent. |

## Quick start

```csharp
builder.Services.AddLinKitAi(options =>
{
    // Local (default): no network, deterministic, uses ILocalAiPlanner when registered.
    // Remote: any OpenAI-compatible endpoint.
    options.Provider = "OpenAiCompatible";
    options.BaseUrl = "https://api.openai.com/v1"; // or http://localhost:11434/v1 for Ollama
    options.ApiKey = builder.Configuration["Ai:ApiKey"];
    options.ChatModel = "gpt-4o-mini";
    options.EmbeddingProvider = "Local"; // keep local hashing embeddings if no embedding model is configured
    options.MaxToolIterations = 6;
});

// Register domain tools as scoped services implementing IAiTool.
builder.Services.AddScoped<IAiTool, ListModulesTool>();

[/* scoped service */]
public sealed class AssistantService(IAiAgent agent)
{
    public async Task<string> AskAsync(string question, CancellationToken ct)
    {
        AiAgentResult result = await agent.RunAsync(
            new AiAgentRequest(
                question,
                SystemPrompt: "You are an enterprise assistant. Use tools for live data.",
                Context: "Relevant knowledge: ...",
                AllowedTools: ["list_modules"]
            ),
            ct
        );
        return result.Reply;
    }
}
```

## Local provider and deterministic tests

`LocalChatClient` tries every registered `ILocalAiPlanner` in order, then falls back to summarizing tool results or echoing the user message. A planner can request tools by returning an assistant message with `AiToolCall` items; on the next loop iteration the agent executes the tools and sends a `Tool` message back. This exercises the same production agent loop without a remote model.

```csharp
public sealed class KeywordPlanner : ILocalAiPlanner
{
    public bool TryRespond(AiChatRequest request, out AiChatResponse response)
    {
        AiMessage last = request.Messages[^1];
        if (last.Role == AiRole.User && last.Content.Contains("modules", StringComparison.OrdinalIgnoreCase))
        {
            response = new AiChatResponse(
                new AiMessage(AiRole.Assistant, string.Empty,
                    ToolCalls: [new AiToolCall("call_1", "list_modules", "{}")]),
                AiUsage.Zero, "Local", "local", "tool_calls");
            return true;
        }
        response = null!;
        return false;
    }
}
```

## Streaming

Call `CompleteStreamingAsync(request, onToken)` directly or pass `OnToken` on `AiAgentRequest`:

```csharp
var tokens = new List<string>();
AiChatResponse response = await client.CompleteStreamingAsync(
    new AiChatRequest([new AiMessage(AiRole.User, "Summarize the policy")]),
    delta =>
    {
        tokens.Add(delta);
        return ValueTask.CompletedTask;
    }
);
// response.Message.Content contains the full assistant reply after streaming finishes.
```

`OpenAiCompatibleChatClient` sends `stream: true` (with `stream_options.include_usage`) and parses `data:` SSE chunks, accumulating content and `tool_calls` fragments; providers that ignore streaming and return JSON are handled transparently. `LocalChatClient` and custom `IAiChatClient` implementations inherit the default method, which calls `CompleteAsync` and emits the final content in 24-character chunks.

## Tool calling

Tools describe their arguments with a JSON schema string:

```csharp
public sealed class GetCurrentTimeTool : IAiTool
{
    public string Name => "get_current_time";
    public string Description => "Returns the current UTC time.";
    public string ParametersJsonSchema => """{"type":"object","properties":{},"additionalProperties":false}""";

    public Task<string> ExecuteAsync(string argumentsJson, CancellationToken ct = default) =>
        Task.FromResult(DateTime.UtcNow.ToString("O"));
}
```

The agent records every invocation (name, arguments, result, success, duration), truncates large results to `MaxToolResultCharacters`, turns tool exceptions into error results instead of crashing the run, and rejects tools not present in `AllowedTools`.

## Embeddings and retrieval

```csharp
var embeddings = new HashingEmbeddingGenerator(512);
var index = new InMemoryVectorIndex();

float[] vector = await embeddings.EmbedAsync("Company travel policy");
index.ReplaceDocument("doc-1", [
    new VectorChunk("doc-1#0", "doc-1", "travel-policy.md", "Travel policy", "Book flights 14 days ahead.", vector)
]);

float[] query = await embeddings.EmbedAsync("How early should I book flights?");
IReadOnlyList<VectorSearchResult> hits = index.Search(query, topK: 3);
```

`HashingEmbeddingGenerator` folds diacritics and hashes unigrams and bigrams; it is lexical rather than semantic. For production retrieval switch `EmbeddingProvider` to `OpenAiCompatible`, or persist vectors in a database/vector store behind your own service.

## AOT and trimming

All HTTP DTOs are annotated for source-generated JSON (`AiJsonContext`), there is no reflection-based serialization, and the library is multi-targeted for `net8.0`, `net9.0`, `net10.0` and `net11.0`.

## License

MIT. See the [repository license](https://github.com/linhnq0520/LinKit/blob/main/LICENSE).
