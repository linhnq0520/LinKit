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

/// <summary>
/// Chat client for any OpenAI-compatible <c>/chat/completions</c> endpoint: OpenAI, Azure OpenAI-compatible gateways,
/// DeepSeek, Ollama, LM Studio, vLLM and similar servers. Supports function/tool calling.
/// </summary>
public sealed class OpenAiCompatibleChatClient : IAiChatClient
{
    private static readonly JsonElement EmptyObject = CreateEmptyObject();

    private readonly HttpClient _httpClient;
    private readonly LinKitAiOptions _options;
    private readonly ILogger<OpenAiCompatibleChatClient>? _logger;

    /// <summary>Initializes the client.</summary>
    /// <param name="httpClient">HTTP client used for provider calls.</param>
    /// <param name="options">AI options containing base URL, key and model.</param>
    /// <param name="logger">Optional logger.</param>
    public OpenAiCompatibleChatClient(
        HttpClient httpClient,
        IOptions<LinKitAiOptions> options,
        ILogger<OpenAiCompatibleChatClient>? logger = null
    )
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        _logger = logger;
    }

    /// <inheritdoc/>
    public string Provider => "OpenAiCompatible";

    /// <inheritdoc/>
    public string Model => _options.ChatModel;

    /// <inheritdoc/>
    public async Task<AiChatResponse> CompleteAsync(
        AiChatRequest request,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Messages.Count == 0)
            throw new ArgumentException("At least one message is required.", nameof(request));

        string model = string.IsNullOrWhiteSpace(request.Model) ? _options.ChatModel : request.Model!;
        var payload = new OpenAiChatRequestDto
        {
            Model = model,
            Temperature = request.Temperature,
            MaxTokens = request.MaxTokens,
            Messages = MapMessages(request.Messages),
            Tools = MapTools(request.Tools),
        };

        string body = JsonSerializer.Serialize(payload, AiJsonContext.Default.OpenAiChatRequestDto);
        using var message = new HttpRequestMessage(HttpMethod.Post, BuildEndpoint("chat/completions"))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        ApplyAuthorization(message);

        HttpResponseMessage response = await SendAsync(message, cancellationToken).ConfigureAwait(false);
        using (response)
        {
        string responseText = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string snippet = responseText.Length > 1_000 ? responseText[..1_000] : responseText;
            throw new AiProviderException(
                $"AI provider returned HTTP {(int)response.StatusCode}: {snippet}"
            );
        }

        OpenAiChatResponseDto? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize(
                responseText,
                AiJsonContext.Default.OpenAiChatResponseDto
            );
        }
        catch (JsonException ex)
        {
            throw new AiProviderException("AI provider returned invalid JSON.", ex);
        }

        OpenAiChoiceDto? choice = parsed?.Choices?.Count > 0 ? parsed.Choices[0] : null;
        if (choice?.Message is null)
            throw new AiProviderException("AI provider returned no completion choices.");

        List<AiToolCall>? toolCalls = null;
        if (choice.Message.ToolCalls is { Count: > 0 })
        {
            toolCalls = new List<AiToolCall>(choice.Message.ToolCalls.Count);
            for (int i = 0; i < choice.Message.ToolCalls.Count; i++)
            {
                OpenAiToolCallDto call = choice.Message.ToolCalls[i];
                string callId = string.IsNullOrWhiteSpace(call.Id) ? $"call_{i}" : call.Id;
                string arguments = string.IsNullOrWhiteSpace(call.Function.Arguments)
                    ? "{}"
                    : call.Function.Arguments;
                toolCalls.Add(new AiToolCall(callId, call.Function.Name, arguments));
            }
        }

        var assistant = new AiMessage(
            AiRole.Assistant,
            choice.Message.Content ?? string.Empty,
            ToolCalls: toolCalls
        );
        var usage = new AiUsage(
            parsed!.Usage?.PromptTokens ?? 0,
            parsed.Usage?.CompletionTokens ?? 0
        );

        _logger?.LogDebug(
            "OpenAiCompatible completion finished: model={Model}, finish={FinishReason}, toolCalls={ToolCalls}.",
            model,
            choice.FinishReason,
            toolCalls?.Count ?? 0
        );

        return new AiChatResponse(assistant, usage, Provider, model, choice.FinishReason);
        }
    }

    /// <inheritdoc/>
    public async Task<AiChatResponse> CompleteStreamingAsync(
        AiChatRequest request,
        Func<string, ValueTask>? onToken = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Messages.Count == 0)
            throw new ArgumentException("At least one message is required.", nameof(request));

        string model = string.IsNullOrWhiteSpace(request.Model) ? _options.ChatModel : request.Model!;
        var payload = new OpenAiChatRequestDto
        {
            Model = model,
            Temperature = request.Temperature,
            MaxTokens = request.MaxTokens,
            Messages = MapMessages(request.Messages),
            Tools = MapTools(request.Tools),
            Stream = true,
            StreamOptions = new OpenAiStreamOptionsDto { IncludeUsage = true },
        };

        string body = JsonSerializer.Serialize(payload, AiJsonContext.Default.OpenAiChatRequestDto);
        using var message = new HttpRequestMessage(HttpMethod.Post, BuildEndpoint("chat/completions"))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        ApplyAuthorization(message);

        HttpResponseMessage response = await SendAsync(message, cancellationToken).ConfigureAwait(false);
        using (response)
        {
            string? mediaType = response.Content.Headers.ContentType?.MediaType;
            if (!response.IsSuccessStatusCode)
            {
                string errorText = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                string snippet = errorText.Length > 1_000 ? errorText[..1_000] : errorText;
                throw new AiProviderException($"AI provider returned HTTP {(int)response.StatusCode}: {snippet}");
            }

            if (!string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                // Some OpenAI-compatible servers ignore stream=true and return a regular completion payload.
                string responseText = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                AiChatResponse fallback = ParseResponse(responseText, model);
                if (onToken is not null)
                    await EmitContentAsync(fallback.Message.Content, onToken).ConfigureAwait(false);
                return fallback;
            }

            var content = new StringBuilder();
            var toolCalls = new SortedDictionary<int, StreamingToolCall>();
            string? finishReason = null;
            int promptTokens = 0;
            int completionTokens = 0;

            await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (true)
            {
                string? line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                    break;
                if (!line.StartsWith("data:", StringComparison.Ordinal))
                    continue;
                string data = line[5..].Trim();
                if (data.Length == 0)
                    continue;
                if (data == "[DONE]")
                    break;

                OpenAiChatStreamChunkDto? chunk;
                try
                {
                    chunk = JsonSerializer.Deserialize(data, AiJsonContext.Default.OpenAiChatStreamChunkDto);
                }
                catch (JsonException ex)
                {
                    throw new AiProviderException("AI provider returned an invalid stream chunk.", ex);
                }
                if (chunk is null)
                    continue;
                if (chunk.Usage is not null)
                {
                    promptTokens = chunk.Usage.PromptTokens;
                    completionTokens = chunk.Usage.CompletionTokens;
                }
                if (chunk.Choices is not { Count: > 0 })
                    continue;
                OpenAiStreamChoiceDto choice = chunk.Choices[0];
                if (!string.IsNullOrWhiteSpace(choice.FinishReason))
                    finishReason = choice.FinishReason;
                OpenAiStreamDeltaDto? delta = choice.Delta;
                if (delta is null)
                    continue;
                if (!string.IsNullOrEmpty(delta.Content))
                {
                    content.Append(delta.Content);
                    if (onToken is not null)
                        await onToken(delta.Content).ConfigureAwait(false);
                }
                if (delta.ToolCalls is { Count: > 0 })
                {
                    foreach (OpenAiStreamToolCallDto callDelta in delta.ToolCalls)
                    {
                        if (!toolCalls.TryGetValue(callDelta.Index, out StreamingToolCall? accumulator))
                        {
                            accumulator = new StreamingToolCall();
                            toolCalls[callDelta.Index] = accumulator;
                        }
                        if (!string.IsNullOrWhiteSpace(callDelta.Id))
                            accumulator.Id = callDelta.Id!;
                        if (callDelta.Function?.Name is { Length: > 0 } name)
                            accumulator.Name = accumulator.Name.Length == 0 ? name : accumulator.Name + name;
                        if (callDelta.Function?.Arguments is { Length: > 0 } arguments)
                            accumulator.Arguments.Append(arguments);
                    }
                }
            }

            List<AiToolCall>? parsedToolCalls = null;
            if (toolCalls.Count > 0)
            {
                parsedToolCalls = new List<AiToolCall>(toolCalls.Count);
                int index = 0;
                foreach (StreamingToolCall accumulator in toolCalls.Values)
                {
                    string callId = string.IsNullOrWhiteSpace(accumulator.Id) ? $"call_{index}" : accumulator.Id;
                    string arguments = accumulator.Arguments.Length == 0 ? "{}" : accumulator.Arguments.ToString();
                    parsedToolCalls.Add(new AiToolCall(callId, accumulator.Name, arguments));
                    index++;
                }
            }

            var assistant = new AiMessage(AiRole.Assistant, content.ToString(), ToolCalls: parsedToolCalls);
            var usage = new AiUsage(promptTokens, completionTokens);
            _logger?.LogDebug(
                "OpenAiCompatible streaming completion finished: model={Model}, finish={FinishReason}, toolCalls={ToolCalls}.",
                model,
                finishReason,
                parsedToolCalls?.Count ?? 0
            );
            return new AiChatResponse(assistant, usage, Provider, model, finishReason);
        }
    }

    private AiChatResponse ParseResponse(string responseText, string model)
    {
        OpenAiChatResponseDto? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize(
                responseText,
                AiJsonContext.Default.OpenAiChatResponseDto
            );
        }
        catch (JsonException ex)
        {
            throw new AiProviderException("AI provider returned invalid JSON.", ex);
        }

        OpenAiChoiceDto? choice = parsed?.Choices?.Count > 0 ? parsed.Choices[0] : null;
        if (choice?.Message is null)
            throw new AiProviderException("AI provider returned no completion choices.");

        List<AiToolCall>? toolCalls = null;
        if (choice.Message.ToolCalls is { Count: > 0 })
        {
            toolCalls = new List<AiToolCall>(choice.Message.ToolCalls.Count);
            for (int i = 0; i < choice.Message.ToolCalls.Count; i++)
            {
                OpenAiToolCallDto call = choice.Message.ToolCalls[i];
                string callId = string.IsNullOrWhiteSpace(call.Id) ? $"call_{i}" : call.Id;
                string arguments = string.IsNullOrWhiteSpace(call.Function.Arguments)
                    ? "{}"
                    : call.Function.Arguments;
                toolCalls.Add(new AiToolCall(callId, call.Function.Name, arguments));
            }
        }

        var assistant = new AiMessage(
            AiRole.Assistant,
            choice.Message.Content ?? string.Empty,
            ToolCalls: toolCalls
        );
        var usage = new AiUsage(
            parsed!.Usage?.PromptTokens ?? 0,
            parsed.Usage?.CompletionTokens ?? 0
        );
        return new AiChatResponse(assistant, usage, Provider, model, choice.FinishReason);
    }

    private static async Task EmitContentAsync(string? content, Func<string, ValueTask> onToken)
    {
        if (string.IsNullOrEmpty(content))
            return;
        const int chunkSize = 24;
        for (int offset = 0; offset < content.Length; offset += chunkSize)
        {
            string delta = content.Substring(offset, Math.Min(chunkSize, content.Length - offset));
            await onToken(delta).ConfigureAwait(false);
        }
    }

    private sealed class StreamingToolCall
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public StringBuilder Arguments { get; } = new();
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage message,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await _httpClient
                .SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new AiProviderException("The AI provider could not be reached.", ex);
        }
    }

    private Uri BuildEndpoint(string relativePath)
    {
        string root = string.IsNullOrWhiteSpace(_options.BaseUrl)
            ? "https://api.openai.com/v1"
            : _options.BaseUrl.TrimEnd('/');
        return new Uri(root + "/" + relativePath.TrimStart('/'));
    }

    private void ApplyAuthorization(HttpRequestMessage message)
    {
        if (!string.IsNullOrWhiteSpace(_options.ApiKey))
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);
    }

    private static List<OpenAiMessageDto> MapMessages(IReadOnlyList<AiMessage> messages)
    {
        var mapped = new List<OpenAiMessageDto>(messages.Count);
        foreach (AiMessage message in messages)
        {
            var dto = new OpenAiMessageDto
            {
                Role = message.Role switch
                {
                    AiRole.System => "system",
                    AiRole.User => "user",
                    AiRole.Assistant => "assistant",
                    AiRole.Tool => "tool",
                    _ => "user",
                },
                Content = message.Role == AiRole.Assistant && message.ToolCalls is { Count: > 0 }
                    ? (string.IsNullOrEmpty(message.Content) ? null : message.Content)
                    : message.Content,
                ToolCallId = message.ToolCallId,
                Name = message.Name,
            };

            if (message.ToolCalls is { Count: > 0 })
            {
                dto.ToolCalls = new List<OpenAiToolCallDto>(message.ToolCalls.Count);
                foreach (AiToolCall call in message.ToolCalls)
                {
                    dto.ToolCalls.Add(
                        new OpenAiToolCallDto
                        {
                            Id = call.Id,
                            Type = "function",
                            Function = new OpenAiFunctionCallDto
                            {
                                Name = call.Name,
                                Arguments = string.IsNullOrWhiteSpace(call.ArgumentsJson)
                                    ? "{}"
                                    : call.ArgumentsJson,
                            },
                        }
                    );
                }
            }

            mapped.Add(dto);
        }

        return mapped;
    }

    private static List<OpenAiToolDto>? MapTools(IReadOnlyList<AiToolDefinition>? tools)
    {
        if (tools is null || tools.Count == 0)
            return null;

        var mapped = new List<OpenAiToolDto>(tools.Count);
        foreach (AiToolDefinition tool in tools)
        {
            mapped.Add(
                new OpenAiToolDto
                {
                    Type = "function",
                    Function = new OpenAiToolFunctionDto
                    {
                        Name = tool.Name,
                        Description = tool.Description,
                        Parameters = ParseSchema(tool.ParametersJsonSchema),
                    },
                }
            );
        }

        return mapped;
    }

    private static JsonElement ParseSchema(string? schema)
    {
        if (string.IsNullOrWhiteSpace(schema))
            return EmptyObject;

        try
        {
            using JsonDocument document = JsonDocument.Parse(schema);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return EmptyObject;
        }
    }

    private static JsonElement CreateEmptyObject()
    {
        using JsonDocument document = JsonDocument.Parse("{}");
        return document.RootElement.Clone();
    }
}
