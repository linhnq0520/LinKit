# Changelog

Every package in this repository is versioned independently, so entries are grouped by package
name and a package that is not mentioned did not ship in that release. The authoritative version
stays the `<Version>` element in each package's `.csproj`; this file records what changed and why.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the project
adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## Release v4.2.1 - 2026-12-26

Patch release so the monolith/microservice bundles carry the new caching lock helpers and the AI streaming
release. `LinKit.Core` and both `LinKit.Engine.*` bundles move to 4.2.1; no public API changed in Core or the
bundles themselves.

| Package | Version |
| --- | --- |
| LinKit.Core, LinKit.Engine.Monolith, LinKit.Engine.Microservice | 4.2.1 |
| LinKit.Caching | 1.7.0 |
| LinKit.AI | 1.1.0 |

### Added

- Caching 1.7.0: `Resp2RedisClient.SetIfNotExistsAsync` (atomic `SET key value PX ttl NX`) and
  `CompareAndDeleteAsync` (Lua compare-and-delete) for distributed locks, leader election and safe lock release.
- AI 1.1.0: `IAiChatClient.CompleteStreamingAsync` and `AiAgentRequest.OnToken`; `OpenAiCompatibleChatClient`
  parses OpenAI-compatible SSE `stream: true` content deltas and tool-call fragments while local/custom clients
  keep deterministic chunked streaming fallback.

## Release v4.2.0 - 2026-12-25

Hardening and performance release across the runtime packages. `LinKit.Core` and both `LinKit.Engine.*`
bundles move to 4.2.0; the other packages take a minor bump each.

| Package | Version |
| --- | --- |
| LinKit.Core, LinKit.Engine.Monolith, LinKit.Engine.Microservice | 4.2.0 |
| LinKit.Data | 2.7.0 |
| LinKit.Caching | 1.6.0 |
| LinKit.Outbox | 2.2.0 |
| LinKit.Outbox.Data | 2.1.0 |
| LinKit.Resilience | 1.4.0 |
| LinKit.Sagas | 2.1.0 |
| LinKit.Tenancy | 2.1.0 |
| LinKit.Grpc | 2.4.0 |
| LinKit.Json | 1.3.0 |
| LinKit.Messaging.Kafka | 1.6.0 |
| LinKit.Messaging.RabbitMQ | 1.7.0 |
| LinKit.AI | 1.0.0 (first release, see below) |

### Added

- Data: fluent joins up to four tables (`JoinedQuery3`/`JoinedQuery4`), `GroupBy`/`Having`/`WhereExists`, migration
  repositories bound to the migration transaction.
- Generator: class-level `[ApiRouteGroup]`, `[CqrsContext]` assembly-wide handler discovery.
- Outbox: lease fencing through `LockOwner` and `OutboxLeaseLostException`, retention purge, jitter and byte-level
  handoff to the broker.
- gRPC: `LinKitGrpcOptions` (`MaxChannels`, `ConfigureChannel`), trailer error code mapping.
- Kafka/RabbitMQ: new tunables, consumer supervision and publisher confirms for retry/dead-letter publishes.

### Changed

- Caching: bounded eviction, socket cap, idle PING, found-based lookups and single-flight invalidation races.
- Resilience: one breaker failure per operation, generation-aware outcomes, capped jitter and `RetryAfter`.
- Sagas: detached copies from the in-memory repository, optimistic concurrency.
- Tenancy: missing tenant no longer creates an empty scope; header validation.
- Json: bounded path cache and `JsonNode` buffer conversion.
- Build: per-package coverage floors, package validation baseline hook, generator driver tests.

## LinKit.AI 1.0.0 - 2026-12-24

First release of the provider-agnostic AI package.

### Added

- `IAiChatClient`, `IAiEmbeddingGenerator`, `IAiTool`, `IAiToolCatalog`, `IAiAgent`, `ILocalAiPlanner` contracts.
- `AiAgent` tool-calling loop with allowlisted tools, result truncation, error-as-result handling, accumulated usage
  and per-call trace (`name`, `arguments`, `result`, `succeeded`, `durationMs`).
- `OpenAiCompatibleChatClient` and `OpenAiCompatibleEmbeddingGenerator` for OpenAI, DeepSeek, Ollama, LM Studio,
  vLLM and similar endpoints, serialized through the source-generated `AiJsonContext`.
- `LocalChatClient` offline deterministic provider, `HashingEmbeddingGenerator` (diacritic-folding unigram/bigram
  vectors) and `InMemoryVectorIndex` with cosine search.
- `AddLinKitAi` registration for clients, embeddings, vector index, tool catalog and agent.
- Multi-target `net8.0`, `net9.0`, `net10.0` with XML documentation, README and xUnit tests covering providers,
  agent loop, local planner, embeddings/index and DI registration.

## 4.1.1 - 2026-11-28

Patch release for the CQRS pipeline generator. `LinKit.Core` packs the generator, so the fix ships
there; both `LinKit.Engine.*` bundles take the same version because they always track `LinKit.Core`.

### Fixed

