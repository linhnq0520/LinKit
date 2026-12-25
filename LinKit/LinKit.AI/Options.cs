using System;

namespace LinKit.AI;

/// <summary>Configuration for LinKit AI clients and the agent loop.</summary>
public sealed class LinKitAiOptions
{
    /// <summary>Chat provider: <c>Local</c> or <c>OpenAiCompatible</c>.</summary>
    public string Provider { get; set; } = "Local";

    /// <summary>OpenAI-compatible API root, for example <c>https://api.openai.com/v1</c>.</summary>
    public string BaseUrl { get; set; } = "https://api.openai.com/v1";

    /// <summary>Bearer token for the remote provider; empty for local endpoints such as Ollama.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Chat model used by the OpenAI-compatible provider.</summary>
    public string ChatModel { get; set; } = "gpt-4o-mini";

    /// <summary>Embedding provider: <c>Local</c> or <c>OpenAiCompatible</c>.</summary>
    public string EmbeddingProvider { get; set; } = "Local";

    /// <summary>Embedding model used by the OpenAI-compatible provider.</summary>
    public string EmbeddingModel { get; set; } = "text-embedding-3-small";

    /// <summary>Model name reported by the offline local provider.</summary>
    public string LocalModel { get; set; } = "enterprise-local";

    /// <summary>Timeout applied to provider HTTP calls.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Maximum number of model calls performed by one agent run.</summary>
    public int MaxToolIterations { get; set; } = 6;

    /// <summary>Maximum number of characters of a tool result passed back to the model.</summary>
    public int MaxToolResultCharacters { get; set; } = 8_000;

    /// <summary>Vector size of the deterministic hashing embedding generator.</summary>
    public int EmbeddingDimensions { get; set; } = 512;

    /// <summary>Whether the chat provider is an OpenAI-compatible endpoint.</summary>
    public bool UsesRemoteChat =>
        string.Equals(Provider, "OpenAiCompatible", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the embedding provider is an OpenAI-compatible endpoint.</summary>
    public bool UsesRemoteEmbeddings =>
        string.Equals(EmbeddingProvider, "OpenAiCompatible", StringComparison.OrdinalIgnoreCase);
}
