using Aethra.Modules.Deployments.Domain.Build;
using Aethra.Modules.Deployments.Infrastructure.Jobs;
using Aethra.Shared.Contracts.Containers;
using Aethra.Shared.Kernel.Ids;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Aethra.Modules.Deployments.Infrastructure.Build;

/// <summary>
/// Ejecuta los builds encolados en <c>pipeline_jobs</c>, de uno en uno por proceso y en orden de llegada
/// dentro de cada Template. Ver <see cref="PipelineWorker"/>.
/// </summary>
public sealed class BuildWorker(
    PipelineJobQueue queue,
    PipelineJobOptions options,
    IServiceScopeFactory scopeFactory,
    ILogger<BuildWorker> logger)
    : PipelineWorker(PipelineJobKind.Build, queue, options, scopeFactory, logger)
{
    // Un build puede ir a cualquier satélite conectado; cuál, lo decide el orquestador.
    protected override Task<bool> IsSatelliteReadyAsync(IServiceProvider services, PipelineJob job, CancellationToken ct)
        => Task.FromResult(services.GetRequiredService<ISatelliteConnectionRegistry>().ConnectedVmIds.Count > 0);

    protected override Task RunAsync(IServiceProvider services, PipelineJob job, CancellationToken ct)
        => services.GetRequiredService<IBuildOrchestrator>().RunAsync(TargetOf(job), ct);

    protected override Task AbandonAsync(IServiceProvider services, PipelineJob job, CancellationToken ct)
        => services.GetRequiredService<IBuildOrchestrator>().AbandonAsync(TargetOf(job), ct);

    private static BuildId TargetOf(PipelineJob job)
        => AethraId.TryParse(job.TargetId, out var id) ? new BuildId(id.Value) : default;
}
