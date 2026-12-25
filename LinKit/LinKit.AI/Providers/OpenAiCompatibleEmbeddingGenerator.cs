using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LinKit.AI.Providers;

/// <summary>Embedding generator for OpenAI-compatible <c>/embeddings</c> endpoints.</summary>
public sealed class OpenAiCompatibleEmbeddingGenerator : IAiEmbeddingGenerator
{
    private readonly HttpClient _httpClient;
    private readonly LinKitAiOptions _options;
    private readonly ILogger<OpenAiCompatibleEmbeddingGenerator>? _logger;
    private int _dimensions;

    /// <summary>Initializes the generator.</summary>
    /// <param name="httpClient">HTTP client used for provider calls.</param>
    /// <param name="options">AI options containing base URL, key and embedding model.</param>
    /// <param name="logger">Optional logger.</param>
    public OpenAiCompatibleEmbeddingGenerator(
        HttpClient httpClient,
        IOptions<LinKitAiOptions> options,
        ILogger<OpenAiCompatibleEmbeddingGenerator>? logger = null
    )
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        _logger = logger;
    }

    /// <inheritdoc/>
    public int Dimensions => _dimensions;

    /// <inheritdoc/>
    public async Task<float[]> EmbedAsync(
        string text,
        CancellationToken cancellationToken = default
    )
    {
        IReadOnlyList<float[]> vectors = await EmbedBatchAsync([text], cancellationToken)
            .ConfigureAwait(false);
        return vectors[0];
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<float[]>> EmbedBatchAsync(
        IReadOnlyList<string> texts,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(texts);
        if (texts.Count == 0)
            return [];

        var input = new string[texts.Count];
        for (int i = 0; i < texts.Count; i++)
            input[i] = texts[i] ?? string.Empty;

        string model = _options.EmbeddingModel;
        var payload = new OpenAiEmbeddingRequestDto { Model = model, Input = input };
        string body = JsonSerializer.Serialize(
            payload,
            AiJsonContext.Default.OpenAiEmbeddingRequestDto
        );

        string root = string.IsNullOrWhiteSpace(_options.BaseUrl)
            ? "https://api.openai.com/v1"
            : _options.BaseUrl.TrimEnd('/');
        using var message = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri(root + "/embeddings")
        )
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrWhiteSpace(_options.ApiKey))
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);

        HttpResponseMessage response;
        try
        {
            response = await _httpClient
                .SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new AiProviderException("The embedding provider could not be reached.", ex);
        }

        using (response)
        {
        string responseText = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string snippet = responseText.Length > 1_000 ? responseText[..1_000] : responseText;
            throw new AiProviderException(
                $"Embedding provider returned HTTP {(int)response.StatusCode}: {snippet}"
            );
        }

        OpenAiEmbeddingResponseDto? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize(
                responseText,
                AiJsonContext.Default.OpenAiEmbeddingResponseDto
            );
        }
        catch (JsonException ex)
        {
            throw new AiProviderException("Embedding provider returned invalid JSON.", ex);
        }

        if (parsed?.Data is null || parsed.Data.Count != texts.Count)
            throw new AiProviderException(
                $"Embedding provider returned {parsed?.Data?.Count ?? 0} vector(s) for {texts.Count} input(s)."
            );

        var ordered = new List<OpenAiEmbeddingDataDto>(parsed.Data);
        ordered.Sort((left, right) => left.Index.CompareTo(right.Index));
        var result = new float[ordered.Count][];
        for (int i = 0; i < ordered.Count; i++)
        {
            if (ordered[i].Embedding.Length == 0)
                throw new AiProviderException("Embedding provider returned an empty vector.");
            result[i] = ordered[i].Embedding;
            if (i == 0)
                _dimensions = result[i].Length;
        }

        _logger?.LogDebug(
            "OpenAiCompatible embeddings finished: model={Model}, count={Count}, dimensions={Dimensions}.",
            model,
            result.Length,
            _dimensions
        );
        return result;
        }
    }
}
