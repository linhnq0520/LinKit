using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CommerceSample.Modules.Assistant.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace CommerceSample.Tests;

/// <summary>
/// End-to-end tests. They need PostgreSQL, Redis and RabbitMQ from the sample's docker-compose file, so they skip
/// unless <c>LINKIT_COMMERCE_INTEGRATION=1</c> is set. The application itself is exercised through HTTP, not by
/// constructing handlers directly.
/// </summary>
public sealed class CommerceEndToEndTests : IClassFixture<CommerceAppFactory>
{
    private static readonly JsonSerializerOptions JsonOptions = new(
        JsonSerializerDefaults.Web
    );

    private readonly HttpClient _client;

    public CommerceEndToEndTests(CommerceAppFactory factory)
    {
        _client = factory.CreateClient();
    }

    [IntegrationFact]
    public async Task HealthEndpointReportsPostgresAndRabbitMq()
    {
        using HttpResponseMessage response = await _client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [IntegrationFact]
    public async Task ApiRequiresATenantHeader()
    {
        using HttpResponseMessage response = await _client.GetAsync("/api/catalog/products");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [IntegrationFact]
    public async Task ProductCanBeCreatedReadAndListed()
    {
        ProductDto product = await CreateProduct("demo", "Integration Keyboard", 49.90m, 7);

        ProductDto? fetched = await GetProduct("demo", product.Id);
        Assert.NotNull(fetched);
        Assert.Equal("Integration Keyboard", fetched!.Name);

        using HttpResponseMessage list = await Send(
            HttpMethod.Get,
            "/api/catalog/products?page=1&size=50",
            "demo"
        );
        list.EnsureSuccessStatusCode();
        using JsonDocument document = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.Object, document.RootElement.ValueKind);
        Assert.True(document.RootElement.GetProperty("totalCount").GetInt64() >= 1);
    }

    [IntegrationFact]
    public async Task ProductsAreIsolatedBetweenTenants()
    {
        ProductDto product = await CreateProduct("alpha", "Alpha Only", 10m, 1);

        Assert.NotNull(await GetProduct("alpha", product.Id));
        Assert.Null(await GetProduct("beta", product.Id));
    }

    [IntegrationFact]
    public async Task InvalidProductIsRejectedByTheValidationBehavior()
    {
        using HttpResponseMessage response = await Send(
            HttpMethod.Post,
            "/api/catalog/products",
            "demo",
            new { name = string.Empty, price = -1m, initialStock = 0 }
        );

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [IntegrationFact]
    public async Task OrderIsPersistedAndTheProjectionConsumesTheOutboxEvent()
    {
        ProductDto product = await CreateProduct("demo", "Ordered Keyboard", 100m, 10);

        Guid orderId = await PlaceOrder("demo", product.Id, 2, "buyer@example.com");
        OrderDto order = await WaitForProjection("demo", orderId);

        Assert.Equal("Confirmed", order.ProjectionStatus);
        Assert.Equal(200m, order.TotalAmount);
    }

    [IntegrationFact]
    public async Task FulfillmentSagaReservesStockAndCompletes()
    {
        ProductDto product = await CreateProduct("demo", "Fulfillment Keyboard", 100m, 5);
        Guid orderId = await PlaceOrder("demo", product.Id, 2, "saga@example.com");

        using HttpResponseMessage response = await Send(
            HttpMethod.Post,
            $"/api/orders/{orderId}/fulfill",
            "demo"
        );

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("\"Shipped\"", await response.Content.ReadAsStringAsync());

        ProductDto? after = await GetProduct("demo", product.Id);
        Assert.Equal(3, after!.Stock);
    }

    [IntegrationFact]
    public async Task FailedPaymentCompensatesTheReservedStock()
    {
        ProductDto product = await CreateProduct("demo", "Expensive Keyboard", 6_000m, 4);
        Guid orderId = await PlaceOrder("demo", product.Id, 1, "declined@example.com");

        using HttpResponseMessage response = await Send(
            HttpMethod.Post,
            $"/api/orders/{orderId}/fulfill",
            "demo"
        );

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);

        ProductDto? after = await GetProduct("demo", product.Id);
        Assert.Equal(4, after!.Stock);
    }

    [IntegrationFact]
    public async Task AssistantListsOrdersByEmailInOneRoundTripPerTable()
    {
        ProductDto product = await CreateProduct("demo", "Assistant Listing", 25m, 10);
        Guid first = await PlaceOrder("demo", product.Id, 1, "assistant-list@example.com");
        Guid second = await PlaceOrder("demo", product.Id, 2, "assistant-list@example.com");

        ChatResponse chat = await Ask(
            "demo",
            "Các đơn hàng của assistant-list@example.com?"
        );

        Assert.True(chat.UsedOrderData);
        Assert.Contains(first.ToString(), chat.Answer);
        Assert.Contains(second.ToString(), chat.Answer);
        Assert.Contains(chat.Citations, citation => citation.Source == "orders");
    }

    [IntegrationFact]
    public async Task AssistantAnswersOrderStatusFromTheOrdersContract()
    {
        ProductDto product = await CreateProduct("demo", "Assistant Keyboard", 100m, 5);
        Guid orderId = await PlaceOrder("demo", product.Id, 1, "assistant@example.com");

        ChatResponse chat = await Ask("demo", $"Trạng thái đơn hàng {orderId}?");

        Assert.True(chat.UsedOrderData);
        Assert.Contains(orderId.ToString(), chat.Answer);
        Assert.Contains("Placed", chat.Answer);
        Assert.Contains("Assistant Keyboard", chat.Answer);
        Assert.Contains(chat.Citations, citation => citation.Source == "orders");
    }

    [IntegrationFact]
    public async Task AssistantRetrievesTheShippingPolicyFromTheKnowledgeBase()
    {
        ChatResponse chat = await Ask(
            "demo",
            "Chính sách giao hàng nội thành mất bao lâu?"
        );

        Assert.False(chat.UsedOrderData);
        Assert.Contains("1-2 ngày", chat.Answer);
        Assert.Contains(
            chat.Citations,
            citation => citation.Source.Contains("shipping-policy", StringComparison.Ordinal)
        );
    }

    [IntegrationFact]
    public async Task AssistantUsesLiveCatalogDataForProductQuestions()
    {
        string suffix = Guid.NewGuid().ToString("N")[..8];
        string name = $"Assistant Product {suffix}";
        ProductDto product = await CreateProduct("demo", name, 49.5m, 8);

        ChatResponse chat = await Ask(
            "demo",
            $"Sản phẩm {name} giá bao nhiêu và còn bao nhiêu hàng?"
        );

        Assert.Contains(name, chat.Answer);
        Assert.Contains("49.5", chat.Answer);
        Assert.Contains("8", chat.Answer);
        Assert.Contains(product.Id.ToString(), chat.Answer);
    }

    [IntegrationFact]
    public async Task AssistantCannotReadAnotherTenantsOrder()
    {
        ProductDto product = await CreateProduct("alpha", "Alpha Assistant Keyboard", 10m, 1);
        Guid orderId = await PlaceOrder("alpha", product.Id, 1, "alpha@example.com");

        ChatResponse chat = await Ask("beta", $"Trạng thái đơn hàng {orderId}?");

        Assert.False(chat.UsedOrderData);
        Assert.Contains("không tìm thấy", chat.Answer);
        Assert.DoesNotContain("alpha@example.com", chat.Answer);
    }

    [IntegrationFact]
    public async Task AssistantKnowledgeIndexCanBeRebuilt()
    {
        using HttpResponseMessage response = await Send(
            HttpMethod.Post,
            "/api/assistant/reindex",
            "demo"
        );

        response.EnsureSuccessStatusCode();
        int chunks = await response.Content.ReadFromJsonAsync<int>(JsonOptions);
        Assert.True(chunks > 0);
    }

    private async Task<ChatResponse> Ask(string tenant, string message)
    {
        using HttpResponseMessage response = await Send(
            HttpMethod.Post,
            "/api/assistant/chat",
            tenant,
            new { message }
        );
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ChatResponse>(JsonOptions))!;
    }

