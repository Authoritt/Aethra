using Aethra.Modules.Deployments.Domain.Build;
using Aethra.Modules.Deployments.Domain.Deployment;

namespace Aethra.Modules.Deployments.Infrastructure.Jobs;

public enum PipelineJobKind
{
    Build = 0,
    Deployment = 1,
}

/// <summary>
/// #76 — petición durable de ejecutar un build o un deployment. Se añade al <c>DbContext</c> en el
/// MISMO <c>SaveChanges</c> que crea el agregado: o existen los dos o ninguno.
///
/// <para>
/// La fila vive mientras quede trabajo y se borra al terminar; el historial está en
/// <c>builds</c>/<c>deployments</c>. Todas las horas son del reloj de PostgreSQL, para que el reloj de
/// cada réplica no influya en los arrendamientos.
/// </para>
/// </summary>
public sealed class PipelineJob
{
    /// <summary>Orden de llegada.</summary>
    public long Id { get; private set; }

    public PipelineJobKind Kind { get; private set; }

    /// <summary><c>BuildId</c> o <c>DeploymentId</c>, según <see cref="Kind"/>.</summary>
    public string TargetId { get; private set; }

    /// <summary>
    /// Los trabajos con la misma clave van de uno en uno y en orden, en cualquier réplica: el Template
    /// para los builds (un commit viejo no puede acabar desplegado después de uno nuevo) y la Instance
    /// para los deployments (comparten el nombre del contenedor).
    /// </summary>
    public string ConcurrencyKey { get; private set; }

    /// <summary>Tomas que no acabaron en una devolución ordenada. Pasado el tope, el trabajo se da por fallido.</summary>
    public int Attempts { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>No se puede tomar antes de esta hora (espera entre reintentos).</summary>
    public DateTimeOffset AvailableAt { get; private set; }

    /// <summary>Identifica la toma vigente. Solo quien conoce el token puede renovar, soltar o cerrar.</summary>
    public Guid? LeaseToken { get; private set; }

    public DateTimeOffset? LeaseExpiresAt { get; private set; }

    /// <summary>Desde cuándo espera a que su satélite se conecte; null si no está esperando.</summary>
    public DateTimeOffset? WaitingSince { get; private set; }

    public static PipelineJob For(Domain.Build.Build build)
    {
        ArgumentNullException.ThrowIfNull(build);
        return new PipelineJob(PipelineJobKind.Build, build.Id.ToString(), build.TemplateId);
    }

    public static PipelineJob For(Domain.Deployment.Deployment deployment)
    {
        ArgumentNullException.ThrowIfNull(deployment);
        return new PipelineJob(PipelineJobKind.Deployment, deployment.Id.ToString(), deployment.InstanceId);
    }

    private PipelineJob(PipelineJobKind kind, string targetId, string concurrencyKey)
    {
        Kind = kind;
        TargetId = targetId;
        ConcurrencyKey = concurrencyKey;
    }

    // EF Core
    private PipelineJob()
    {
        TargetId = string.Empty;
        ConcurrencyKey = string.Empty;
    }
}
