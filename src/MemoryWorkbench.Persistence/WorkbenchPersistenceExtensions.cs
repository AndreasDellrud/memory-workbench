using JasperFx;
using Marten;
using MemoryWorkbench.Core;
using Microsoft.Extensions.DependencyInjection;

namespace MemoryWorkbench.Persistence;

public static class WorkbenchPersistenceExtensions
{
    public static IServiceCollection AddWorkbenchPersistence(this IServiceCollection services)
    {
        services.AddMarten(options =>
        {
            options.DatabaseSchemaName = "memory_workbench";
            options.AutoCreateSchemaObjects = AutoCreate.CreateOrUpdate;
            options.Schema.For<KnowledgeCandidate>().UseOptimisticConcurrency(true);
            options.Schema.For<AgentMemoryRecord>().UseOptimisticConcurrency(true);
            options.Schema.For<MemoryMaintenanceRun>().UseOptimisticConcurrency(true);
            options.Schema.For<MemoryVerificationAssessment>();
            options.Schema.For<AcceptedReviewRequest>();
            options.Schema.For<AcceptedMaintenanceRequest>();
            options.Schema.For<AcceptedWorkGeneration>();
            options.Schema.For<DurableJob>();
            options.Schema.For<RetrievalStatistics>();
        })
        .UseLightweightSessions()
        .UseNpgsqlDataSource();

        services.AddScoped<WorkbenchRepository>();
        services.AddScoped<AgentMemoryRepository>();
        services.AddScoped<MemoryInspection>();
        services.AddSingleton<RetrievalStatisticsWriter>();
        services.AddScoped<AcceptedWorkRepository>();
        services.AddScoped<DurableJobQueue>();
        return services;
    }
}
