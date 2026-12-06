using LinKit.Core.Cqrs;
using LinKit.Core.Endpoints;

namespace CommerceSample.Modules.Assistant.Contracts;

/// <summary>Question asked by a user. The tenant comes from <c>x-tenant-id</c>, never from the body.</summary>
[HttpPost("chat", Summary = "Ask the commerce assistant (RAG + order lookup)")]
public sealed record AskAssistantQuery(string Message, Guid? OrderId = null) : IQuery<ChatResponse>;

/// <summary>Rebuilds the knowledge index from the markdown files in <c>Knowledge/</c>.</summary>
[HttpPost("reindex", Summary = "Rebuild the assistant knowledge index", AsParameters = true)]
public sealed record ReindexKnowledgeCommand : ICommand<int>;

/// <summary>Answer returned to the caller together with the sources it was grounded on.</summary>
public sealed record ChatResponse(
    string Answer,
    IReadOnlyList<Citation> Citations,
    bool UsedOrderData
);

/// <summary>One grounding source shown to the user.</summary>
public sealed record Citation(string Source, string Title, string Snippet);
