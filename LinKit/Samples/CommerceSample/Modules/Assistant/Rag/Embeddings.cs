using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace CommerceSample.Modules.Assistant.Rag;

/// <summary>Provider that turns text into an embedding vector.</summary>
public interface IEmbeddingGenerator
{
    /// <summary>Embeds one text.</summary>
    Task<float[]> EmbedAsync(string text, CancellationToken cancellationToken = default);

    /// <summary>Embeds a batch, in the same order as the input.</summary>
    Task<IReadOnlyList<float[]>> EmbedBatchAsync(
        IReadOnlyList<string> texts,
        CancellationToken cancellationToken = default
    );
}

/// <summary>
/// Offline embedding provider: a hashed bag of unigrams and bigrams, L2-normalised. It is not a semantic LLM
/// embedding, but it gives deterministic lexical retrieval (with diacritic folding) and lets the sample run without
/// API keys. Production deployments switch <c>Assistant:EmbeddingProvider</c> to <c>OpenAiCompatible</c>.
/// </summary>
public sealed class HashingEmbeddingGenerator : IEmbeddingGenerator
{
    /// <summary>Vector size; large enough to keep collisions low for a small knowledge base.</summary>
    public const int Dimensions = 512;

    /// <inheritdoc/>
    public Task<float[]> EmbedAsync(string text, CancellationToken cancellationToken = default) =>
        Task.FromResult(Embed(text));

    /// <inheritdoc/>
    public Task<IReadOnlyList<float[]>> EmbedBatchAsync(
        IReadOnlyList<string> texts,
        CancellationToken cancellationToken = default
    ) =>
        Task.FromResult<IReadOnlyList<float[]>>(
            texts.Select(text => Embed(text)).ToArray()
        );

    /// <summary>Computes the deterministic embedding of one text.</summary>
    public static float[] Embed(string text)
    {
        var vector = new float[Dimensions];
        string[] tokens = TextTokenizer.Tokens(text);

        for (int i = 0; i < tokens.Length; i++)
        {
            Add(vector, "t:" + tokens[i], 1f);
            if (i + 1 < tokens.Length)
                Add(vector, "b:" + tokens[i] + "_" + tokens[i + 1], 0.5f);
        }

        double norm = 0;
        foreach (float value in vector)
            norm += value * value;
        if (norm > 0)
        {
            float scale = (float)(1.0 / Math.Sqrt(norm));
            for (int i = 0; i < vector.Length; i++)
                vector[i] *= scale;
        }

        return vector;
    }

    private static void Add(float[] vector, string feature, float weight)
    {
        // FNV-1a keeps the hash stable between processes, unlike string.GetHashCode.
        uint hash = 2166136261;
        foreach (char character in feature)
        {
            hash ^= character;
            hash *= 16777619;
        }

        int index = (int)(hash % Dimensions);
        vector[index] += (hash & 0x80000000) == 0 ? weight : -weight;
    }
}

/// <summary>Cosine similarity helpers for L2-normalised vectors.</summary>
public static class VectorMath
{
    /// <summary>Returns the cosine similarity of two vectors; 0 when either vector is empty.</summary>
    public static double Cosine(float[] left, float[] right)
    {
        if (left.Length != right.Length)
            return 0;

        double dot = 0;
        double leftNorm = 0;
        double rightNorm = 0;
        for (int i = 0; i < left.Length; i++)
        {
            dot += left[i] * right[i];
            leftNorm += left[i] * left[i];
            rightNorm += right[i] * right[i];
        }

        if (leftNorm == 0 || rightNorm == 0)
            return 0;
        return dot / (Math.Sqrt(leftNorm) * Math.Sqrt(rightNorm));
    }
}

/// <summary>Normalises and tokenises multilingual (including Vietnamese) text.</summary>
public static class TextTokenizer
{
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "la", "cua", "va", "co", "cho", "toi", "minh", "the", "nao", "khi", "o", "trong", "voi", "duoc",
        "khong", "mot", "cac", "nhung", "ban", "can", "hoi", "ve", "gi", "thi", "ma", "nhu", "de", "tu",
        "den", "se", "da", "dang", "bi", "boi", "tai", "sao", "ay", "no", "ho", "chung", "vay",
        "a", "an", "and", "or", "of", "to", "in", "is", "are", "for", "with", "on", "at", "by",
    };

    /// <summary>Splits text into lower-case, diacritic-folded alphanumeric tokens without stop words.</summary>
    public static string[] Tokens(string text)
    {
        string folded = Fold(text);
        var tokens = new List<string>();
        var current = new StringBuilder();

        foreach (char character in folded)
        {
            if (char.IsLetterOrDigit(character))
            {
                current.Append(character);
            }
            else if (current.Length > 0)
            {
                AddToken(tokens, current.ToString());
                current.Clear();
            }
        }

        if (current.Length > 0)
            AddToken(tokens, current.ToString());

        return tokens.ToArray();
    }

    /// <summary>Lower-cases and removes diacritics so "đơn hàng" and "don hang" tokenise the same.</summary>
    public static string Fold(string text)
    {
        string decomposed = text.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (char character in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark)
                continue;
            char lower = char.ToLowerInvariant(character);
            builder.Append(lower == 'đ' ? 'd' : lower);
        }
        return builder.ToString();
    }

    private static void AddToken(ICollection<string> tokens, string token)
    {
        if (token.Length < 2 || StopWords.Contains(token))
            return;
        tokens.Add(token);
    }
}

/// <summary>Embeddings from any OpenAI-compatible <c>/embeddings</c> endpoint (OpenAI, Ollama, LM Studio).</summary>
public sealed class OpenAiCompatibleEmbeddingGenerator(
    IHttpClientFactory httpClientFactory,
    IOptions<AssistantOptions> options
) : IEmbeddingGenerator
{
    /// <inheritdoc/>
    public async Task<float[]> EmbedAsync(
        string text,
        CancellationToken cancellationToken = default
    )
    {
        IReadOnlyList<float[]> vectors = await EmbedBatchAsync([text], cancellationToken);
        return vectors[0];
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<float[]>> EmbedBatchAsync(
        IReadOnlyList<string> texts,
        CancellationToken cancellationToken = default
    )
    {
        if (texts.Count == 0)
            return [];

        AssistantOptions settings = options.Value;
        using HttpClient client = httpClientFactory.CreateClient("assistant");
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"{settings.BaseUrl.TrimEnd('/')}/embeddings"
        );
        if (!string.IsNullOrWhiteSpace(settings.ApiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
        request.Content = JsonContent.Create(new { model = settings.EmbeddingModel, input = texts });

        using HttpResponseMessage response = await client.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();

        using JsonDocument document = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(cancellationToken)
        );
        var vectors = new List<float[]>(texts.Count);
        foreach (JsonElement item in document.RootElement.GetProperty("data").EnumerateArray())
        {
            float[] vector = item.GetProperty("embedding")
                .EnumerateArray()
                .Select(value => value.GetSingle())
                .ToArray();
            vectors.Add(vector);
        }

        if (vectors.Count != texts.Count)
            throw new InvalidOperationException(
                $"The embedding provider returned {vectors.Count} vectors for {texts.Count} inputs."
            );
        return vectors;
    }
}
