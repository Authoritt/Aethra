namespace Aethra.Modules.Vms.Domain;

public enum InstallationJobStatus
{
    Pending = 0,
    Running = 1,
    Succeeded = 2,
    Failed = 3,
}

/// <summary>
/// Petición durable de instalar el satélite en una VM (GH-68). El handler la guarda en el MISMO
/// <c>SaveChanges</c> que deja la VM en <c>Installing</c>: o existen las dos cosas o ninguna.
///
/// <para>No contiene secretos. Las credenciales SSH se leen cifradas de <see cref="Vm"/> y el token del
/// satélite se emite al tomar el trabajo, así que pedir una instalación no invalida el token vigente.</para>
///
/// <para><see cref="Attempts"/> sube en cada toma y es el token de concurrencia: dos réplicas no pueden
/// tomar el mismo trabajo, y quien perdió su arrendamiento no puede escribir el resultado.</para>
/// </summary>
public sealed class InstallationJob
{
    /// <summary>Tomas permitidas. Pasado el tope, el trabajo mata al proceso o nunca acaba: se da por fallido.</summary>
    public const int MaxAttempts = 3;

    public Guid Id { get; private set; }
    public VmId VmId { get; private set; }
    public string CentralUrl { get; private set; }
    public string ContainerRuntime { get; private set; }
    public bool InstallContainerRuntime { get; private set; }
    public string? ExpectedHostKeyFingerprint { get; private set; }
    public InstallationJobStatus Status { get; private set; }
    public int Attempts { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? LeaseExpiresAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }

    public static InstallationJob Create(VmId vmId, string centralUrl, string containerRuntime,
        bool installContainerRuntime, string? expectedHostKeyFingerprint, DateTimeOffset now) => new()
        {
            Id = Guid.CreateVersion7(),
            VmId = vmId,
            CentralUrl = centralUrl,
            ContainerRuntime = containerRuntime,
            InstallContainerRuntime = installContainerRuntime,
            ExpectedHostKeyFingerprint = expectedHostKeyFingerprint,
            Status = InstallationJobStatus.Pending,
            CreatedAt = now,
        };

    public void Claim(DateTimeOffset now, TimeSpan lease)
    {
        Status = InstallationJobStatus.Running;
        Attempts++;
        LeaseExpiresAt = now + lease;
    }

    public void Complete(bool succeeded, DateTimeOffset now)
    {
        Status = succeeded ? InstallationJobStatus.Succeeded : InstallationJobStatus.Failed;
        LeaseExpiresAt = null;
        CompletedAt = now;
    }

    // EF Core
    private InstallationJob()
    {
        CentralUrl = string.Empty;
        ContainerRuntime = string.Empty;
    }
}
