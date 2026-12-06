using CommerceSample.BuildingBlocks.Modules;
using CommerceSample.Modules.Assistant.Chat;
using CommerceSample.Modules.Assistant.Rag;
using LinKit.Core.Endpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CommerceSample.Modules.Assistant;

/// <summary>
/// Assistant module: a RAG chatbot over the markdown knowledge base plus deterministic order and catalog tools.
/// It depends on other modules only through their contracts.
/// </summary>
[ApiRouteGroup("api/assistant", Tag = "Assistant")]
public sealed class AssistantModule : IModule
{
    /// <inheritdoc/>
    public string Name => "Assistant";

    /// <inheritdoc/>
    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<AssistantOptions>(
            configuration.GetSection(AssistantOptions.SectionName)
        );

        services.AddHttpClient(
            "assistant",
            (provider, client) =>
            {
                AssistantOptions options = provider
                    .GetRequiredService<IOptions<AssistantOptions>>()
                    .Value;
                client.Timeout = options.Timeout;
            }
        );

        // Offline provider by default; switch to OpenAiCompatible in configuration for OpenAI, Ollama or LM Studio.
        services.AddSingleton<HashingEmbeddingGenerator>();
        services.AddSingleton<OpenAiCompatibleEmbeddingGenerator>();
        services.AddSingleton<IEmbeddingGenerator>(provider =>
        {
            AssistantOptions options = provider
                .GetRequiredService<IOptions<AssistantOptions>>()
                .Value;
            return options.UsesRemoteEmbeddings
                ? provider.GetRequiredService<OpenAiCompatibleEmbeddingGenerator>()
                : provider.GetRequiredService<HashingEmbeddingGenerator>();
        });

        services.AddSingleton<LocalAssistantAnswerer>();
        services.AddSingleton<OpenAiCompatibleAnswerer>();
        services.AddSingleton<IAssistantAnswerer>(provider =>
        {
            AssistantOptions options = provider
                .GetRequiredService<IOptions<AssistantOptions>>()
                .Value;
            return options.UsesRemoteChat
                ? provider.GetRequiredService<OpenAiCompatibleAnswerer>()
                : provider.GetRequiredService<LocalAssistantAnswerer>();
        });

        services.AddSingleton<IKnowledgeBase, KnowledgeBase>();
        services.AddHostedService<KnowledgeIndexHostedService>();
        services.AddScoped<AssistantService>();
    }
}
