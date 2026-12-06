using LinKit.Core.Abstractions;
using Microsoft.Extensions.Logging;

namespace CommerceSample.Modules.Fulfillment.Services;

/// <summary>Payment gateway used by the charge step.</summary>
public interface IPaymentGateway
{
    Task<string> ChargeAsync(decimal amount, CancellationToken cancellationToken);

    Task RefundAsync(string paymentId, decimal amount, CancellationToken cancellationToken);
}

/// <summary>Fake gateway: amounts above the limit fail so the saga compensation path is observable.</summary>
[AddScoped(typeof(IPaymentGateway))]
public sealed class FakePaymentGateway(ILogger<FakePaymentGateway> logger) : IPaymentGateway
{
    public const decimal DeclinedAbove = 5_000m;

    public Task<string> ChargeAsync(decimal amount, CancellationToken cancellationToken)
    {
        if (amount > DeclinedAbove)
            throw new InvalidOperationException(
                $"Payment declined: {amount} exceeds the {DeclinedAbove} demo limit."
            );

        logger.LogInformation("Charged {Amount}.", amount);
        return Task.FromResult($"pay_{Guid.NewGuid():N}");
    }

    public Task RefundAsync(string paymentId, decimal amount, CancellationToken cancellationToken)
    {
        logger.LogInformation("Refunded {PaymentId} for {Amount}.", paymentId, amount);
        return Task.CompletedTask;
    }
}

/// <summary>Shipping provider used by the ship step.</summary>
public interface IShippingService
{
    Task<string> ArrangeAsync(Guid orderId, CancellationToken cancellationToken);

    Task CancelAsync(string trackingId, CancellationToken cancellationToken);
}

/// <summary>Deterministic in-process shipping provider.</summary>
[AddScoped(typeof(IShippingService))]
public sealed class FakeShippingService(ILogger<FakeShippingService> logger) : IShippingService
{
    public Task<string> ArrangeAsync(Guid orderId, CancellationToken cancellationToken)
    {
        logger.LogInformation("Shipment arranged for order {OrderId}.", orderId);
        return Task.FromResult($"ship_{orderId:N}");
    }

    public Task CancelAsync(string trackingId, CancellationToken cancellationToken)
    {
        logger.LogInformation("Shipment {TrackingId} cancelled.", trackingId);
        return Task.CompletedTask;
    }
}
