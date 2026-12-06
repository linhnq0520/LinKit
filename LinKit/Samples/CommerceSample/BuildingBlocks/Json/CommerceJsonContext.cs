using System.Text.Json.Serialization;
using CommerceSample.Modules.Catalog.Features;
using CommerceSample.Modules.Orders.Contracts;
using CommerceSample.Modules.Orders.Domain;
using CommerceSample.Modules.Orders.Features;

namespace CommerceSample.BuildingBlocks.Json;

/// <summary>
/// Every JSON shape the application serializes: message payloads, Redis cache entries and LinKit.Data JSON columns.
/// Registering the context keeps the whole path reflection-free and Native AOT friendly.
/// </summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ProductDto))]
[JsonSerializable(typeof(List<ProductDto>))]
[JsonSerializable(typeof(List<OrderLine>))]
[JsonSerializable(typeof(OrderDto))]
[JsonSerializable(typeof(OrderPlacedMessage))]
public sealed partial class CommerceJsonContext : JsonSerializerContext;
