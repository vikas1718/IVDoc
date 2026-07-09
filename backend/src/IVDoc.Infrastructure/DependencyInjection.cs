using IVDoc.Application;
using Microsoft.Extensions.DependencyInjection;
using IVDoc.Infrastructure.OpenAI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Http.Resilience;

namespace IVDoc.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddIVDocInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<InMemoryPlatformStore>();
        services.AddSingleton<IProcessingJobStore>(sp => sp.GetRequiredService<InMemoryPlatformStore>());
        services.AddSingleton<ISessionStore>(sp => sp.GetRequiredService<InMemoryPlatformStore>());
        services.AddSingleton<IProjectStore>(sp => sp.GetRequiredService<InMemoryPlatformStore>());
        services.AddSingleton<IApiKeyStore>(sp => sp.GetRequiredService<InMemoryPlatformStore>());
        var postgres = configuration.GetConnectionString("Postgres")
                       ?? configuration.GetConnectionString("DefaultConnection")
                       ?? configuration["POSTGRES_CONNECTION_STRING"]
                       ?? configuration["DATABASE_URL"];
        if (!string.IsNullOrWhiteSpace(postgres))
        {
            services.AddSingleton<IProjectRagStore>(_ => new PostgreSqlRagStore(postgres));
        }
        else if (!string.IsNullOrWhiteSpace(configuration["SUPABASE_URL"] ?? configuration["VITE_SUPABASE_URL"]) &&
                 !string.IsNullOrWhiteSpace(configuration["SUPABASE_PUBLISHABLE_KEY"] ?? configuration["VITE_SUPABASE_PUBLISHABLE_KEY"]))
        {
            services.AddSingleton<IProjectRagStore, SupabaseProjectRagStore>();
        }
        else
        {
            services.AddSingleton<IProjectRagStore>(sp => sp.GetRequiredService<InMemoryPlatformStore>());
        }

        services.AddSingleton<IProcessingQueue, InMemoryProcessingQueue>();
        services.AddHttpClient<OpenAIClient>(client =>
        {
            var timeoutSeconds = configuration.GetValue("OPENAI_TIMEOUT_SECONDS", 600);
            client.Timeout = TimeSpan.FromSeconds(Math.Max(30, timeoutSeconds));
        });
        services.AddTransient<IEmbeddingService, OpenAIEmbeddingService>();
        services.AddTransient<IRagAnswerGenerator, OpenAIRagAnswerGenerator>();
        services.AddTransient<IDocumentExtractionEngine, OpenAIExtractionEngine>();
        services.AddHttpClient<IWebhookDeliveryClient, WebhookDeliveryClient>();
        return services;
    }
}
