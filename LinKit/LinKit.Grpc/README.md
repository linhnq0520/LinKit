# LinKit.Grpc

`LinKit.Grpc` packages a Roslyn generator and runtime adapters that connect CQRS request types to protobuf-generated gRPC service/client types. You still define and compile `.proto` contracts with the gRPC tooling; LinKit generates adapters and property mapping for supported shapes.

## Install

```shell
dotnet add package LinKit.Core
dotnet add package LinKit.Grpc
dotnet add package Grpc.AspNetCore
```

The application also needs generated C# code for its protobuf contracts, usually produced by `Grpc.Tools` in the contract/server project. Add the required gRPC tooling package to that project.

## Expose a CQRS query as a server RPC

Given a protobuf service:

```protobuf
syntax = "proto3";
option csharp_namespace = "MyApp.Contracts";

service InventoryService {
  rpc CheckStock (CheckStockRequest) returns (CheckStockResponse);
}

message CheckStockRequest {
  string product_code = 1;
  int32 quantity = 2;
}

message CheckStockResponse {
  bool available = 1;
  int32 remaining = 2;
}
```

Declare the CQRS request and handler:

```csharp
using LinKit.Core.Cqrs;
using LinKit.Grpc;
using MyApp.Contracts;

[GrpcEndpoint(typeof(InventoryService.InventoryServiceBase), "CheckStock")]
public sealed class CheckStockQuery : IQuery<CheckStockResponse>
{
    public string ProductCode { get; set; } = string.Empty;
    public int Quantity { get; set; }
}

[CqrsHandler]
public sealed class CheckStockHandler : IQueryHandler<CheckStockQuery, CheckStockResponse>
{
    public Task<CheckStockResponse> HandleAsync(
        CheckStockQuery query,
        CancellationToken cancellationToken) =>
        Task.FromResult(new CheckStockResponse
        {
            Available = query.Quantity <= 50,
            Remaining = Math.Max(0, 50 - query.Quantity)
        });
}
```

Register the gRPC server and map generated services:

```csharp
builder.Services.AddGrpc();
builder.Services.AddLinKitCqrs();
builder.Services.AddLinKitGrpcServer();

var app = builder.Build();
app.MapLinKitGrpcServices();
app.Run();
```

The generated service adapter maps the protobuf request into the CQRS request, invokes the mediator, and maps the handler response back to the protobuf response. Validate property names/types and generated source for nested or custom mappings; the generator supports defined property/list mapping patterns, not arbitrary object mapping.

## Call a remote RPC through `IGrpcMediator`

In a client compilation, annotate the CQRS request with the generated protobuf client and RPC method name:

```csharp
using LinKit.Core.Cqrs;
using LinKit.Grpc;
using MyApp.Contracts;

[GrpcClient(typeof(InventoryService.InventoryServiceClient), "CheckStockAsync")]
public sealed class CheckStockRemoteQuery : IQuery<CheckStockResponse>
{
    public string ProductCode { get; set; } = string.Empty;
    public int Quantity { get; set; }
}
```

Register the generated mediator and the client graph. `AddLinKitGrpc(baseAddress)` is the composition root: it registers the channel provider plus the default interceptor provider, metadata provider and client factory. `AddLinKitGrpcClient()` (generated) supplies the generated clients and the remote mediator.

```csharp
builder.Services.AddLinKitCqrs();
builder.Services.AddLinKitGrpcClient();
builder.Services.AddLinKitGrpc("https://inventory.example.net"); // channel + defaults
```

Register your own `IGrpcChannelProvider` or `IGrpcInterceptorProvider` _after_ `AddLinKitGrpc` to override a default; the last registration wins. `AddGrpcChannel(address)` still exists for callers that compose their own graph and registers only the channel provider.

gRPC generated types and registration extensions use the project's `<RootNamespace>.Generated` namespace. The generator emits a global using for the current assembly; when calling a generated extension from a referenced contracts/service project, import that project's generated namespace explicitly.

### Client mapping behavior