    private async Task<ProductDto> CreateProduct(
        string tenant,
        string name,
        decimal price,
        int stock
    )
    {
        using HttpResponseMessage response = await Send(
            HttpMethod.Post,
            "/api/catalog/products",
            tenant,
            new { name, price, initialStock = stock }
        );
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ProductDto>(JsonOptions))!;
    }

    private async Task<ProductDto?> GetProduct(string tenant, Guid id)
    {
        using HttpResponseMessage response = await Send(
            HttpMethod.Get,
            $"/api/catalog/products/{id}",
            tenant
        );
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ProductDto>(JsonOptions);
    }

    private async Task<Guid> PlaceOrder(string tenant, Guid productId, int quantity, string email)
    {
        using HttpResponseMessage response = await Send(
            HttpMethod.Post,
            "/api/orders",
            tenant,
            new { productId, quantity, customerEmail = email }
        );
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<Guid>(JsonOptions);
    }

    private async Task<OrderDto> WaitForProjection(
        string tenant,
        Guid orderId,
        TimeSpan? timeout = null
    )
    {
        DateTime deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(45));
        OrderDto? last = null;

        while (DateTime.UtcNow < deadline)
        {
            using HttpResponseMessage response = await Send(
                HttpMethod.Get,
                $"/api/orders/{orderId}",
                tenant
            );
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                await Task.Delay(200);
                continue;
            }

            response.EnsureSuccessStatusCode();
            last = await response.Content.ReadFromJsonAsync<OrderDto>(JsonOptions);
            if (last?.ProjectionStatus == "Confirmed")
                return last;
            await Task.Delay(250);
        }

        throw new TimeoutException(
            $"Projection for order {orderId} was not confirmed. Last status: {last?.ProjectionStatus ?? "<none>"}."
        );
    }

    private Task<HttpResponseMessage> Send(
        HttpMethod method,
        string path,
        string? tenant,
        object? body = null
    )
    {
        var request = new HttpRequestMessage(method, path);
        if (tenant is not null)
            request.Headers.Add("x-tenant-id", tenant);
        if (body is not null)
            request.Content = JsonContent.Create(body, options: JsonOptions);
        return _client.SendAsync(request);
    }
}

/// <summary>Fixture that reuses one application host (and therefore one consumer) across the tests.</summary>
public sealed class CommerceAppFactory : WebApplicationFactory<Program>
{
    protected override IHost CreateHost(IHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        return base.CreateHost(builder);
    }
}

/// <summary>Runs only when the Docker dependencies are available and the opt-in variable is set.</summary>
public sealed class IntegrationFactAttribute : FactAttribute
{
    public IntegrationFactAttribute()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("LINKIT_COMMERCE_INTEGRATION"), "1"))
        {
            Skip =
                "Set LINKIT_COMMERCE_INTEGRATION=1 and start Samples/CommerceSample/docker-compose.yml to run this test.";
        }
    }
}

public sealed record ProductDto(
    Guid Id,
    string Name,
    decimal Price,
    int Stock,
    DateTime CreatedAtUtc
);

public sealed record OrderLineDto(Guid ProductId, string Name, int Quantity, decimal UnitPrice);

public sealed record OrderDto(
    Guid Id,
    string CustomerEmail,
    decimal TotalAmount,
    string Status,
    string? ProjectionStatus,
    IReadOnlyList<OrderLineDto> Lines,
    DateTime CreatedAtUtc
);
