namespace CommerceSample.Modules.Assistant;

/// <summary>
/// Configuration of the RAG assistant. The default <c>Local</c> provider keeps the sample offline: embeddings are
/// hashed token vectors and answers are extractive. Switch to <c>OpenAiCompatible</c> for OpenAI, Ollama or LM Studio.
/// </summary>
public sealed class AssistantOptions
{
    /// <summary>Configuration section bound by <see cref="AssistantModule"/>.</summary>
    public const string SectionName = "Assistant";

    /// <summary><c>Local</c> or <c>OpenAiCompatible</c>.</summary>
    public string Provider { get; set; } = "Local";

    /// <summary>Provider used for embeddings; can stay <c>Local</c> while the chat provider is remote.</summary>
    public string EmbeddingProvider { get; set; } = "Local";

    /// <summary>OpenAI-compatible API root, for example <c>https://api.openai.com/v1</c>.</summary>
    public string BaseUrl { get; set; } = "https://api.openai.com/v1";

    /// <summary>Bearer token; empty for a local Ollama/LM Studio endpoint.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Chat model name.</summary>
    public string ChatModel { get; set; } = "gpt-4o-mini";

    /// <summary>Embedding model name.</summary>
    public string EmbeddingModel { get; set; } = "text-embedding-3-small";

    /// <summary>Number of chunks retrieved for one question.</summary>
    public int TopK { get; set; } = 4;

    /// <summary>Maximum number of context characters sent to a remote model.</summary>
    public int MaxContextCharacters { get; set; } = 4_000;

    /// <summary>Timeout for one provider call.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Whether chat completions are delegated to an OpenAI-compatible endpoint.</summary>
    public bool UsesRemoteChat =>
        string.Equals(Provider, "OpenAiCompatible", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether embeddings are delegated to an OpenAI-compatible endpoint.</summary>
    public bool UsesRemoteEmbeddings =>
        string.Equals(EmbeddingProvider, "OpenAiCompatible", StringComparison.OrdinalIgnoreCase);
}
