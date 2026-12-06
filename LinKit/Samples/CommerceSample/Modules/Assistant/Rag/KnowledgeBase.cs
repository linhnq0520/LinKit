using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CommerceSample.Modules.Assistant.Rag;

/// <summary>One indexed passage of the knowledge base.</summary>
public sealed record KnowledgeChunk(int Id, string Source, string Title, string Text);

/// <summary>A chunk returned by a similarity search.</summary>
public sealed record RetrievedChunk(KnowledgeChunk Chunk, double Score);

/// <summary>RAG index over markdown documents shipped with the application.</summary>
public interface IKnowledgeBase
{
    /// <summary>Number of indexed chunks; 0 until the first successful index.</summary>
    int Count { get; }

    /// <summary>Builds the index on first use and reuses it afterwards.</summary>
    Task EnsureIndexedAsync(CancellationToken cancellationToken = default);

    /// <summary>Rebuilds the index from disk and swaps it atomically.</summary>
    Task<int> ReindexAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns the chunks most similar to the question.</summary>
    Task<IReadOnlyList<RetrievedChunk>> SearchAsync(
        string question,
        int topK,
        CancellationToken cancellationToken = default
    );
}

/// <summary>
/// In-memory vector index. Documents are chunked at startup, embedded once and searched with cosine similarity.
/// The sample keeps it in memory so it runs without extra infrastructure; a production deployment swaps this class
/// for pgvector, Qdrant or Azure AI Search behind the same <see cref="IKnowledgeBase"/> contract.
/// </summary>
public sealed class KnowledgeBase(
    IEmbeddingGenerator embeddings,
    IHostEnvironment environment,
    ILogger<KnowledgeBase> logger
) : IKnowledgeBase
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile Snapshot _snapshot = Snapshot.Empty;

    /// <inheritdoc/>
    public int Count => _snapshot.Chunks.Count;

    /// <inheritdoc/>
    public async Task EnsureIndexedAsync(CancellationToken cancellationToken = default)
    {
        if (_snapshot.Chunks.Count > 0)
            return;
        await ReindexAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<int> ReindexAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            IReadOnlyList<KnowledgeDocument> documents = LoadDocuments();
            var chunks = new List<KnowledgeChunk>();
            foreach (KnowledgeDocument document in documents)
            {
                foreach (KnowledgeChunk chunk in MarkdownChunker.Chunk(document, chunks.Count))
                    chunks.Add(chunk);
            }

            if (chunks.Count == 0)
            {
                logger.LogWarning("The assistant knowledge base is empty; check the Knowledge folder.");
                _snapshot = Snapshot.Empty;
                return 0;
            }

            IReadOnlyList<float[]> vectors = await embeddings.EmbedBatchAsync(
                chunks.Select(chunk => chunk.Text).ToArray(),
                cancellationToken
            );
            _snapshot = new Snapshot(chunks, vectors);
            logger.LogInformation(
                "Assistant knowledge base indexed {Chunks} chunks from {Documents} documents.",
                chunks.Count,
                documents.Count
            );
            return chunks.Count;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<RetrievedChunk>> SearchAsync(
        string question,
        int topK,
        CancellationToken cancellationToken = default
    )
    {
        await EnsureIndexedAsync(cancellationToken);
        Snapshot snapshot = _snapshot;
        if (snapshot.Chunks.Count == 0)
            return [];

        float[] query = await embeddings.EmbedAsync(question, cancellationToken);
        return snapshot
            .Chunks.Select(
                (chunk, index) => new RetrievedChunk(
                    chunk,
                    VectorMath.Cosine(query, snapshot.Vectors[index])
                )
            )
            .Where(result => result.Score > 0)
            .OrderByDescending(result => result.Score)
            .Take(Math.Max(1, topK))
            .ToArray();
    }

    private IReadOnlyList<KnowledgeDocument> LoadDocuments()
    {
        string[] candidates =
        [
            Path.Combine(environment.ContentRootPath, "Knowledge"),
            Path.Combine(AppContext.BaseDirectory, "Knowledge"),
        ];

        string? directory = candidates.FirstOrDefault(Directory.Exists);
        if (directory is null)
        {
            logger.LogWarning(
                "No Knowledge folder found. Looked in: {Candidates}.",
                string.Join(", ", candidates)
            );
            return [];
        }

        var documents = new List<KnowledgeDocument>();
        foreach (string file in Directory.EnumerateFiles(directory, "*.md", SearchOption.AllDirectories))
        {
            documents.Add(
                new KnowledgeDocument(
                    Source: Path.GetRelativePath(directory, file).Replace('\\', '/'),
                    Content: File.ReadAllText(file)
                )
            );
        }

        return documents;
    }

    private sealed record Snapshot(IReadOnlyList<KnowledgeChunk> Chunks, IReadOnlyList<float[]> Vectors)
    {
        public static readonly Snapshot Empty = new([], []);
    }
}

