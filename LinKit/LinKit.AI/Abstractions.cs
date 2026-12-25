using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace LinKit.AI;

/// <summary>Role of a message sent to or returned by a chat model.</summary>
public enum AiRole
{
    /// <summary>Instruction that frames the conversation.</summary>
    System,

    /// <summary>Message written by the end user.</summary>
    User,

    /// <summary>Message produced by the model.</summary>
    Assistant,

    /// <summary>Result of a tool invocation returned to the model.</summary>
    Tool,
}

/// <summary>A tool invocation requested by the model.</summary>
/// <param name="Id">Provider-assigned call identifier.</param>
/// <param name="Name">Registered tool name.</param>
/// <param name="ArgumentsJson">JSON object with the tool arguments.</param>
public sealed record AiToolCall(string Id, string Name, string ArgumentsJson);

/// <summary>One message in a chat completion request or response.</summary>
/// <param name="Role">Author role of the message.</param>
/// <param name="Content">Text content; empty for an assistant message that only requests tools.</param>
/// <param name="ToolCallId">Call identifier when <see cref="Role"/> is <see cref="AiRole.Tool"/>.</param>
/// <param name="Name">Optional tool or participant name.</param>
/// <param name="ToolCalls">Tool calls requested by the assistant.</param>
public sealed record AiMessage(
    AiRole Role,
    string Content,
    string? ToolCallId = null,
    string? Name = null,
    IReadOnlyList<AiToolCall>? ToolCalls = null
);

/// <summary>Tool exposed to the model during a chat completion.</summary>
/// <param name="Name">Unique tool name.</param>
/// <param name="Description">Human readable description that helps the model decide when to call the tool.</param>
/// <param name="ParametersJsonSchema">JSON schema describing the arguments object.</param>
public sealed record AiToolDefinition(string Name, string Description, string ParametersJsonSchema);

/// <summary>Request passed to an <see cref="IAiChatClient"/>.</summary>
/// <param name="Messages">Conversation messages in chronological order.</param>
/// <param name="Tools">Optional tools the model may call.</param>
/// <param name="Model">Optional model override; provider default is used when omitted.</param>
/// <param name="Temperature">Optional sampling temperature.</param>
/// <param name="MaxTokens">Optional completion token limit.</param>
public sealed record AiChatRequest(
    IReadOnlyList<AiMessage> Messages,
    IReadOnlyList<AiToolDefinition>? Tools = null,
    string? Model = null,
    double? Temperature = null,
    int? MaxTokens = null
);

/// <summary>Token accounting reported by the provider.</summary>
/// <param name="PromptTokens">Tokens consumed by the prompt.</param>
/// <param name="CompletionTokens">Tokens produced in the completion.</param>
public sealed record AiUsage(int PromptTokens, int CompletionTokens)
{
    /// <summary>Total tokens; equal to <see cref="PromptTokens"/> plus <see cref="CompletionTokens"/>.</summary>
    public int TotalTokens => PromptTokens + CompletionTokens;

    /// <summary>An empty usage record, used when a provider does not report token counts.</summary>
    public static AiUsage Zero { get; } = new(0, 0);
}

/// <summary>Response returned by an <see cref="IAiChatClient"/>.</summary>
/// <param name="Message">Assistant message, possibly carrying tool calls.</param>
/// <param name="Usage">Token usage reported by the provider.</param>
/// <param name="Provider">Provider name that produced the response.</param>
/// <param name="Model">Model name that produced the response.</param>
/// <param name="FinishReason">Optional provider finish reason.</param>
public sealed record AiChatResponse(
    AiMessage Message,
    AiUsage Usage,
    string Provider,
    string Model,
    string? FinishReason = null
);

/// <summary>Provider-agnostic chat completion client.</summary>
public interface IAiChatClient
{
    /// <summary>Stable provider name, for example <c>Local</c> or <c>OpenAiCompatible</c>.</summary>
    string Provider { get; }

    /// <summary>Default model name used when a request does not override it.</summary>
    string Model { get; }

