using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LinKit.AI.Providers;

/// <summary>
/// Deterministic offline embedding generator: hashes unigrams and bigrams of normalized tokens into a fixed-size
/// vector and L2-normalizes it. It is lexical rather than semantic, but it gives stable retrieval with no API key,
/// which makes tests and local development deterministic.
/// </summary>
public sealed class HashingEmbeddingGenerator : IAiEmbeddingGenerator
{
    private readonly int _dimensions;

    /// <summary>Initializes the generator.</summary>
    /// <param name="dimensions">Vector size; defaults to 512.</param>
    public HashingEmbeddingGenerator(int dimensions = 512)
    {
        if (dimensions < 8)
            throw new ArgumentOutOfRangeException(nameof(dimensions), "Dimensions must be at least 8.");
        _dimensions = dimensions;
    }

    /// <inheritdoc/>
    public int Dimensions => _dimensions;

    /// <inheritdoc/>
    public Task<float[]> EmbedAsync(string text, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Embed(text));
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<float[]>> EmbedBatchAsync(
        IReadOnlyList<string> texts,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(texts);
        cancellationToken.ThrowIfCancellationRequested();

        var vectors = new float[texts.Count][];
        for (int i = 0; i < texts.Count; i++)
            vectors[i] = Embed(texts[i]);
        return Task.FromResult<IReadOnlyList<float[]>>(vectors);
    }

    /// <summary>Computes the embedding of one text.</summary>
    /// <param name="text">Text to embed.</param>
    /// <returns>L2-normalized vector of <see cref="Dimensions"/> components.</returns>
    public float[] Embed(string text)
    {
        var vector = new float[_dimensions];
        if (string.IsNullOrWhiteSpace(text))
            return vector;

        string[] tokens = Tokenize(text);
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

    private void Add(float[] vector, string feature, float weight)
    {
        // FNV-1a is stable across processes, unlike string.GetHashCode.
        uint hash = 2166136261;
        foreach (char character in feature)
        {
            hash ^= character;
            hash *= 16777619;
        }

        int index = (int)(hash % (uint)_dimensions);
        vector[index] += (hash & 0x80000000) == 0 ? weight : -weight;
    }

    private static string[] Tokenize(string text)
    {
        string normalized = text.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(normalized.Length);
        char previous = '\0';

        foreach (char character in normalized)
        {
            UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(character);
            if (category == UnicodeCategory.NonSpacingMark)
                continue;

            if (char.IsLetterOrDigit(character))
            {
                builder.Append(char.ToLowerInvariant(character));
                previous = character;
            }
            else if (previous != ' ' && builder.Length > 0)
            {
                builder.Append(' ');
                previous = ' ';
            }
        }

        return builder
            .ToString()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
}
