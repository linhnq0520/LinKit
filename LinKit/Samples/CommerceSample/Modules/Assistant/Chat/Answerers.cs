using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using CommerceSample.Modules.Catalog.Contracts;
using CommerceSample.Modules.Assistant.Rag;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CommerceSample.Modules.Assistant.Chat;

/// <summary>Grounding material collected for one question.</summary>
public sealed record AssistantContext(
    string Question,
    IReadOnlyList<RetrievedChunk> Chunks,
    IReadOnlyList<ProductSnapshot> Products
);

/// <summary>Turns retrieved context into a user-facing answer.</summary>
public interface IAssistantAnswerer
{
    /// <summary>Answers <paramref name="context"/> using only the supplied material.</summary>
    Task<string> AnswerAsync(
        AssistantContext context,
        CancellationToken cancellationToken = default
    );
}

/// <summary>
/// Offline answerer: returns the best retrieved passage and/or live catalog rows. This is extractive, not generative,
/// which keeps the sample deterministic and makes the RAG plumbing visible without an API key.
/// </summary>
public sealed class LocalAssistantAnswerer : IAssistantAnswerer
{
    public Task<string> AnswerAsync(
        AssistantContext context,
        CancellationToken cancellationToken = default
    )
    {
        if (context.Products.Count > 0)
            return Task.FromResult(AnswerWithProducts(context));

        if (context.Chunks.Count > 0)
            return Task.FromResult(AnswerFromChunks(context.Chunks));

        return Task.FromResult(
            "Tôi chưa tìm thấy thông tin phù hợp trong kho tri thức. Bạn có thể hỏi về đơn hàng "
                + "(kèm mã đơn hoặc email), sản phẩm, giao hàng, đổi trả hoặc thanh toán."
        );
    }

    /// <summary>
    /// Extractive answer over the top passages. Including more than the single best passage matters for questions
    /// such as "giao hàng mất bao lâu": the policy file has separate price and time sections, and the best lexical
    /// match is not always the section that contains the requested detail.
    /// </summary>
    private static string AnswerFromChunks(IReadOnlyList<RetrievedChunk> chunks)
    {
        var builder = new StringBuilder();
        string? lastSource = null;
        int used = 0;

        foreach (RetrievedChunk result in chunks.Take(3))
        {
            if (used > 1_200)
                break;

            string text = Trim(result.Chunk.Text, 700);
            if (builder.Length > 0)
                builder.AppendLine().AppendLine();

            if (!string.Equals(lastSource, result.Chunk.Source, StringComparison.Ordinal))
            {
                builder.Append("Nguồn: ").AppendLine(result.Chunk.Source);
                lastSource = result.Chunk.Source;
            }

            builder.Append(text);
            used += text.Length;
        }

        return builder.ToString().TrimEnd();
    }

    private static string AnswerWithProducts(AssistantContext context)
    {
        var builder = new StringBuilder("Sản phẩm phù hợp trong catalog hiện tại:\n");
        foreach (ProductSnapshot product in context.Products)
        {
            builder.Append("- ")
                .Append(product.Name)
                .Append(": ")
                .Append(product.Price.ToString("0.##", CultureInfo.InvariantCulture))
                .Append(", còn ")
                .Append(product.Stock)
                .Append(" trong kho (mã ")
                .Append(product.Id)
                .Append(").\n");
        }

        if (context.Chunks.Count > 0)
        {
            builder.Append("\nThông tin tham khảo từ ")
                .Append(context.Chunks[0].Chunk.Source)
                .Append(":\n")
                .Append(Trim(context.Chunks[0].Chunk.Text, 500));
        }

        return builder.ToString().TrimEnd();
    }

    private static string Trim(string text, int max) =>
        text.Length <= max ? text : text[..max].TrimEnd() + "…";
}

/// <summary>
/// Remote answerer for any OpenAI-compatible <c>/chat/completions</c> endpoint. It falls back to the local answerer
/// when the provider is unreachable, so a chat request never fails because an LLM is temporarily down.
/// </summary>
public sealed class OpenAiCompatibleAnswerer(
    IHttpClientFactory httpClientFactory,
    IOptions<AssistantOptions> options,
    LocalAssistantAnswerer fallback,
    ILogger<OpenAiCompatibleAnswerer> logger
) : IAssistantAnswerer
{
    private const string SystemPrompt = """
        Bạn là trợ lý của CommerceSample, một ứng dụng thương mại điện tử đa tenant.
        Chỉ trả lời dựa trên CONTEXT được cung cấp. Không bịa đặt đơn hàng, giá, tồn kho hoặc chính sách.
        Nếu CONTEXT không đủ, hãy nói rõ là chưa có thông tin và đề nghị người dùng cung cấp mã đơn/email.
        Trả lời ngắn gọn bằng ngôn ngữ của câu hỏi, nêu nguồn tài liệu khi có.
        """;

    public async Task<string> AnswerAsync(
        AssistantContext context,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            AssistantOptions settings = options.Value;
            string userPrompt = BuildPrompt(context, settings.MaxContextCharacters);

            using HttpClient client = httpClientFactory.CreateClient("assistant");
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"{settings.BaseUrl.TrimEnd('/')}/chat/completions"
            );
            if (!string.IsNullOrWhiteSpace(settings.ApiKey))
                request.Headers.Authorization = new AuthenticationHeaderValue(
                    "Bearer",
                    settings.ApiKey
                );
            request.Content = JsonContent.Create(
                new
                {
                    model = settings.ChatModel,
                    temperature = 0.2,
                    messages = new[]
                    {
                        new { role = "system", content = SystemPrompt },
                        new { role = "user", content = userPrompt },
                    },
                }
            );

            using HttpResponseMessage response = await client.SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();

            using JsonDocument document = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(cancellationToken)
            );
            string? answer = document
                .RootElement.GetProperty("choices")[0]
                .GetProperty("message")
                .GetProperty("content")
                .GetString();

            return string.IsNullOrWhiteSpace(answer)
                ? await fallback.AnswerAsync(context, cancellationToken)
                : answer.Trim();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
            when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            logger.LogWarning(
                ex,
                "Assistant provider failed; answering from the local knowledge base instead."
            );
            return await fallback.AnswerAsync(context, cancellationToken);
        }
    }

    private static string BuildPrompt(AssistantContext context, int maxCharacters)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"CÂU HỎI: {context.Question}");
        builder.AppendLine();
        builder.AppendLine("CONTEXT:");

        int used = 0;
        for (int index = 0; index < context.Chunks.Count; index++)
        {
            RetrievedChunk chunk = context.Chunks[index];
            string block = $"[{index + 1}] ({chunk.Chunk.Source}) {chunk.Chunk.Text}\n";
            if (used + block.Length > maxCharacters)
                break;
            builder.AppendLine(block.TrimEnd());
            used += block.Length;
        }

        if (context.Products.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("CATALOG (dữ liệu trực tiếp, đã áp dụng tenant hiện tại):");
            foreach (ProductSnapshot product in context.Products)
            {
                builder.AppendLine(
                    $"- {product.Name}: {product.Price.ToString("0.##", CultureInfo.InvariantCulture)}, "
                        + $"còn {product.Stock}, mã {product.Id}"
                );
            }
        }

        return builder.ToString();
    }
}
