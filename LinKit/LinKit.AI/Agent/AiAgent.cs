using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LinKit.AI;

/// <summary>Catalog of tools available to the agent.</summary>
public interface IAiToolCatalog
{
    /// <summary>All registered tools.</summary>
    IReadOnlyList<IAiTool> Tools { get; }

    /// <summary>Finds a tool by name using ordinal comparison.</summary>
    /// <param name="name">Tool name.</param>
    /// <returns>The tool, or <see langword="null"/> when no tool has that name.</returns>
    IAiTool? Find(string name);
}

/// <summary>Default tool catalog built from the <see cref="IAiTool"/> registrations of the container.</summary>
public sealed class AiToolCatalog : IAiToolCatalog
{
    private readonly Dictionary<string, IAiTool> _byName;
    private readonly IAiTool[] _tools;

    /// <summary>Initializes the catalog.</summary>
    /// <param name="tools">Registered tools; later duplicates with the same name are ignored.</param>
    public AiToolCatalog(IEnumerable<IAiTool> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        _byName = new Dictionary<string, IAiTool>(StringComparer.Ordinal);
        var ordered = new List<IAiTool>();
        foreach (IAiTool tool in tools)
        {
            ArgumentNullException.ThrowIfNull(tool);
            if (string.IsNullOrWhiteSpace(tool.Name) || _byName.ContainsKey(tool.Name))
                continue;
            _byName[tool.Name] = tool;
            ordered.Add(tool);
        }
        _tools = ordered.ToArray();
    }

    /// <inheritdoc/>
    public IReadOnlyList<IAiTool> Tools => _tools;

    /// <inheritdoc/>
    public IAiTool? Find(string name) =>
        !string.IsNullOrWhiteSpace(name) && _byName.TryGetValue(name, out IAiTool? tool) ? tool : null;
}

/// <summary>Input of one <see cref="IAiAgent"/> run.</summary>
/// <param name="UserMessage">Latest user message.</param>
/// <param name="History">Optional prior conversation messages.</param>
/// <param name="SystemPrompt">Optional system prompt framing the conversation.</param>
/// <param name="Context">Optional extra grounding context appended to the system prompt.</param>
/// <param name="Model">Optional model override.</param>
/// <param name="Temperature">Optional sampling temperature.</param>
/// <param name="MaxTokens">Optional completion token limit.</param>
/// <param name="AllowedTools">Optional allowlist of tool names; all registered tools are available when omitted.</param>
/// <param name="OnToken">Optional callback receiving assistant content deltas as the provider streams them.</param>
public sealed record AiAgentRequest(
    string UserMessage,
    IReadOnlyList<AiMessage>? History = null,
    string? SystemPrompt = null,
    string? Context = null,
    string? Model = null,
    double? Temperature = null,
    int? MaxTokens = null,
    IReadOnlyList<string>? AllowedTools = null,
    Func<string, ValueTask>? OnToken = null
);

/// <summary>Trace of one tool invocation performed during an agent run.</summary>
/// <param name="Id">Provider call identifier.</param>
/// <param name="Name">Tool name.</param>
/// <param name="ArgumentsJson">Arguments supplied by the model.</param>
/// <param name="Result">Result returned to the model, when the execution finished.</param>
/// <param name="Succeeded">Whether the tool executed without throwing.</param>
/// <param name="DurationMs">Execution time in milliseconds.</param>
public sealed record AiAgentToolCall(
    string Id,
    string Name,
    string ArgumentsJson,
    string? Result,
    bool Succeeded,
    long DurationMs
);

/// <summary>Result of one <see cref="IAiAgent"/> run.</summary>
/// <param name="Message">Final assistant message.</param>
/// <param name="Reply">Text of the final assistant message.</param>
/// <param name="ToolCalls">Tool invocations performed during the run.</param>
/// <param name="NewMessages">Assistant and tool messages generated after the user message, in order.</param>
/// <param name="Usage">Accumulated token usage across all model calls.</param>
/// <param name="Provider">Provider that served the run.</param>
/// <param name="Model">Model that served the run.</param>
/// <param name="FinishReason">Finish reason of the final model call.</param>
/// <param name="Iterations">Number of model calls performed.</param>
public sealed record AiAgentResult(
    AiMessage Message,
    string Reply,
    IReadOnlyList<AiAgentToolCall> ToolCalls,
    IReadOnlyList<AiMessage> NewMessages,
    AiUsage Usage,
    string Provider,
    string Model,
    string? FinishReason,
    int Iterations
);

/// <summary>Runs a model with tool calling until it produces a final answer.</summary>
public interface IAiAgent
{
    /// <summary>Executes the agent loop for one user message.</summary>
    /// <param name="request">User message, history, prompt and tool selection.</param>
    /// <param name="cancellationToken">Token used to cancel the run.</param>
    /// <returns>The final answer, tool trace and accumulated usage.</returns>
    Task<AiAgentResult> RunAsync(
        AiAgentRequest request,
        CancellationToken cancellationToken = default
    );
}

