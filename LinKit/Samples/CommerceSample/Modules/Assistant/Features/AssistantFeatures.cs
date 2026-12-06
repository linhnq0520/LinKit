using CommerceSample.Modules.Assistant.Contracts;
using CommerceSample.Modules.Assistant.Rag;
using LinKit.Core.Cqrs;
using LinKit.Core.Results;
using LinKit.Core.Validation;

namespace CommerceSample.Modules.Assistant.Features;

/// <summary>Answers a question with order tools, live catalog data and RAG passages.</summary>
public sealed class AskAssistantHandler(AssistantService assistant)
    : IQueryHandler<AskAssistantQuery, ChatResponse>
{
    public Task<ChatResponse> HandleAsync(
        AskAssistantQuery request,
        CancellationToken cancellationToken = default
    ) => assistant.AskAsync(request, cancellationToken);
}

/// <summary>Validates and bounds the message before it reaches an embedding or chat provider.</summary>
public sealed class AskAssistantValidator : IValidator<AskAssistantQuery>
{
    public IEnumerable<ValidationError> Validate(AskAssistantQuery instance)
    {
        if (string.IsNullOrWhiteSpace(instance.Message))
            yield return new(nameof(instance.Message), "A question is required.");

        if (instance.Message.Length > 2_000)
            yield return new(nameof(instance.Message), "The question must be at most 2000 characters.");
    }
}

/// <summary>Rebuilds the markdown knowledge index without restarting the application.</summary>
public sealed class ReindexKnowledgeHandler(IKnowledgeBase knowledge)
    : ICommandHandler<ReindexKnowledgeCommand, int>
{
    public Task<int> HandleAsync(
        ReindexKnowledgeCommand request,
        CancellationToken cancellationToken = default
    ) => knowledge.ReindexAsync(cancellationToken);
}
