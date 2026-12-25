using System;
using System.Collections.Generic;
using System.Linq;

namespace LinKit.AI;

/// <summary>One embedded chunk stored in an <see cref="InMemoryVectorIndex"/>.</summary>
/// <param name="Id">Unique chunk identifier within the index.</param>
/// <param name="DocumentId">Identifier of the document the chunk belongs to.</param>
/// <param name="Source">Human readable source, for example a file name or URL.</param>
/// <param name="Title">Title of the document or section.</param>
/// <param name="Text">Chunk text.</param>
/// <param name="Vector">Embedding vector of <see cref="Text"/>.</param>
public sealed record VectorChunk(
    string Id,
    string DocumentId,
    string Source,
    string Title,
    string Text,
    float[] Vector
);

/// <summary>A chunk returned by <see cref="InMemoryVectorIndex.Search"/>.</summary>
/// <param name="Chunk">Matched chunk.</param>
/// <param name="Score">Cosine similarity in the range [-1, 1]; higher is closer.</param>
public sealed record VectorSearchResult(VectorChunk Chunk, double Score);

/// <summary>
/// Thread-safe in-memory vector store keyed by document. It is intentionally small and allocation-light so the
/// library can run offline and in tests; production deployments can persist the same chunks in a database and swap
/// this type for a vector database behind their own service.
/// </summary>
public sealed class InMemoryVectorIndex
{
    private readonly object _gate = new();
    private readonly Dictionary<string, List<VectorChunk>> _documents = new(StringComparer.Ordinal);
    private VectorChunk[] _snapshot = [];

    /// <summary>Number of chunks currently indexed.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
                return _snapshot.Length;
        }
    }

    /// <summary>Replaces every chunk of one document atomically.</summary>
    /// <param name="documentId">Document identifier.</param>
    /// <param name="chunks">Chunks of the document.</param>
    public void ReplaceDocument(string documentId, IEnumerable<VectorChunk> chunks)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        ArgumentNullException.ThrowIfNull(chunks);

        lock (_gate)
        {
            _documents[documentId] = chunks.ToList();
            Rebuild();
        }
    }

    /// <summary>Removes all chunks of one document.</summary>
    /// <param name="documentId">Document identifier.</param>
    /// <returns><see langword="true"/> when the document existed.</returns>
    public bool RemoveDocument(string documentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);

        lock (_gate)
        {
            bool removed = _documents.Remove(documentId);
            if (removed)
                Rebuild();
            return removed;
        }
    }

    /// <summary>Removes every chunk from the index.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _documents.Clear();
            _snapshot = [];
        }
    }

    /// <summary>Returns the chunks most similar to a query embedding.</summary>
    /// <param name="queryEmbedding">Query vector; must match the dimensions of the indexed vectors.</param>
    /// <param name="topK">Maximum number of results.</param>
    /// <returns>Matches ordered by descending similarity; chunks with non-positive similarity are omitted.</returns>
    public IReadOnlyList<VectorSearchResult> Search(float[] queryEmbedding, int topK)
    {
        ArgumentNullException.ThrowIfNull(queryEmbedding);
        if (topK <= 0)
            return [];

        VectorChunk[] snapshot;
        lock (_gate)
            snapshot = _snapshot;

        if (snapshot.Length == 0)
            return [];

        var results = new List<VectorSearchResult>(Math.Min(topK, snapshot.Length));
        foreach (VectorChunk chunk in snapshot)
        {
            double score = VectorMath.Cosine(queryEmbedding, chunk.Vector);
            if (score > 0)
                results.Add(new VectorSearchResult(chunk, score));
        }

        return results
            .OrderByDescending(result => result.Score)
            .Take(topK)
            .ToArray();
    }

    private void Rebuild()
    {
        var all = new List<VectorChunk>();
        foreach (List<VectorChunk> chunks in _documents.Values)
            all.AddRange(chunks);
        _snapshot = all.ToArray();
    }
}

/// <summary>Vector helpers shared by embeddings, the index and tests.</summary>
public static class VectorMath
{
    /// <summary>Computes cosine similarity; returns 0 when either vector is empty or dimensions differ.</summary>
    /// <param name="left">First vector.</param>
    /// <param name="right">Second vector.</param>
    /// <returns>Cosine similarity in the range [-1, 1].</returns>
    public static double Cosine(float[] left, float[] right)
    {
        if (left.Length == 0 || left.Length != right.Length)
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
