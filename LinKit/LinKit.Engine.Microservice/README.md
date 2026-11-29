# LinKit.Engine.Microservice

`LinKit.Engine.Microservice` is a dependency bundle: it contains no types of its own. It is [`LinKit.Engine.Monolith`](https://www.nuget.org/packages/LinKit.Engine.Monolith) plus `LinKit.Grpc` - exactly one difference - so a service can install the whole stack, including generated gRPC adapters, with one reference.

```shell
dotnet add package LinKit.Engine.Microservice
```

## What it installs

| Package              | Purpose                                                                            |
| -------------------- | ---------------------------------------------------------------------------------- |
| `LinKit.Core`        | CQRS contracts/mediator, generated DI/endpoints/jobs/mapping, messaging contracts. |
| `LinKit.Data`        | ADO.NET repositories, schema synchronization, migrations, LINQ/fluent query APIs.  |
| `LinKit.Json`        | Allocation-conscious JSON path navigation and typed value accessors.               |
| `LinKit.Caching`     | In-memory and Native AOT hybrid Redis cache provider.                              |
| `LinKit.Resilience`  | Explicit retry, timeout, and circuit-breaker pipeline.                             |
| `LinKit.Tenancy`     | Async-flow tenant context and explicit message-header helpers.                     |
| `LinKit.Outbox`      | Outbox/Inbox contracts, in-memory stores, publisher and retry options.             |
| `LinKit.Outbox.Data` | Durable provider-neutral ADO.NET outbox/inbox stores.                              |
| `LinKit.Sagas`       | Saga step coordination and repository abstraction.                                 |
| `LinKit.Grpc`        | Source-generated gRPC server and client adapters for LinKit CQRS requests.         |

The source generators ship inside `LinKit.Core`, `LinKit.Data` and `LinKit.Grpc` under `analyzers/dotnet/cs`, with `buildTransitive` targets that keep them running for consumers who reference the generators indirectly. Installing this bundle therefore gives you the same code generation as referencing the individual packages.

`LinKit.Grpc` brings `Grpc.AspNetCore` transitively, which pulls `Grpc.Tools` and `Google.Protobuf`. That is why this bundle is not the default choice for a process that never speaks gRPC - see below.

## When to use it, and when not to

Use it for a service that owns its own data and cache, exposes or consumes gRPC, and needs outbox/saga coordination.

Use the individual packages instead when:

- **The process publishes to Kafka or RabbitMQ.** Broker clients are deliberately not part of this bundle. Add `LinKit.Messaging.Kafka` or `LinKit.Messaging.RabbitMQ` explicitly, so the choice stays visible in the project file where a reviewer can see which broker a service is coupled to.
- **The process is a worker with no inbound gRPC.** `LinKit.Engine.Monolith` gives the same stack without the gRPC toolchain.
- **The service only needs a client to one remote API.** Referencing `LinKit.Grpc` alone is enough.

## Do not mix with individual LinKit packages

Pick one source of versions for packages included in the bundle. `LINKITENGINE001` warns if the project directly references one of those packages alongside `LinKit.Engine.Microservice`. The intentionally excluded broker clients (`LinKit.Messaging.Kafka` and `LinKit.Messaging.RabbitMQ`) can be added directly without triggering the guard.

The package ships a `buildTransitive` guard for exactly this. When both kinds of reference are present the build emits:

```text
warning LINKITENGINE001: This project references LinKit.Engine.Microservice and also these LinKit packages directly: LinKit.Grpc. A direct reference overrides the version the bundle supplies...
```

It is a warning rather than an error because deliberately taking one child package ahead of the next release line is legitimate. When that is what you mean, set `LinKitEngineGuardEnabled=false` (or suppress `LINKITENGINE001`) and keep the override documented in the project file.

An `NU1605` message such as `A -> B -> LinKit.Caching (>= 1.5.1)` next to `A -> LinKit.Caching (>= 1.3.1)` is the same conflict seen from the other side: one project is on a newer release line than the other. Aligning both on the same bundle, or on the same version, is the fix; suppressing `NU1605` is not.

## Do not reference code from this package

This package has no public API, and it never will. Add the bundle to get the dependency graph, then write code against the types in `LinKit.Core`, `LinKit.Grpc` and the rest. The empty assembly exists only because a package with no build output would drop its XML documentation from `lib/<tfm>/`, which is what the packaging checks verify.

## Versions

The bundle's version is always equal to the version of `LinKit.Core` in the same release, so `LinKit.Engine.Microservice 4.1.1` names exactly one release line. Dependencies are pinned at pack time to each package's own version; the bundle is never edited by hand when a child package is bumped.

## License

MIT. See the [repository license](https://github.com/linhnq0520/LinKit/blob/main/LICENSE).