    /// <summary>Executes one chat completion call.</summary>
    /// <param name="request">Messages, tools and sampling options.</param>
    /// <param name="cancellationToken">Token used to cancel the provider call.</param>
    /// <returns>The model response.</returns>
    Task<AiChatResponse> CompleteAsync(AiChatRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes one chat completion call and streams assistant content deltas through <paramref name="onToken"/>.
    /// Providers that support server-sent event streaming override this method to forward tokens as they arrive;
    /// the default implementation calls <see cref="CompleteAsync"/> and emits the final content in chunks.
    /// </summary>
    /// <param name="request">Messages, tools and sampling options.</param>
    /// <param name="onToken">Optional callback invoked for each content delta in order.</param>
    /// <param name="cancellationToken">Token used to cancel the provider call.</param>
    /// <returns>The complete model response after streaming finishes.</returns>
    async Task<AiChatResponse> CompleteStreamingAsync(
        AiChatRequest request,
        Func<string, ValueTask>? onToken = null,
        CancellationToken cancellationToken = default
    )
    {
        AiChatResponse response = await CompleteAsync(request, cancellationToken).ConfigureAwait(false);
        if (onToken is not null && !string.IsNullOrEmpty(response.Message.Content))
        {
            const int chunkSize = 24;
            string content = response.Message.Content;
            for (int offset = 0; offset < content.Length; offset += chunkSize)
            {
                string delta = content.Substring(offset, Math.Min(chunkSize, content.Length - offset));
                await onToken(delta).ConfigureAwait(false);
            }
        }
        return response;
    }
}

/// <summary>Provider-agnostic text embedding generator.</summary>
public interface IAiEmbeddingGenerator
{
    /// <summary>Length of every vector produced by this generator.</summary>
    int Dimensions { get; }

    /// <summary>Embeds one text.</summary>
    /// <param name="text">Text to embed.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>Embedding vector.</returns>
    Task<float[]> EmbedAsync(string text, CancellationToken cancellationToken = default);

    /// <summary>Embeds a batch of texts preserving input order.</summary>
    /// <param name="texts">Texts to embed.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>One embedding vector per input text.</returns>
    Task<IReadOnlyList<float[]>> EmbedBatchAsync(
        IReadOnlyList<string> texts,
        CancellationToken cancellationToken = default
    );
}

/// <summary>Executable tool that an <see cref="IAiAgent"/> can invoke on behalf of the model.</summary>
public interface IAiTool
{
    /// <summary>Unique tool name; must match the name sent to the model.</summary>
    string Name { get; }

    /// <summary>Description used by the model to decide when to call the tool.</summary>
    string Description { get; }

    /// <summary>JSON schema of the arguments object accepted by <see cref="ExecuteAsync"/>.</summary>
    string ParametersJsonSchema { get; }

    /// <summary>Executes the tool with the JSON arguments produced by the model.</summary>
    /// <param name="argumentsJson">JSON object with the tool arguments; may be empty.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>Text result returned to the model.</returns>
    Task<string> ExecuteAsync(string argumentsJson, CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional hook used by <see cref="Providers.LocalChatClient"/> to emulate a model without network access. Applications
/// register planners that inspect the request and either request tools or produce a deterministic answer.
/// </summary>
public interface ILocalAiPlanner
{
    /// <summary>Attempts to answer a chat request locally.</summary>
    /// <param name="request">The chat request.</param>
    /// <param name="response">The planned response when the method returns <see langword="true"/>.</param>
    /// <returns><see langword="true"/> when the planner produced a response.</returns>
    bool TryRespond(AiChatRequest request, out AiChatResponse response);
}

/// <summary>Exception raised when a remote AI provider fails or returns an invalid payload.</summary>
public class AiProviderException : Exception
{
    /// <summary>Initializes an exception with a message.</summary>
    /// <param name="message">Failure description.</param>
    public AiProviderException(string message)
        : base(message) { }

    /// <summary>Initializes an exception with a message and inner exception.</summary>
    /// <param name="message">Failure description.</param>
    /// <param name="innerException">Underlying exception.</param>
    public AiProviderException(string message, Exception innerException)
        : base(message, innerException) { }
}
