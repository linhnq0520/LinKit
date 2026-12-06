using System.Globalization;
using System.Text;
using CommerceSample.Modules.Assistant.Chat;
using CommerceSample.Modules.Assistant.Contracts;
using CommerceSample.Modules.Assistant.Rag;
using CommerceSample.Modules.Catalog.Contracts;
using CommerceSample.Modules.Orders.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CommerceSample.Modules.Assistant;

/// <summary>
/// Orchestrates the assistant: deterministic order tools first, then live catalog rows and RAG passages, then the
/// configured answerer. Order answers never go through the LLM, so a wrong order status can never be hallucinated.
/// </summary>
public sealed class AssistantService(
    IOrderAssistantLookup orders,
    IProductCatalog catalog,
    IKnowledgeBase knowledge,
    IAssistantAnswerer answerer,
    IOptions<AssistantOptions> options,
    ILogger<AssistantService> logger
)
{
    private const int MaxQuestionLength = 2_000;

    /// <summary>Answers one chat question.</summary>
    public async Task<ChatResponse> AskAsync(
        AskAssistantQuery request,
        CancellationToken cancellationToken = default
    )
    {
        string question = request.Message.Trim();
        if (question.Length > MaxQuestionLength)
            question = question[..MaxQuestionLength];

        Guid? orderId = request.OrderId ?? AssistantIntent.ExtractOrderId(question);
        if (orderId is { } id)
            return await AnswerOrderAsync(id, cancellationToken);

        if (AssistantIntent.MentionsOrder(question))
        {
            string? email = AssistantIntent.ExtractEmail(question);
            if (email is not null)
                return await AnswerOrdersForEmailAsync(email, cancellationToken);

            return new ChatResponse(
                "Bạn cho tôi mã đơn hàng (GUID) hoặc email đã dùng để đặt hàng, tôi sẽ tra cứu trạng thái "
                    + "và thông tin giao hàng. Tôi chỉ đọc được đơn hàng thuộc tenant hiện tại.",
                [],
                UsedOrderData: false
            );
        }

        IReadOnlyList<RetrievedChunk> chunks = await SafeSearchAsync(question, cancellationToken);
        IReadOnlyList<ProductSnapshot> products = await SafeProductsAsync(
            question,
            cancellationToken
        );

        if (chunks.Count > 0)
        {
            logger.LogInformation(
                "Assistant retrieved {Count} chunk(s): {Sources}.",
                chunks.Count,
                string.Join(
                    ", ",
                    chunks.Select(chunk => $"{chunk.Chunk.Source}#{chunk.Chunk.Title} ({chunk.Score:0.00})")
                )
            );
        }

        var context = new AssistantContext(question, chunks, products);
        string answer = await answerer.AnswerAsync(context, cancellationToken);
        return new ChatResponse(answer, BuildCitations(chunks, products), UsedOrderData: false);
    }

    private async Task<ChatResponse> AnswerOrderAsync(Guid orderId, CancellationToken ct)
    {
        OrderSummary? order = await orders.FindAsync(orderId, ct);
        if (order is null)
        {
            return new ChatResponse(
                $"Tôi không tìm thấy đơn hàng {orderId} trong tenant hiện tại. "
                    + "Bạn kiểm tra lại mã đơn hoặc email đặt hàng.",
                [],
                UsedOrderData: false
            );
        }

        return new ChatResponse(
            FormatOrder(order),
            [
                new Citation(
                    "orders",
                    $"Đơn hàng {order.Id}",
                    $"Trạng thái {order.Status}, tổng {FormatMoney(order.TotalAmount)}"
                ),
            ],
            UsedOrderData: true
        );
    }

    private async Task<ChatResponse> AnswerOrdersForEmailAsync(string email, CancellationToken ct)
    {
        IReadOnlyList<OrderSummary> recent = await orders.ListRecentAsync(email, 5, ct);
        if (recent.Count == 0)
        {
            return new ChatResponse(
                $"Tôi không tìm thấy đơn hàng nào cho email {email} trong tenant hiện tại.",
                [],
                UsedOrderData: false
            );
        }

        var builder = new StringBuilder($"Tôi tìm thấy {recent.Count} đơn hàng gần nhất của {email}:\n");
        foreach (OrderSummary order in recent)
        {
            builder.Append("- ")
                .Append(order.Id)
                .Append(": ")
                .Append(order.Status)
                .Append(", ")
                .Append(FormatMoney(order.TotalAmount))
                .Append(", tạo lúc ")
                .Append(order.CreatedAtUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))
                .Append(" UTC.\n");
        }

        return new ChatResponse(
            builder.ToString().TrimEnd(),
            recent.Take(3)
                .Select(order => new Citation(
                    "orders",
                    $"Đơn hàng {order.Id}",
                    $"Trạng thái {order.Status}, {FormatMoney(order.TotalAmount)}"
                ))
                .ToArray(),
            UsedOrderData: true
        );
    }

    private async Task<IReadOnlyList<RetrievedChunk>> SafeSearchAsync(
        string question,
        CancellationToken ct
    )
    {
        try
        {
            return await knowledge.SearchAsync(question, Math.Max(1, options.Value.TopK), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Knowledge retrieval failed; answering without documents.");
            return [];
        }
    }

    private async Task<IReadOnlyList<ProductSnapshot>> SafeProductsAsync(
        string question,
        CancellationToken ct
    )
    {
        if (!AssistantIntent.MentionsProduct(question))
            return [];

        try
        {
            string[] tokens = AssistantIntent.Tokens(question);
            var candidates = new Dictionary<Guid, ProductSnapshot>();

            // Search by the distinctive words instead of scanning a fixed page: a large catalog must not hide the
            // product the user asked about behind the first 200 rows.
            foreach (string token in tokens
                .Where(token => token.Length >= 3)
                .OrderByDescending(token => token.Length)
                .ThenBy(token => token, StringComparer.Ordinal)
                .Take(4))
            {
                IReadOnlyList<ProductSnapshot> found = await catalog.SearchAsync(
                    token,
                    5,
                    ct
                );
                foreach (ProductSnapshot product in found)
                    candidates.TryAdd(product.Id, product);
            }

            if (candidates.Count == 0)
            {
                IReadOnlyList<ProductSnapshot> all = await catalog.ListAsync(0, 200, ct);
                foreach (ProductSnapshot product in all.Take(5))
                    candidates.TryAdd(product.Id, product);
            }

            ProductSnapshot[] matches = candidates
                .Values
                .Select(product => new
                {
                    Product = product,
                    Score = tokens.Count(token =>
                        TextTokenizer.Fold(product.Name).Contains(token, StringComparison.Ordinal)
                    ),
                })
                .OrderByDescending(candidate => candidate.Score)
                .ThenBy(candidate => candidate.Product.Name, StringComparer.Ordinal)
                .Take(5)
                .Select(candidate => candidate.Product)
                .ToArray();
            return matches;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Live catalog lookup failed; answering without product data.");
            return [];
        }
    }

    private static string FormatOrder(OrderSummary order)
    {
        var builder = new StringBuilder();
        builder.Append("Đơn hàng ").Append(order.Id).AppendLine(":");
        builder.Append("- Trạng thái: ").AppendLine(order.Status);
        if (!string.IsNullOrWhiteSpace(order.ProjectionStatus))
            builder.Append("- Xác nhận bởi consumer: ").AppendLine(order.ProjectionStatus);
        builder.Append("- Tổng tiền: ").AppendLine(FormatMoney(order.TotalAmount));
        builder.Append("- Khách hàng: ").AppendLine(order.CustomerEmail);
        builder.Append("- Ngày tạo: ")
            .AppendLine(
                order.CreatedAtUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                    + " UTC"
            );
        builder.AppendLine("- Sản phẩm:");
        foreach (OrderLineSummary line in order.Lines)
        {
            builder.Append("  • ")
                .Append(line.Quantity)
                .Append(" × ")
                .Append(line.Name)
                .Append(" = ")
                .AppendLine(FormatMoney(line.Quantity * line.UnitPrice));
        }
        return builder.ToString().TrimEnd();
    }

    private static string FormatMoney(decimal amount) =>
        amount.ToString("0.##", CultureInfo.InvariantCulture);

    private static IReadOnlyList<Citation> BuildCitations(
        IReadOnlyList<RetrievedChunk> chunks,
        IReadOnlyList<ProductSnapshot> products
    )
    {
        var citations = new List<Citation>();
        foreach (RetrievedChunk chunk in chunks.Take(3))
        {
            citations.Add(
                new Citation(chunk.Chunk.Source, chunk.Chunk.Title, Snippet(chunk.Chunk.Text))
            );
        }
        foreach (ProductSnapshot product in products.Take(3))
        {
            citations.Add(
                new Citation(
                    "catalog",
                    product.Name,
                    $"{FormatMoney(product.Price)}, còn {product.Stock} trong kho"
                )
            );
        }

        return citations
            .DistinctBy(citation => citation.Source + "|" + citation.Title)
            .ToArray();
    }

    private static string Snippet(string text)
    {
        string flat = text.Replace('\r', ' ').Replace('\n', ' ');
        return flat.Length <= 160 ? flat : flat[..160].TrimEnd() + "…";
    }
}
