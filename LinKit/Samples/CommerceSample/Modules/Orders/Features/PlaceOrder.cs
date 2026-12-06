using System.Data;
using System.Text;
using CommerceSample.Modules.Catalog.Contracts;
using CommerceSample.Modules.Orders.Contracts;
using CommerceSample.Modules.Orders.Domain;
using LinKit.Core.Cqrs;
using LinKit.Core.Endpoints;
using LinKit.Core.Messaging;
using LinKit.Core.Results;
using LinKit.Data;
using LinKit.Outbox;
using LinKit.Tenancy;
using Microsoft.Extensions.Logging;

namespace CommerceSample.Modules.Orders.Features;

/// <summary>Places an order and emits an integration event through the transactional outbox.</summary>
[HttpPost("", Summary = "Place an order")]
public sealed record PlaceOrderCommand(Guid ProductId, int Quantity, string CustomerEmail)
    : ICommand<Result<Guid>>;

/// <summary>Basic request validation, invoked by the shared validation pipeline behavior.</summary>
public sealed class PlaceOrderValidator : LinKit.Core.Validation.IValidator<PlaceOrderCommand>
{
    public IEnumerable<LinKit.Core.Results.ValidationError> Validate(PlaceOrderCommand instance)
    {
        if (instance.ProductId == Guid.Empty)
            yield return new(nameof(instance.ProductId), "A product id is required.");

        if (instance.Quantity <= 0)
            yield return new(nameof(instance.Quantity), "Quantity must be greater than zero.");

        if (string.IsNullOrWhiteSpace(instance.CustomerEmail) || !instance.CustomerEmail.Contains('@'))
            yield return new(nameof(instance.CustomerEmail), "A valid customer email is required.");
    }
}

public sealed class PlaceOrderHandler(
    IProductCatalog catalog,
    OrderTypedRepository orders,
    DataSession session,
    IOutboxStore outbox,
    ITenantContext tenant,
    ILogger<PlaceOrderHandler> logger
) : ICommandHandler<PlaceOrderCommand, Result<Guid>>
{
    public async Task<Result<Guid>> HandleAsync(
        PlaceOrderCommand request,
        CancellationToken cancellationToken = default
    )
    {
        // Placing an order checks availability but does not take the stock: the fulfillment saga reserves it when the
        // order is actually processed, and releases it again if payment fails. Reading through the Catalog contract
        // keeps the Product aggregate out of this module.
        ProductSnapshot? product = await catalog.FindAsync(request.ProductId, cancellationToken);
        if (product is null)
            return Result<Guid>.NotFound($"Product {request.ProductId} was not found.");

        if (product.Stock < request.Quantity)
            return Result<Guid>.Conflict(
                $"Only {product.Stock} unit(s) of '{product.Name}' are in stock."
            );

        var order = new Order
        {
            Id = Guid.NewGuid(),
            CustomerEmail = request.CustomerEmail.Trim(),
            TotalAmount = product.Price * request.Quantity,
            Status = "Placed",
            Lines =
            [
                new OrderLine(product.Id, product.Name, request.Quantity, product.Price),
            ],
            CreatedAtUtc = DateTime.UtcNow,
        };

        // The order row and the outbox row share one transaction: either the order exists and its event is
        // guaranteed to be published, or neither write happened.
        await using SessionTransaction transaction = await session.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );

        try
        {
            await orders.InsertAsync(order, cancellationToken);

            var message = new OrderPlacedMessage(
                Guid.NewGuid(),
                order.Id,
                product.Id,
                request.Quantity,
                order.TotalAmount,
                order.CustomerEmail,
                order.TenantId
            );

            // Serialize with the messaging options, not the HTTP/cache context: the producer and the generated
            // consumer must agree on casing, and LinKitMessageJson is the single source of truth for the wire format.
            string payload = Encoding.UTF8.GetString(
                LinKitMessageJson.SerializeToUtf8Bytes(message)
            );
            await outbox.SaveMessageAsync(OutboxMessage.Create(message, payload), cancellationToken);

            await transaction.CommitAsync(cancellationToken);
        }
        catch (DataConcurrencyException)
        {
            // The transaction is rolled back by the SessionTransaction dispose.
            return Result<Guid>.Conflict("The order was modified concurrently. Retry the request.");
        }

        logger.LogInformation(
            "Order {OrderId} placed for tenant {TenantId}: {Quantity}x {Product} = {Amount}.",
            order.Id,
            tenant.TenantId,
            request.Quantity,
            product.Name,
            order.TotalAmount
        );

        return order.Id;
    }
}