/// <summary>A source document before chunking.</summary>
public sealed record KnowledgeDocument(string Source, string Content);

/// <summary>
/// Splits markdown into overlapping passages that fit an embedding window. Headings become the chunk title and are
/// repeated in the embedded text so a question about a heading still retrieves the section.
/// </summary>
public static partial class MarkdownChunker
{
    private const int MaxCharacters = 700;
    private const int OverlapCharacters = 100;

    /// <summary>Chunks one document, continuing the identifier sequence from <paramref name="firstId"/>.</summary>
    public static IReadOnlyList<KnowledgeChunk> Chunk(KnowledgeDocument document, int firstId = 0)
    {
        string[] sections = SectionBreak().Split(document.Content);
        string documentTitle = document.Source;

        var chunks = new List<KnowledgeChunk>();
        string? sectionTitle = null;
        var buffer = new StringBuilder();

        void Flush()
        {
            string body = buffer.ToString().Trim();
            buffer.Clear();
            if (body.Length == 0)
                return;

            foreach (string part in SplitLongText(body))
            {
                string title = sectionTitle ?? documentTitle;
                chunks.Add(
                    new KnowledgeChunk(
                        firstId + chunks.Count,
                        document.Source,
                        title,
                        title + "\n" + part
                    )
                );
            }
        }

        foreach (string rawLine in sections)
        {
            string line = rawLine.Trim();
            if (line.Length == 0)
                continue;

            if (line.StartsWith('#'))
            {
                Flush();
                sectionTitle = line.TrimStart('#').Trim();
                continue;
            }

            if (buffer.Length > 0 && buffer.Length + line.Length > MaxCharacters)
                Flush();

            if (buffer.Length > 0)
                buffer.Append("\n\n");
            buffer.Append(line);
        }

        Flush();
        return chunks;
    }

    private static IEnumerable<string> SplitLongText(string text)
    {
        if (text.Length <= MaxCharacters)
        {
            yield return text;
            yield break;
        }

        int start = 0;
        while (start < text.Length)
        {
            int length = Math.Min(MaxCharacters, text.Length - start);
            int end = start + length;
            if (end < text.Length)
            {
                int boundary = text.LastIndexOfAny(['.', '!', '?', '\n'], end - 1, length / 2);
                if (boundary > start)
                    end = boundary + 1;
            }

            yield return text[start..end].Trim();
            start = Math.Max(end - OverlapCharacters, start + 1);
        }
    }

    [GeneratedRegex(@"\r?\n\s*\r?\n")]
    private static partial Regex SectionBreak();
}

/// <summary>Builds the RAG index at startup; a failure is logged instead of taking the host down.</summary>
public sealed class KnowledgeIndexHostedService(
    IKnowledgeBase knowledge,
    ILogger<KnowledgeIndexHostedService> logger
) : IHostedService
{
    /// <inheritdoc/>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await knowledge.EnsureIndexedAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The assistant knowledge base could not be indexed at startup.");
        }
    }

    /// <inheritdoc/>
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
