using CommerceSample.BuildingBlocks;
using CommerceSample.BuildingBlocks.Json;
using CommerceSample.BuildingBlocks.Modules;
using CommerceSample.Infrastructure;
using CommerceSample.Modules.Assistant;
using CommerceSample.Modules.Catalog;
using CommerceSample.Modules.Fulfillment;
using CommerceSample.Modules.Fulfillment.Domain;
using CommerceSample.Modules.Orders;
using LinKit.Caching;
using LinKit.Core.BackgroundJobs;
using LinKit.Core.Messaging;
using LinKit.Data;
using LinKit.Messaging.RabbitMQ;
using LinKit.Outbox;
using LinKit.Outbox.Data;
using LinKit.Sagas;
using LinKit.Tenancy;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

// ---------------------------------------------------------------------------------------------------------------
// Composition root: the host knows the modules, not their internals. Each module registers the contracts other
// modules may consume; handlers, endpoints, migrations and saga steps are discovered by the source generators.
// ---------------------------------------------------------------------------------------------------------------

builder.Services.AddProblemDetails();

IModule[] modules =
[
    new CatalogModule(),
    new OrdersModule(),
    new FulfillmentModule(),
    new AssistantModule(),
];

builder.Services.AddModules(builder.Configuration, modules);

builder.Services.AddLinKitCqrs();
builder.Services.AddLinKitDependency(); // [AddScoped] services: saga steps, gateways, module implementations
builder.Services.AddLinKitTenancy();

// Messaging: broker adapters + generated IMessagePublisher and consumer hosted services.
builder.Services.AddLinKitRabbitMQ(builder.Configuration);
builder.Services.AddHostedService<RabbitMqTopologyInitializer>(); // must start before the consumer
builder.Services.AddLinKitMessaging();

// JSON contexts keep messaging, Redis and LinKit.Data JSON columns reflection-free.
LinKitMessageJson.AddContext(CommerceJsonContext.Default);

// Transactional outbox + idempotent inbox over the same PostgreSQL database.
builder.Services.AddLinKitAdoNetOutbox(options =>
{
    options.BatchSize = 50;
    options.PollInterval = TimeSpan.FromSeconds(2);
    options.StopBatchOnFailure = true;
    options.ProcessedRetention = TimeSpan.FromDays(7);
});

// Data access: PostgreSQL, tenant filtering from the ambient tenant and automatic schema/migration runs.
string connectionString =
    builder.Configuration.GetConnectionString("Postgres")
    ?? "Host=localhost;Port=5432;Database=commerce;Username=commerce;Password=commerce";

builder.Services.AddLinKitData(options =>
{
    options.UseConnection(DatabaseDialect.PostgreSql, () => new NpgsqlConnection(connectionString));
    options.UseTenantId(services => services.GetService<ITenantAccessor>()?.Current?.TenantId);
    options.AutoSyncSchema = true;
    options.RunMigrations = true;
    options.UseJsonSerializerContext(CommerceJsonContext.Default);
});

// Sagas: in-memory repository is fine for the sample. A production deployment registers a durable
// ISagaRepository before AddLinKitSagas; the options below would then be removed.
builder.Services.AddLinKitSagas<OrderFulfillmentSagaData>();

// Background jobs: the generator wires the keyed mapper and the manager; the file describes the schedules.
builder.AddBackgroundJobs("BackgroundJobsConfig.json");

// Cache: Redis L2 in front of an in-memory L1. A missing Redis turns into misses, not a failed request.
string cacheProvider = builder.Configuration["Cache:Provider"] ?? "Memory";
if (string.Equals(cacheProvider, "Redis", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddLinKitRedisCaching(
        new LinKitRedisOptions
        {
            Host = builder.Configuration["Redis:Host"] ?? "localhost",
            Port = builder.Configuration.GetValue("Redis:Port", 6379),
            Database = builder.Configuration.GetValue("Redis:Database", 0),
            DefaultTtl = TimeSpan.FromMinutes(
                builder.Configuration.GetValue("Redis:DefaultTtlMinutes", 10)
            ),
            ClusterMode = builder.Configuration.GetValue("Redis:ClusterMode", false),
        }
    );
}
else
{
    builder.Services.AddLinKitCaching();
}

builder.Services
    .AddHealthChecks()
    .AddCheck<PostgresHealthCheck>("postgres")
    .AddCheck<RabbitMqHealthCheck>("rabbitmq");

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

WebApplication app = builder.Build();

app.Logger.LogInformation(
    "CommerceSample composed from modules: {Modules}.",
    string.Join(", ", modules.Select(module => module.Name))
);

app.UseGeneratedExceptionHandler();
app.UseMiddleware<TenantResolutionMiddleware>();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.MapHealthChecks("/health");
app.MapGet("/", () => Results.Redirect("/swagger")).ExcludeFromDescription();
app.MapGeneratedEndpoints();

app.Run();

/// <summary>Exposed so integration tests can use <c>WebApplicationFactory&lt;Program&gt;</c>.</summary>
public partial class Program;

namespace CommerceSample.Infrastructure
{
    /// <summary>Fails when PostgreSQL is unreachable or the application connection is misconfigured.</summary>
    public sealed class PostgresHealthCheck : IHealthCheck
    {
        private readonly string _connectionString;

        public PostgresHealthCheck(IConfiguration configuration)
        {
            string connectionString =
                configuration.GetConnectionString("Postgres")
                ?? "Host=localhost;Port=5432;Database=commerce;Username=commerce;Password=commerce";
            var builder = new NpgsqlConnectionStringBuilder(connectionString)
            {
                // Health probes must fail fast; the application connection can keep its normal timeout.
                Timeout = 3,
                CommandTimeout = 3,
            };
            _connectionString = builder.ConnectionString;
        }

        public async Task<HealthCheckResult> CheckHealthAsync(
            HealthCheckContext context,
            CancellationToken cancellationToken = default
        )
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken
                );
                timeout.CancelAfter(TimeSpan.FromSeconds(5));

                await using var connection = new NpgsqlConnection(_connectionString);
                await connection.OpenAsync(timeout.Token);
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT 1";
                command.CommandTimeout = 3;
                _ = await command.ExecuteScalarAsync(timeout.Token);
                return HealthCheckResult.Healthy("PostgreSQL answered SELECT 1.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Cancellation is not a database failure; let the health pipeline report it as cancelled.
                throw;
            }
            catch (Exception ex)
            {
                return HealthCheckResult.Unhealthy("PostgreSQL is unreachable.", ex);
            }
        }
    }

    /// <summary>Fails when the RabbitMQ connection cannot be opened.</summary>
    public sealed class RabbitMqHealthCheck(
        LinKit.Messaging.RabbitMQ.RabbitMqConnectionFactory factory
    ) : IHealthCheck
    {
        public Task<HealthCheckResult> CheckHealthAsync(
            HealthCheckContext context,
            CancellationToken cancellationToken = default
        )
        {
            try
            {
                bool open = factory.IsConnected;
                return Task.FromResult(
                    open
                        ? HealthCheckResult.Healthy("RabbitMQ connection is open.")
                        : HealthCheckResult.Unhealthy("RabbitMQ connection is closed.")
                );
            }
            catch (Exception ex)
            {
                return Task.FromResult(
                    HealthCheckResult.Unhealthy("RabbitMQ is unreachable.", ex)
                );
            }
        }
    }
}
