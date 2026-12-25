# LinKit

LinKit is a modular .NET toolkit that uses Roslyn source generators to reduce repetitive CQRS, endpoint, mapping, data-access, and integration code. Install only the packages your application needs, or start from one of the two `LinKit.Engine.*` bundles when you want the whole stack at once.

> Source generation is a design approach, not a blanket guarantee of zero reflection, exactly-once messaging, or Native AOT compatibility. See each package guide and the [architecture guide](./ARCHITECTURE_AND_CODEGEN_GUIDE.md) for concrete behavior and limitations.

The current best-practice assessment (architecture, AOT, async, DI, security, performance, testing and packaging) is published as a self-contained report: [docs/reports/linkit-best-practices.html](../docs/reports/linkit-best-practices.html).

## Supported targets

Runtime libraries target .NET 8, .NET 9, .NET 10, and .NET 11 unless a package/project states otherwise. The Roslyn generators target `netstandard2.0`. The Native AOT smoke application currently targets .NET 11; it does not certify every package, provider, operating system, or application composition.

## Choose packages

Installing nine or ten individual packages is easy to get wrong, so two dependency bundles exist. They contain no types of their own - only the references below.

| Bundle                       | Use it for                                                                                       | One difference                            |
| ---------------------------- | ------------------------------------------------------------------------------------------------ | ----------------------------------------- |
| `LinKit.Engine.Monolith`     | A single process that owns its database, cache and worker loop - a monolith or modular monolith. | 9 in-process packages.                    |
| `LinKit.Engine.Microservice` | A service that also exposes or consumes generated gRPC adapters.                                 | `LinKit.Engine.Monolith` + `LinKit.Grpc`. |

```shell
dotnet add package LinKit.Engine.Monolith
```

Neither bundle includes a broker. Add `LinKit.Messaging.Kafka` or `LinKit.Messaging.RabbitMQ` explicitly when a process publishes messages, so the choice stays visible in the project file instead of being inherited. Brokers are native-dependency heavy and genuinely two-way, so a bundle that picked one would be wrong for half of its users. See the [bundle guides](./LinKit.Engine.Monolith/README.md) for the full profile lists.

A project takes its LinKit versions from either the bundle or the individual packages, never both: a direct `PackageReference` overrides what the bundle supplies, which is how `NU1605` package downgrade errors appear. Both bundles ship a `buildTransitive` guard that emits `LINKITENGINE001` when the two are mixed; it is a warning, because deliberately taking one package ahead of the next release line is legitimate.

Everything else in this repository is installed per package:

| Package                      | Purpose                                                                            | Guide                                                         |
| ---------------------------- | ---------------------------------------------------------------------------------- | ------------------------------------------------------------- |
| `LinKit.Core`                | CQRS contracts/mediator, generated DI/endpoints/jobs/mapping, messaging contracts. | [Core README](./LinKit.Core/README.md)                        |
| `LinKit.Data`                | ADO.NET repositories, schema synchronization, migrations, LINQ/fluent query APIs.  | [Data README](./LinKit.Data/README.md)                        |
| `LinKit.Grpc`                | Generated gRPC CQRS server/client adapters.                                        | [gRPC README](./LinKit.Grpc/README.md)                        |
| `LinKit.Json`                | Fast, allocation-conscious JSON path navigation and typed value accessors.         | [Json README](./LinKit.Json/README.md)                        |
| `LinKit.Messaging.Kafka`     | Kafka broker integration for LinKit messaging.                                     | [Kafka README](./LinKit.Messaging.Kafka/README.md)            |
| `LinKit.Messaging.RabbitMQ`  | RabbitMQ broker integration for LinKit messaging.                                  | [RabbitMQ README](./LinKit.Messaging.RabbitMQ/README.md)      |
| `LinKit.Outbox`              | Outbox/Inbox contracts, in-memory stores, publisher and retry options.             | [Outbox README](./LinKit.Outbox/README.md)                    |
| `LinKit.Outbox.Data`         | Durable provider-neutral ADO.NET stores.                                           | [Outbox.Data README](./LinKit.Outbox.Data/README.md)          |
| `LinKit.Caching`             | In-memory and Native AOT hybrid Redis cache provider.                              | [Caching README](./LinKit.Caching/README.md)                  |
| `LinKit.Resilience`          | Explicit retry, timeout, and circuit-breaker pipeline.                             | [Resilience README](./LinKit.Resilience/README.md)            |
| `LinKit.Tenancy`             | Async-flow tenant context and explicit message-header helpers.                     | [Tenancy README](./LinKit.Tenancy/README.md)                  |
| `LinKit.Sagas`               | Saga step coordination and repository abstraction.                                 | [Sagas README](./LinKit.Sagas/README.md)                      |
| `LinKit.AI`                  | Provider-agnostic AI gateway, tool-calling agent loop, embeddings and vector index. | [AI README](./LinKit.AI/README.md)                           |
| `LinKit.Engine.Monolith`     | Bundle: the nine in-process packages above, without `LinKit.Grpc` or a broker.     | [Monolith bundle](./LinKit.Engine.Monolith/README.md)         |
| `LinKit.Engine.Microservice` | Bundle: `LinKit.Engine.Monolith` plus `LinKit.Grpc`.                               | [Microservice bundle](./LinKit.Engine.Microservice/README.md) |