- `[CqrsBehavior]` silently ignored a target that was a **base class** of the request. The generated
  marker set held only the request type and `ITypeSymbol.AllInterfaces`, which never contains base
  classes, so `[CqrsBehavior(typeof(BackgroundJobCommand))]` was neither registered in DI nor woven
  into the generated pipeline. The failure was silent by design of the fast path: the affected request
  compiled and ran through the zero-behavior `HandleVoidRequest`, with no diagnostic and no log. The
  generator now walks the inheritance chain, so class targets resolve for every derived request, and a
  generic constraint that names a base class (`where TRequest : BackgroundJobCommand`) matches too.
  Interface targets, `typeof(object)`/`typeof(IRequest<>)` targets and the generated execution order
  are unchanged.
- `[CqrsBehavior]` allowed multiple attributes but only the first target was read by the generator.
  The generator now collects every target; overlapping targets for the same behavior are de-duplicated
  per request and use the lowest matching `Order`.
- Behavior applicability now compares Roslyn type symbols, so closed generic targets and generic
  constraints distinguish their type arguments instead of matching only by cleaned type names. Open
  generic targets remain supported, and behavior ordering is deterministic when `Order` values tie.
- `MonolithSample` declares `BackgroundJobTrackingBehavior` against `BackgroundJobCommand`, and the
  CQRS test suite now asserts both directions: the behavior runs for a derived job command and stays
  out of an unrelated command. That pair is the regression guard for the fix above.
- Background-job runners now clamp `MaxParallel` to at least one, track scheduled and manual executions,
  await active work during shutdown, and defer resource disposal until that work completes. Manager
  job lookup is case-insensitive and its configuration-change subscription is disposed on shutdown.
  Shutdown wait cancellation no longer poisons the cached stop task, configuration reload stops runners
  asynchronously outside the manager lock, retry-delay cancellation exits cleanly, and execution scopes
  asynchronously dispose services that implement only `IAsyncDisposable`.
- The scheduler now chooses the first occurrence of an ambiguous daylight-saving time. Core diagnostics
  correctly classify generic commands and measure durations without allocating a `Stopwatch` object;
  command classification is cached per closed tracing behavior type.
- Message-consume scopes now dispose every interceptor in reverse order even when a disposer fails, and
  their composite handle is idempotent. `Singleton<T>` now safely publishes its set-once instance to
  concurrent readers.
- Validation result and exception factories now reject null validation inputs instead of creating failed
  results with empty error collections.

## 4.1.0 - 2026-11-21

The release that introduces the bundle packages below. No existing package changed its public API;
`LinKit.Core` is republished at 4.1.0 only so that a bundle version always names a `LinKit.Core`
version from the same release. The entries describe how the packages are built and verified, which is
why they matter to consumers.

### Added

- `LinKit.Engine.Monolith` and `LinKit.Engine.Microservice`, two dependency bundles that install the
  whole stack with one `PackageReference`. They contain no code; their only contract is the
  dependency list, which is generated from each child package's own version at pack time, so a
  bundle can never pin a stale version. The two differ by `LinKit.Grpc` only.
- Both bundles ship a `buildTransitive` guard, diagnostic `LINKITENGINE001`, that warns when a project
  references the bundle and one of the packages in its profile directly. Excluded broker clients are
  allowed alongside a bundle. A direct reference overrides the
  version the bundle supplies, which is the usual origin of an NU1605 package downgrade error, and
  that error never names the bundle. The guard is a warning, not an error, because deliberately
  taking one child package ahead of the next release line is legitimate; set
  `LinKitEngineGuardEnabled=false` to silence it.
- Release policy documented in `publish.md`: when any package takes a breaking major bump,
  `LinKit.Core` and both bundles take a major bump with it. Otherwise a consumer pinned to a bundle
  patch could receive a breaking child major through what reads as a routine upgrade.
- Broker clients are deliberately absent from both bundles. `LinKit.Messaging.Kafka` and
  `LinKit.Messaging.RabbitMQ` are added explicitly by the process that publishes, because a bundle
  that picked one would force that broker's native dependencies on every consumer.
- The bundle versions track `LinKit.Core` exactly, and the release and CI workflows now fail if a
  bundle's dependency list or version drifts from its profile, since neither shows up as a build or
  restore error.
- SourceLink metadata (`PublishRepositoryUrl`, `EmbedUntrackedSources`) is embedded in every
  package, so stepping into `LinKit.*` from a project that consumed the `.nupkg` opens the real
  source file instead of decompiled IL. The provider is a `PrivateAssets="all"` build dependency
  and never appears in a consumer's dependency list.
- CI now runs the test suite on `net8.0`, `net9.0` and `net10.0` rather than `net10.0` alone, and
  fails below a line-coverage floor.
- CI runs the provider integration tests against real PostgreSQL, MySQL and SQL Server instances
  instead of skipping them, because a SQLite-only run cannot prove dialect-specific SQL.

### Fixed

- The publish workflow required every package to share one tag version, which a repository of
  independently versioned packages can never satisfy. Each package is now validated against its own
  nuspec id and version, the package count is checked against the number of packable projects, and a
  version that would move a package backwards on nuget.org fails the release instead of being
  pushed.
- Coverage collection silently produced no data because `coverlet.collector` was never referenced
  by the test projects.

## Release history

Package versions are deliberately not repeated here: the [releases page][releases] holds the notes
generated for each published tag, and the `.csproj` files hold the current versions.

[releases]: https://github.com/linhnq0520/LinKit/releases
