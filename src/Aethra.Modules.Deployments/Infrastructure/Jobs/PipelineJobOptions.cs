namespace Aethra.Modules.Deployments.Infrastructure.Jobs;

/// <summary>Tiempos de la cola durable. No se leen de configuración: solo los cambian las pruebas.</summary>
public sealed class PipelineJobOptions
{
    /// <summary>Cuánto dura una toma sin renovar. Es lo que tarda en retomarse un trabajo si el proceso muere.</summary>
    public TimeSpan Lease { get; init; } = TimeSpan.FromMinutes(2);

    public TimeSpan RenewInterval { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Espera antes de reintentar tras un fallo que el orquestador no pudo registrar (p. ej. BD caída).</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Cada cuánto se vuelve a mirar si el satélite necesario está conectado.</summary>
    public TimeSpan SatellitePollInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Cuánto se espera a que el satélite se conecte antes de dejar que el trabajo falle. Tras reiniciar el
    /// central los satélites tardan en volver, y con varias réplicas el satélite está conectado a una sola.
    /// </summary>
    public TimeSpan SatelliteWait { get; init; } = TimeSpan.FromSeconds(90);

    public int MaxAttempts { get; init; } = 3;
}
