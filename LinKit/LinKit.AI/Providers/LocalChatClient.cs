using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace LinKit.AI.Providers;

/// <summary>
/// Deterministic offline chat client. Registered <see cref="ILocalAiPlanner"/> implementations can answer or request
/// tools; otherwise the client summarizes tool results that are already present or echoes the last user message.
/// It lets applications and tests exercise the full agent loop without an API key.
/// </summary>
public sealed class LocalChatClient : IAiChatClient
{
    private readonly LinKitAiOptions _options;
    private readonly IReadOnlyList<ILocalAiPlanner> _planners;

    /// <summary>Initializes the local client.</summary>
    /// <param name="options">AI options providing the local model name.</param>
    /// <param name="planners">Optional local planners tried in order before the built-in fallback.</param>
    public LocalChatClient(
        IOptions<LinKitAiOptions> options,
        IEnumerable<ILocalAiPlanner>? planners = null
    )
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        _planners = planners?.ToArray() ?? [];
    }

    /// <inheritdoc/>
    public string Provider => "Local";

    /// <inheritdoc/>
    public string Model => _options.LocalModel;

    /// <inheritdoc/>
    public Task<AiChatResponse> CompleteAsync(
        AiChatRequest request,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Messages.Count == 0)
            throw new ArgumentException("At least one message is required.", nameof(request));

        foreach (ILocalAiPlanner planner in _planners)
        {
            if (planner.TryRespond(request, out AiChatResponse planned))
            {
                return Task.FromResult(
                    planned with
                    {
                        Provider = Provider,
                        Model = string.IsNullOrWhiteSpace(request.Model) ? Model : request.Model!,
                    }
                );
            }
        }

        string reply = BuildFallbackReply(request.Messages);
        var response = new AiChatResponse(
            new AiMessage(AiRole.Assistant, reply),
            AiUsage.Zero,
            Provider,
            string.IsNullOrWhiteSpace(request.Model) ? Model : request.Model!,
            "stop"
        );
        return Task.FromResult(response);
    }

    private static string BuildFallbackReply(IReadOnlyList<AiMessage> messages)
    {
        AiMessage last = messages[^1];
        if (last.Role == AiRole.Tool)
        {
            var builder = new StringBuilder("Tool results:\n");
            foreach (AiMessage message in messages.Where(message => message.Role == AiRole.Tool))
            {
                string name = string.IsNullOrWhiteSpace(message.Name) ? "tool" : message.Name!;
                builder.Append("- ").Append(name).Append(": ").AppendLine(message.Content);
            }
            return builder.ToString().TrimEnd();
        }

        if (last.Role == AiRole.User)
        {
            return string.IsNullOrWhiteSpace(last.Content)
                ? "The local AI provider received an empty message."
                : $"Local AI provider (offline) received: {last.Content}";
        }

        return "The local AI provider finished without a response.";
    }
}
