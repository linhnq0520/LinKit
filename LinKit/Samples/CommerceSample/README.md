# CommerceSample — a modular monolith with LinKit

A reference application that composes **one deployable process** from isolated business modules. It is the
recommended starting point when the domain is not ready to be split into services: you get module boundaries and
asynchronous integration points without paying the operational cost of a distributed system.

## Modules

| Module          | Owns                                                            | Exposes (contracts)                                  |
| --------------- | --------------------------------------------------------------- | ---------------------------------------------------- |
| `Catalog`       | `Product`, product endpoints, product cache, seed migration      | `IProductCatalog`, `ProductSnapshot`                 |
| `Orders`        | `Order`, `OrderProjection`, order endpoints, `OrderPlacedMessage` | `IOrderFulfillmentLookup`, `OrderPlacedMessage`       |
| `Fulfillment`   | Saga state, saga steps, payment/shipping adapters                | – (consumer only)                                    |
| `Assistant`     | RAG chatbot, markdown knowledge base, order/product tools        | `POST /api/assistant/chat`                           |
| `BuildingBlocks`| CQRS discovery marker, pipeline behaviors, JSON context          | Cross-cutting infrastructure shared by every module  |
| `Infrastructure`| Tenant middleware, RabbitMQ topology, health checks              | Host-level operational concerns                      |

Rules enforced by the layout:

- A module only references **another module's `Contracts` namespace** — never its entities, repositories or handlers.
- Cross-module writes go through a contract and join the caller's scoped `DataSession`, so the order row and any
  related write commit or roll back together.
- Asynchronous communication uses integration events (`OrderPlacedMessage`) published through the transactional outbox.
- Each module declares its own `[ApiRouteGroup]`; the source generator scopes the group to the module namespace.
- `[CqrsContext(typeof(CommerceAssembly))]` discovers every handler in the assembly once, so no handler needs an
  attribute.

## Why a modular monolith

| Concern              | This sample                                                        |
| -------------------- | ------------------------------------------------------------------ |
| Deployment           | One process, one database, one migration run.                      |
| Module isolation     | Compile-time contracts + one-way dependencies.                     |
| Consistency          | Local transactions across module-owned tables.                     |
| Integration events   | Outbox + RabbitMQ; consumers are idempotent through the inbox.     |
| Future extraction    | `IProductCatalog` / `IOrderFulfillmentLookup` can become gRPC or HTTP clients without touching handlers. |

## AI assistant (RAG + order tools)

The `Assistant` module answers two kinds of questions:

1. **Live data** — order status and product price/stock are read through `IOrderAssistantLookup` and
   `IProductCatalog`. These answers never go through the model, so order status cannot be hallucinated and tenant
   isolation is enforced by the repositories.
2. **Knowledge questions** — shipping, returns, payment and FAQ documents in `Knowledge/*.md` are chunked, embedded
   and stored in an in-memory vector index. A question is embedded and the top passages are passed to the answerer.

```csharp
POST /api/assistant/chat
x-tenant-id: demo
{ "message": "Trạng thái đơn hàng <order-id>?" }

{
  "answer": "Đơn hàng ...: - Trạng thái: Placed ...",
  "citations": [ { "source": "orders", "title": "Đơn hàng ...", "snippet": "..." } ],
  "usedOrderData": true
}
```

Examples:

```shell
curl -X POST http://localhost:5199/api/assistant/chat \
  -H "content-type: application/json" -H "x-tenant-id: demo" \
  -d '{"message":"Chính sách giao hàng nội thành mất bao lâu?"}'

curl -X POST http://localhost:5199/api/assistant/chat \
  -H "content-type: application/json" -H "x-tenant-id: demo" \
  -d '{"message":"Sản phẩm Mechanical Keyboard giá bao nhiêu?"}'

# rebuild the markdown index after editing Knowledge/*.md
curl -X POST http://localhost:5199/api/assistant/reindex -H "x-tenant-id: demo"
```

### Providers

`Assistant:Provider` and `Assistant:EmbeddingProvider` accept:

| Value | Meaning |
| --- | --- |
| `Local` (default) | Deterministic hashed n-gram embeddings and extractive answers. No API key, works offline. |
| `OpenAiCompatible` | `POST {BaseUrl}/chat/completions` and `POST {BaseUrl}/embeddings`. Works with OpenAI, Ollama and LM Studio. |

```json
"Assistant": {
  "Provider": "OpenAiCompatible",
  "EmbeddingProvider": "OpenAiCompatible",
  "BaseUrl": "http://localhost:11434/v1",
  "ChatModel": "llama3.1",
  "EmbeddingModel": "nomic-embed-text"
}
```

The remote answerer falls back to the local extractive answer when the provider is unreachable. The vector index is
in-memory per instance; for a multi-instance deployment replace `KnowledgeBase` with pgvector, Qdrant or Azure AI
Search behind the same `IKnowledgeBase` contract. Production deployments should also add authentication, rate
limiting and prompt-injection filtering in front of `/api/assistant/chat`.

## Code-first data migrations

`SeedCatalogProductsMigration` uses `IMigrationContext.GetMigrationRepository<Product, Guid>("demo")`, which binds a
`Repository<TEntity, TKey>` to the migration's own connection **and transaction**. Data migrations therefore use the
same LINQ/repository API as application code and run unchanged on PostgreSQL, SQL Server, MySQL, SQLite and Oracle.

Schema (DDL) changes still use provider-specific SQL because each engine spells them differently; keep those in a
separate migration and keep `AutoSyncSchema = true` for development.

```csharp
[Migration("2026.12.05.01", Description = "Seed demo catalog products")]
public sealed class SeedCatalogProductsMigration : IMigration
{
    public async Task UpAsync(IMigrationContext context, CancellationToken ct = default)
    {
        Repository<Product, Guid> products = context.GetMigrationRepository<Product, Guid>("demo");
        if (await products.FindAsync(KeyboardId, ct) is null)
            await products.InsertAsync(new Product { /* ... */ }, ct);
    }
}
```

## Run it

```shell
docker compose -f Samples/CommerceSample/docker-compose.yml up -d
dotnet run --project Samples/CommerceSample
```

Swagger: <http://localhost:5199/swagger> (or the URL printed by `dotnet run`).
Health: `GET /health`. Every `/api` request needs `x-tenant-id`; the seed migration uses the `demo` tenant.

```shell
# create a product
curl -X POST http://localhost:5199/api/catalog/products \
  -H "content-type: application/json" -H "x-tenant-id: demo" \
  -d '{"name":"Mechanical Keyboard","price":129,"initialStock":25}'

# place an order
curl -X POST http://localhost:5199/api/orders \
  -H "content-type: application/json" -H "x-tenant-id: demo" \
  -d '{"productId":"<id>","quantity":2,"customerEmail":"buyer@example.com"}'

# run the fulfillment saga (reserves stock, charges, ships; payment above 5000 fails and compensates)
curl -X POST http://localhost:5199/api/orders/<orderId>/fulfill -H "x-tenant-id: demo"
```

## Integration tests

```shell
docker compose -f Samples/CommerceSample/docker-compose.yml up -d
$env:LINKIT_COMMERCE_INTEGRATION=1
dotnet test Samples/CommerceSample.Tests
```

The suite exercises the real HTTP surface, PostgreSQL, Redis and RabbitMQ: tenant isolation, validation, outbox
delivery, inbox idempotency and both the happy and compensating paths of the saga.
