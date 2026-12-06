namespace CommerceSample.Modules.Catalog.Features;

/// <summary>HTTP representation of a catalog product.</summary>
public sealed record ProductDto(
    Guid Id,
    string Name,
    decimal Price,
    int Stock,
    DateTime CreatedAtUtc
);
