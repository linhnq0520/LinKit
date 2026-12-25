using System;
using System.Net.Http;
using LinKit.AI.Providers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LinKit.AI;

/// <summary>Dependency injection helpers for LinKit AI.</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the AI chat client, embedding generator, vector index, tool catalog and agent selected by
    /// <see cref="LinKitAiOptions"/>. Chat provider defaults to <c>Local</c> so the application runs without keys;
    /// set <see cref="LinKitAiOptions.Provider"/> to <c>OpenAiCompatible</c> to call a remote endpoint.
    /// </summary>
    /// <param name="services">Service collection to extend.</param>
    /// <param name="configure">Callback that configures the AI options.</param>
    /// <returns>The same service collection, to allow chaining.</returns>
    public static IServiceCollection AddLinKitAi(
        this IServiceCollection services,
        Action<LinKitAiOptions> configure
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        services.Configure(configure);

        services.TryAddSingleton<InMemoryVectorIndex>();
        services.TryAddSingleton<IAiEmbeddingGenerator>(provider =>
        {
            LinKitAiOptions options = provider
                .GetRequiredService<IOptions<LinKitAiOptions>>()
                .Value;
            if (options.UsesRemoteEmbeddings)
            {
                return new OpenAiCompatibleEmbeddingGenerator(
                    new HttpClient { Timeout = options.Timeout },
                    provider.GetRequiredService<IOptions<LinKitAiOptions>>(),
                    provider.GetService<ILogger<OpenAiCompatibleEmbeddingGenerator>>()
                );
            }

            return new HashingEmbeddingGenerator(options.EmbeddingDimensions);
        });

        services.TryAddSingleton<IAiChatClient>(provider =>
        {
            LinKitAiOptions options = provider
                .GetRequiredService<IOptions<LinKitAiOptions>>()
                .Value;
            if (options.UsesRemoteChat)
            {
                return new OpenAiCompatibleChatClient(
                    new HttpClient { Timeout = options.Timeout },
                    provider.GetRequiredService<IOptions<LinKitAiOptions>>(),
                    provider.GetService<ILogger<OpenAiCompatibleChatClient>>()
                );
            }

            return new LocalChatClient(
                provider.GetRequiredService<IOptions<LinKitAiOptions>>(),
                provider.GetServices<ILocalAiPlanner>()
            );
        });

        services.TryAddScoped<IAiToolCatalog>(provider => new AiToolCatalog(
            provider.GetServices<IAiTool>()
        ));
        services.TryAddScoped<IAiAgent, AiAgent>();

        return services;
    }
}