Generators for Core, Data, and gRPC are distributed inside their corresponding runtime NuGet packages. Do not add the generator projects as runtime dependencies.

## Install and register CQRS

```shell
dotnet add package LinKit.Core
```

Define a request and handler:

```csharp
using LinKit.Core.Cqrs;

public sealed record GetGreetingQuery(string Name) : IQuery<string>;

[CqrsHandler]
public sealed class GetGreetingHandler : IQueryHandler<GetGreetingQuery, string>
{
    public Task<string> HandleAsync(
        GetGreetingQuery query,
        CancellationToken cancellationToken) =>
        Task.FromResult($"Hello, {query.Name}!");
}
```

Register generated services in the host and inject the mediator:

```csharp
using LinKit.Core;
using LinKit.Core.Cqrs;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddLinKitCqrs();
var app = builder.Build();

app.MapGet("/greeting/{name}", async (string name, IMediator mediator, CancellationToken ct) =>
    await mediator.QueryAsync(new GetGreetingQuery(name), ct));

app.Run();
```

## Package versions

Packages follow independent semantic versions. Current project versions are:

| Package                  | Version | Package                      | Version |
| ------------------------ | ------: | ---------------------------- | ------: |
| `LinKit.Core`            |   4.1.1 | `LinKit.Data`                |   2.6.1 |
| `LinKit.Grpc`            |   2.3.1 | `LinKit.Json`                |   1.2.1 |
| `LinKit.Messaging.Kafka` |   1.5.1 | `LinKit.Messaging.RabbitMQ`  |   1.6.1 |
| `LinKit.Outbox`          |   2.1.1 | `LinKit.Outbox.Data`         |   2.0.1 |
| `LinKit.Caching`         |   1.5.1 | `LinKit.Resilience`          |   1.3.1 |
| `LinKit.Tenancy`         |   2.0.1 | `LinKit.Sagas`               |   2.0.1 |
| `LinKit.AI`              |   1.0.0 |                              |         |
| `LinKit.Engine.Monolith` |   4.1.1 | `LinKit.Engine.Microservice` |   4.1.1 |

`LinKit.Engine.Monolith` and `LinKit.Engine.Microservice` are the only packages that do not version independently: both track the `LinKit.Core` version in the same commit, so a bundle version names exactly one release line.

These are repository project metadata values. Core 3.0.0, Data 2.0.0, and gRPC 2.0.0 included generated namespace changes, and Core 4.0.0 removed the metadata-only `[CacheAside]`, `[InvalidateCache]`, `[Retry]`, `[CircuitBreaker]` and `[Timeout]` attributes in favour of `ICacheProvider` and `ResiliencePipeline`; see each package README for migration notes.

## Build and test from source

From this directory:

```powershell
dotnet restore LinKit.sln
dotnet build LinKit.sln -c Release --no-restore
dotnet test Test\LinKit.Messaging.Tests\LinKit.Messaging.Tests.csproj -c Release
```

SQLite integration coverage runs in the regular test suite. Additional ADO.NET provider integration tests run when their connection-string environment variables are set; see [Outbox.Data testing instructions](./LinKit.Outbox.Data/README.md).

Publish/run the .NET 11 AOT smoke app for the target RID:

```powershell
dotnet publish Test\LinKit.AotSmoke\LinKit.AotSmoke.csproj -c Release -r win-x64 -warnaserror:IL2026,IL2060,IL2091,IL3050
.\Test\LinKit.AotSmoke\bin\Release\net11.0\win-x64\publish\LinKit.AotSmoke.exe
```

## Publish packages to NuGet.org

Versioning, the full release gate, package inspection, CI publishing through OIDC and the manual `dotnet nuget push`
fallback are documented in:

- [PUBLISHING.md](./PUBLISHING.md) — maintainer guide (Git workflow, version rules, pack, publish, rollback).
- [docs/git-handbook-linkit.html](../docs/git-handbook-linkit.html) — interactive handbook; section 8b covers
  NuGet.org publishing end to end.

Short version: versions live in the `.csproj` files, pushing an annotated `v<version>` tag triggers
`.github/workflows/publish.yml`, and the tag must match the packed `LinKit.Core` version.

## Native AOT and delivery guarantees

- Register `System.Text.Json` generated contexts for messages and JSON columns.
- Review trimming/AOT warnings in the complete consuming application.
- Publish and run the actual RID; a successful library build is not an AOT test.
- Kafka and RabbitMQ delivery can be repeated; use idempotent handlers.
- Durable Outbox atomicity requires the same database connection/transaction as the business write.
- Saga and cache in-memory implementations are volatile; use a durable/distributed implementation where required.

For module behavior, startup sequences, database semantics, source-generation boundaries, testing, and known gaps, read the [architecture and code-generation guide](./ARCHITECTURE_AND_CODEGEN_GUIDE.md).

## License

MIT, as declared in the NuGet package metadata. See the [MIT license text](https://opensource.org/license/mit/).

