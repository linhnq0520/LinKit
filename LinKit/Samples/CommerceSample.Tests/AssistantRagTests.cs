using CommerceSample.Modules.Assistant.Chat;
using CommerceSample.Modules.Assistant.Rag;
using Xunit;

namespace CommerceSample.Tests;

/// <summary>Unit coverage for the offline RAG primitives used when no model provider is configured.</summary>
public sealed class AssistantRagTests
{
    [Fact]
    public void HashingEmbeddingsRankRelatedTextHigherThanUnrelatedText()
    {
        float[] question = HashingEmbeddingGenerator.Embed(
            "chính sách giao hàng nội thành mất bao lâu"
        );
        float[] shipping = HashingEmbeddingGenerator.Embed(
            "Đơn hàng nội thành được giao trong 1-2 ngày làm việc."
        );
        float[] returns = HashingEmbeddingGenerator.Embed(
            "Sản phẩm lỗi được đổi miễn phí trong 30 ngày."
        );

        Assert.True(
            VectorMath.Cosine(question, shipping) > VectorMath.Cosine(question, returns)
        );
    }

    [Fact]
    public void MarkdownChunkerKeepsSectionTitlesAndContent()
    {
        const string markdown = """
            # Chính sách giao hàng

            ## Thời gian giao hàng

            Đơn hàng nội thành được giao trong 1-2 ngày làm việc.

            ## Phí giao hàng

            Miễn phí giao hàng cho đơn từ 500.
            """;

        IReadOnlyList<KnowledgeChunk> chunks = MarkdownChunker.Chunk(
            new KnowledgeDocument("shipping.md", markdown)
        );

        Assert.Equal(2, chunks.Count);
        Assert.Contains(chunks, chunk => chunk.Title == "Thời gian giao hàng");
        Assert.Contains(chunks, chunk => chunk.Text.Contains("1-2 ngày", StringComparison.Ordinal));
        Assert.All(chunks, chunk => Assert.Equal("shipping.md", chunk.Source));
    }

    [Fact]
    public void IntentExtractsOrderIdEmailAndTopics()
    {
        Guid orderId = Guid.NewGuid();
        string message = $"Đơn hàng {orderId} của buyer@example.com giao lâu chưa?";

        Assert.Equal(orderId, AssistantIntent.ExtractOrderId(message));
        Assert.Equal("buyer@example.com", AssistantIntent.ExtractEmail(message));
        Assert.True(AssistantIntent.MentionsOrder(message));
        Assert.False(AssistantIntent.MentionsProduct(message));
    }

    [Fact]
    public void IntentDoesNotInventAnOrderId()
    {
        Assert.Null(AssistantIntent.ExtractOrderId("đơn hàng của tôi đang ở đâu?"));
        Assert.Null(AssistantIntent.ExtractEmail("đơn hàng của tôi đang ở đâu?"));
    }
}