/// <summary>
/// Default tool-calling agent. It sends the conversation to <see cref="IAiChatClient"/>, executes requested
/// <see cref="IAiTool"/> instances, feeds results back to the model and repeats until the model answers without tool
/// calls or <see cref="LinKitAiOptions.MaxToolIterations"/> is reached.
/// </summary>
public sealed class AiAgent(
    IAiChatClient chatClient,
    IAiToolCatalog toolCatalog,
    IOptions<LinKitAiOptions> options,
    ILogger<AiAgent>? logger = null
) : IAiAgent
{
    private readonly LinKitAiOptions _options = options?.Value ?? throw new ArgumentNullException(nameof(options));

    /// <inheritdoc/>
    public async Task<AiAgentResult> RunAsync(
        AiAgentRequest request,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.UserMessage))
            throw new ArgumentException("A user message is required.", nameof(request));

        int maxIterations = Math.Max(1, _options.MaxToolIterations);
        int maxToolChars = Math.Max(256, _options.MaxToolResultCharacters);

        IAiTool[] tools = SelectTools(request.AllowedTools);
        List<AiToolDefinition>? definitions = tools.Length == 0
            ? null
            : tools
                .Select(tool => new AiToolDefinition(
                    tool.Name,
                    tool.Description,
                    tool.ParametersJsonSchema
                ))
                .ToList();

        var messages = new List<AiMessage>();
        string? systemPrompt = ComposeSystemPrompt(request.SystemPrompt, request.Context);
        if (!string.IsNullOrWhiteSpace(systemPrompt))
            messages.Add(new AiMessage(AiRole.System, systemPrompt!));
        if (request.History is { Count: > 0 })
            messages.AddRange(request.History);
        messages.Add(new AiMessage(AiRole.User, request.UserMessage));

        var newMessages = new List<AiMessage>();
        var trace = new List<AiAgentToolCall>();
        int promptTokens = 0;
        int completionTokens = 0;
        string provider = chatClient.Provider;
        string model = chatClient.Model;
        string? finishReason = null;
        int iterations = 0;
        AiMessage finalMessage = new(AiRole.Assistant, string.Empty);

        while (iterations < maxIterations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            iterations++;

            AiChatRequest chatRequest = new(
                messages.ToArray(),
                definitions,
                request.Model,
                request.Temperature,
                request.MaxTokens
            );
            AiChatResponse response = request.OnToken is null
                ? await chatClient.CompleteAsync(chatRequest, cancellationToken).ConfigureAwait(false)
                : await chatClient
                    .CompleteStreamingAsync(chatRequest, request.OnToken, cancellationToken)
                    .ConfigureAwait(false);

            provider = response.Provider;
            model = response.Model;
            finishReason = response.FinishReason;
            promptTokens += response.Usage.PromptTokens;
            completionTokens += response.Usage.CompletionTokens;

            AiMessage assistant = response.Message;
            if (assistant.ToolCalls is not { Count: > 0 })
            {
                finalMessage = assistant;
                break;
            }

            messages.Add(assistant);
            newMessages.Add(assistant);

            foreach (AiToolCall call in assistant.ToolCalls)
            {
                cancellationToken.ThrowIfCancellationRequested();
                IAiTool? tool = toolCatalog.Find(call.Name);
                long started = Stopwatch.GetTimestamp();
                string result;
                bool succeeded;

                if (tool is null)
                {
                    result = $"Unknown tool '{call.Name}'.";
                    succeeded = false;
                }
                else
                {
                    try
                    {
                        result = await tool
                            .ExecuteAsync(call.ArgumentsJson, cancellationToken)
                            .ConfigureAwait(false);
                        if (string.IsNullOrEmpty(result))
                            result = "(no result)";
                        succeeded = true;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        result = $"Tool execution failed: {ex.Message}";
                        succeeded = false;
                        logger?.LogWarning(
                            ex,
                            "AI tool {ToolName} failed during agent run.",
                            call.Name
                        );
                    }
                }

                if (result.Length > maxToolChars)
                    result = result[..maxToolChars] + "\u2026[truncated]";

                long elapsedMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                trace.Add(new AiAgentToolCall(call.Id, call.Name, call.ArgumentsJson, result, succeeded, elapsedMs));

                var toolMessage = new AiMessage(
                    AiRole.Tool,
                    result,
                    ToolCallId: call.Id,
                    Name: call.Name
                );
                messages.Add(toolMessage);
                newMessages.Add(toolMessage);
            }

            if (iterations >= maxIterations)
            {
                finalMessage = new AiMessage(
                    AiRole.Assistant,
                    "The assistant reached the maximum number of tool iterations without a final answer."
                );
                break;
            }
        }

        if (finalMessage.ToolCalls is { Count: > 0 } || string.IsNullOrEmpty(finalMessage.Content) && iterations == 0)
        {
            finalMessage = new AiMessage(
                AiRole.Assistant,
                string.IsNullOrEmpty(finalMessage.Content)
                    ? "The assistant produced no answer."
                    : finalMessage.Content
            );
        }

        return new AiAgentResult(
            finalMessage,
            finalMessage.Content,
            trace,
            newMessages,
            new AiUsage(promptTokens, completionTokens),
            provider,
            model,
            finishReason,
            iterations
        );
    }

    private IAiTool[] SelectTools(IReadOnlyList<string>? allowedTools)
    {
        if (allowedTools is null)
            return toolCatalog.Tools.ToArray();

        var allowed = new HashSet<string>(allowedTools, StringComparer.Ordinal);
        return toolCatalog.Tools.Where(tool => allowed.Contains(tool.Name)).ToArray();
    }

    private static string? ComposeSystemPrompt(string? systemPrompt, string? context)
    {
        if (string.IsNullOrWhiteSpace(context))
            return systemPrompt;
        if (string.IsNullOrWhiteSpace(systemPrompt))
            return context;
        return systemPrompt + "\n\nContext:\n" + context;
    }
}