- Generated **client** mapping applies the same type transforms as the server — `Guid` <-> `string`, `DateTime`/`DateTimeOffset` <-> `Timestamp`, enum <-> `int` — including response constructor parameters. Previously, client code using these types failed to compile.
- Client handler method names are suffixed with the request type, so two request types mapped to the same RPC method no longer collide.
- Response constructor selection is deterministic: the widest fully-mappable constructor is chosen, ordered by arity then signature.
- Generated client awaits use `ConfigureAwait(false)`, and `DefaultGrpcClientFactory` creates each channel exactly once (`Lazy`), preventing duplicate-channel leaks under concurrency.

### Upgrade to 2.0

Generated gRPC adapters and DI extensions now use the consuming assembly's `<RootNamespace>.Generated` namespace rather than a shared LinKit namespace. The current assembly receives a generated global using; add an explicit using for a referenced assembly's generated namespace when calling its generated registration or mapping APIs.

`AddGrpcChannel` registers `DefaultGrpcChannelProvider`, which reuses a channel for each generated gRPC client type. For multiple service addresses, implement the provider:

```csharp
using System.Collections.Concurrent;
using Grpc.Core;
using Grpc.Net.Client;
using LinKit.Grpc;

public sealed class ServiceChannelProvider(IConfiguration configuration) :
    IGrpcChannelProvider, IDisposable
{
    private readonly ConcurrentDictionary<Type, GrpcChannel> _channels = new();

    public GrpcChannel GetChannelFor<TClient>() where TClient : ClientBase =>
        _channels.GetOrAdd(typeof(TClient), clientType =>
        {
            var address = configuration[$"GrpcClients:{clientType.Name}"]
                ?? throw new InvalidOperationException(
                    $"No gRPC address configured for {clientType.Name}.");
            return GrpcChannel.ForAddress(address);
        });

    public void Dispose()
    {
        foreach (var channel in _channels.Values)
        {
            channel.Dispose();
        }
    }
}
```

```csharp
builder.Services.AddGrpcChannelProvider<ServiceChannelProvider>();
```

Then use the generated remote mediator:

```csharp
var response = await grpcMediator.QueryAsync(
    new CheckStockRemoteQuery { ProductCode = "SKU-42", Quantity = 3 },
    cancellationToken);
```

## Interceptors and metadata

Providers are per client type and use the actual public interfaces:

```csharp
public sealed class AppInterceptorProvider : IGrpcInterceptorProvider
{
    public Interceptor[] GetInterceptorsFor<TClient>() => [];
}

public sealed class AppMetadataProvider : IMetadataProvider
{
    public Metadata? GetMetadata() => new Metadata();
}
```

Register them with the service collection helpers:

```csharp
builder.Services.AddGrpcInterceptorProvider<AppInterceptorProvider>();
builder.Services.AddGrpcMetadataProvider<AppMetadataProvider>();
```

Metadata is requested for each outgoing RPC. Do not put untrusted or secret values into logs. Configure authentication/TLS and deadlines using application-specific gRPC options/interceptors.

## Runtime and AOT considerations

- Reuse channels and dispose the provider with the host; do not create a channel per request.
- Keep client/server protobuf contracts compatible across deployments.
- Client factory activation uses generated activators when available; a reflection-based activation fallback may remain for unregistered client types.
- This package's source generation does not certify AOT safety for every gRPC runtime, protobuf type, interceptor, or application configuration. Enable trim/AOT analyzers and publish/run the target application for its RID.

## License

MIT. See the [repository license](https://github.com/linhnq0520/LinKit/blob/main/LICENSE).

## Reliability hardening

- `DefaultGrpcClientFactory` no longer caches channels. It re-reads the channel provider and rebuilds the invoker/client when the provider hands back a different (or recreated) channel, so LRU eviction cannot leave a disposed channel in use.
- `IGrpcChannelProvider` is registered through a factory, so the container disposes its `SocketsHttpHandler` pools.
- Header values are converted with invariant culture and support `Nullable<T>`, enums, GUIDs and date/time types.
- `GrpcResultMapper` reads a `linkit-error-code` trailer when the server provides one.

### Channel options

- `AddLinKitGrpc(address, options => ...)` accepts `LinKitGrpcOptions` (`MaxChannels`, `ConfigureChannel`). Use `ConfigureChannel` to set a custom `HttpHandler`, message-size limits, keep-alive settings or a `ServiceConfig`.
