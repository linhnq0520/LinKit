using System.Text;
using System.Text.RegularExpressions;
using CommerceSample.Modules.Assistant.Rag;

namespace CommerceSample.Modules.Assistant.Chat;

/// <summary>Cheap intent detection so order questions never depend on the LLM.</summary>
public static partial class AssistantIntent
{
    private static readonly string[] OrderWords =
    [
        "don hang",
        "order",
        "trang thai",
        "tracking",
        "huy don",
    ];

    private static readonly string[] ProductWords =
    [
        "san pham",
        "product",
        "gia",
        "price",
        "ton kho",
        "stock",
        "mua",
        "catalog",
    ];

    /// <summary>Extracts the first GUID in the message, if any.</summary>
    public static Guid? ExtractOrderId(string message)
    {
        Match match = GuidPattern().Match(message);
        return match.Success && Guid.TryParse(match.Value, out Guid id) ? id : null;
    }

    /// <summary>Extracts the first e-mail address in the message, if any.</summary>
    public static string? ExtractEmail(string message)
    {
        Match match = EmailPattern().Match(message);
        return match.Success ? match.Value : null;
    }

    /// <summary>True when the message asks about an order, shipping or cancellation.</summary>
    public static bool MentionsOrder(string message) => ContainsAny(message, OrderWords);

    /// <summary>True when the message asks about a product, price or stock.</summary>
    public static bool MentionsProduct(string message) => ContainsAny(message, ProductWords);

    /// <summary>Folded tokens used to match a product name.</summary>
    public static string[] Tokens(string message) => TextTokenizer.Tokens(message);

    private static bool ContainsAny(string message, string[] words)
    {
        string folded = TextTokenizer.Fold(message);
        var normalized = new StringBuilder(folded.Length);
        foreach (char character in folded)
            normalized.Append(char.IsLetterOrDigit(character) ? character : ' ');

        string padded =
            " "
            + string.Join(
                ' ',
                normalized.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)
            )
            + " ";
        return words.Any(word => padded.Contains(" " + word + " ", StringComparison.Ordinal));
    }

    [GeneratedRegex(
        @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex GuidPattern();

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex EmailPattern();
}
