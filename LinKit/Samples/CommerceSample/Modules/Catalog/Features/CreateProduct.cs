using CommerceSample.Modules.Catalog.Domain;
using LinKit.Core.Cqrs;
using LinKit.Core.Endpoints;
using LinKit.Core.Results;
using LinKit.Core.Validation;

namespace CommerceSample.Modules.Catalog.Features;

/// <summary>Creates a product in the current tenant.</summary>
[HttpPost("products", Summary = "Create a catalog product")]
public sealed record CreateProductCommand(string Name, decimal Price, int InitialStock)
    : ICommand<Result<ProductDto>>;

/// <summary>Validation rules are discovered by the shared validation pipeline behavior.</summary>
public sealed class CreateProductValidator : IValidator<CreateProductCommand>
{
    public IEnumerable<ValidationError> Validate(CreateProductCommand instance)
    {
        if (string.IsNullOrWhiteSpace(instance.Name))
            yield return new ValidationError(nameof(instance.Name), "Name is required.");

        if (instance.Name.Length > 200)
            yield return new ValidationError(nameof(instance.Name), "Name must be at most 200 characters.");

        if (instance.Price <= 0)
            yield return new ValidationError(nameof(instance.Price), "Price must be greater than zero.");

        if (instance.InitialStock < 0)
            yield return new ValidationError(nameof(instance.InitialStock), "Stock cannot be negative.");
    }
}

public sealed class CreateProductHandler(ProductTypedRepository products)
    : ICommandHandler<CreateProductCommand, Result<ProductDto>>
{
    public async Task<Result<ProductDto>> HandleAsync(
        CreateProductCommand request,
        CancellationToken cancellationToken = default
    )
    {
        var product = new Product
        {
            Id = Guid.NewGuid(),
            Name = request.Name.Trim(),
            Price = request.Price,
            Stock = request.InitialStock,
            CreatedAtUtc = DateTime.UtcNow,
        };

        await products.InsertAsync(product, cancellationToken);

        return new ProductDto(
            product.Id,
            product.Name,
            product.Price,
            product.Stock,
            product.CreatedAtUtc
        );
    }
}
