using LinKit.Data;

namespace LinKit.Messaging.Tests;

/// <summary>Entity with an <see cref="int"/> concurrency token; the repository stores it as a long in SQL.</summary>
[Table("versioned_widgets")]
public sealed class VersionedWidget
{
    [PrimaryKey]
    public Guid Id { get; set; }

    [MaxLength(100)]
    public string Name { get; set; } = string.Empty;

    [ConcurrencyCheck]
    public int Version { get; set; }
}
