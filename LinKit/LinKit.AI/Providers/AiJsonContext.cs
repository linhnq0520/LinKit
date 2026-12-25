using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LinKit.AI.Providers;

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(OpenAiChatRequestDto))]
[JsonSerializable(typeof(OpenAiChatResponseDto))]
[JsonSerializable(typeof(OpenAiChatStreamChunkDto))]
[JsonSerializable(typeof(OpenAiEmbeddingRequestDto))]
[JsonSerializable(typeof(OpenAiEmbeddingResponseDto))]
internal sealed partial class AiJsonContext : JsonSerializerContext { }

internal sealed class OpenAiChatRequestDto
{
    [JsonPropertyName("model")]
    public string Model { get; set; } = string.Empty;

    [JsonPropertyName("messages")]
    public List<OpenAiMessageDto> Messages { get; set; } = [];

    [JsonPropertyName("temperature")]
    public double? Temperature { get; set; }

    [JsonPropertyName("max_tokens")]
    public int? MaxTokens { get; set; }

    [JsonPropertyName("tools")]
    public List<OpenAiToolDto>? Tools { get; set; }

    [JsonPropertyName("stream")]
    public bool? Stream { get; set; }

    [JsonPropertyName("stream_options")]
    public OpenAiStreamOptionsDto? StreamOptions { get; set; }
}

internal sealed class OpenAiStreamOptionsDto
{
    [JsonPropertyName("include_usage")]
    public bool IncludeUsage { get; set; }
}

internal sealed class OpenAiMessageDto
{
    [JsonPropertyName("role")]
    public string Role { get; set; } = string.Empty;

    [JsonPropertyName("content")]
    public string? Content { get; set; }

    [JsonPropertyName("tool_call_id")]
    public string? ToolCallId { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("tool_calls")]
    public List<OpenAiToolCallDto>? ToolCalls { get; set; }
}

internal sealed class OpenAiToolCallDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("type")]
    public string Type { get; set; } = "function";

    [JsonPropertyName("function")]
    public OpenAiFunctionCallDto Function { get; set; } = new();
}

internal sealed class OpenAiFunctionCallDto
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("arguments")]
    public string Arguments { get; set; } = "{}";
}

internal sealed class OpenAiToolDto
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "function";

    [JsonPropertyName("function")]
    public OpenAiToolFunctionDto Function { get; set; } = new();
}

internal sealed class OpenAiToolFunctionDto
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("parameters")]
    public JsonElement Parameters { get; set; }
}

internal sealed class OpenAiChatResponseDto
{
    [JsonPropertyName("choices")]
    public List<OpenAiChoiceDto>? Choices { get; set; }

    [JsonPropertyName("usage")]
    public OpenAiUsageDto? Usage { get; set; }
}

internal sealed class OpenAiChoiceDto
{
    [JsonPropertyName("message")]
    public OpenAiMessageDto? Message { get; set; }

    [JsonPropertyName("finish_reason")]
    public string? FinishReason { get; set; }
}

internal sealed class OpenAiChatStreamChunkDto
{
    [JsonPropertyName("choices")]
    public List<OpenAiStreamChoiceDto>? Choices { get; set; }

    [JsonPropertyName("usage")]
    public OpenAiUsageDto? Usage { get; set; }
}

internal sealed class OpenAiStreamChoiceDto
{
    [JsonPropertyName("delta")]
    public OpenAiStreamDeltaDto? Delta { get; set; }

    [JsonPropertyName("finish_reason")]
    public string? FinishReason { get; set; }
}

internal sealed class OpenAiStreamDeltaDto
{
    [JsonPropertyName("content")]
    public string? Content { get; set; }

    [JsonPropertyName("tool_calls")]
    public List<OpenAiStreamToolCallDto>? ToolCalls { get; set; }
}

internal sealed class OpenAiStreamToolCallDto
{
    [JsonPropertyName("index")]
    public int Index { get; set; }

    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("function")]
    public OpenAiStreamFunctionDto? Function { get; set; }
}

internal sealed class OpenAiStreamFunctionDto
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("arguments")]
    public string? Arguments { get; set; }
}

internal sealed class OpenAiUsageDto
{
    [JsonPropertyName("prompt_tokens")]
    public int PromptTokens { get; set; }

    [JsonPropertyName("completion_tokens")]
    public int CompletionTokens { get; set; }

    [JsonPropertyName("total_tokens")]
    public int TotalTokens { get; set; }
}

internal sealed class OpenAiEmbeddingRequestDto
{
    [JsonPropertyName("model")]
    public string Model { get; set; } = string.Empty;

    [JsonPropertyName("input")]
    public string[] Input { get; set; } = [];
}

internal sealed class OpenAiEmbeddingResponseDto
{
    [JsonPropertyName("data")]
    public List<OpenAiEmbeddingDataDto>? Data { get; set; }

    [JsonPropertyName("usage")]
    public OpenAiUsageDto? Usage { get; set; }
}

internal sealed class OpenAiEmbeddingDataDto
{
    [JsonPropertyName("embedding")]
    public float[] Embedding { get; set; } = [];

    [JsonPropertyName("index")]
    public int Index { get; set; }
}
