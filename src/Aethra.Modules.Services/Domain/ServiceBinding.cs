using Aethra.Modules.Services.Domain.Events;
using Aethra.Shared.Contracts.Services;
using Aethra.Shared.Kernel.Domain;

namespace Aethra.Modules.Services.Domain;

/// <summary>
/// Relación "Instance X usa servicio Y". Cada binding tiene su propio recurso aislado
/// (BD/vhost/prefix) y credenciales independientes. Al crearse, el provisioner crea
/// los recursos y se inyectan env vars/secrets en la Instance.
///
/// Las credenciales se cifran con DataProtection (purpose: "aethra-binding-creds").
///
/// <para>Revocar es una operación durable (GH-71): <see cref="RequestRevoke"/> guarda la intención y
/// <see cref="Revoke"/> solo se llama cuando el servicio confirma que la credencial ya no existe. Entre
/// medias el binding sigue ocupando su recurso y se reintenta con espera creciente.</para>
///
/// <para>Rotar también (GH-74): <see cref="RequestRotation"/> guarda la credencial nueva ANTES de tocar el
/// servicio. Repetir el intento aplica siempre esa misma, así que servicio, env vars y binding acaban
/// iguales aunque se falle a mitad.</para>
/// </summary>
public sealed class ServiceBinding : AggregateRoot<ServiceBindingId>
{
    internal const int MaxErrorCodeLength = 128;
    internal const int MaxErrorLength = 1024;

    public ManagedServiceId ServiceId { get; private set; }
    public string InstanceId { get; private set; }
    public string ResourceName { get; private set; }
    public byte[] CredentialsCipher { get; private set; }
    public BindingPermissions Permissions { get; private set; }
    public string InjectedEnvVarPrefix { get; private set; }
    public MigrationsHook? MigrationsHook { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? ProvisionedAt { get; private set; }
    public DateTimeOffset? RevokedAt { get; private set; }
    public DateTimeOffset? LastRotatedAt { get; private set; }

    /// <summary>Cuándo se pidió revocar. Con valor y sin <see cref="RevokedAt"/>, la credencial puede seguir viva.</summary>
    public DateTimeOffset? RevokeRequestedAt { get; private set; }
    /// <summary>Cuándo se pidió la rotación en curso. <c>null</c> si no hay ninguna.</summary>
    public DateTimeOffset? RotationRequestedAt { get; private set; }
    /// <summary>
    /// Credencial (cifrada) de la rotación en curso. Mientras exista, el servicio puede aceptar esta o
    /// <see cref="CredentialsCipher"/>.
    /// </summary>
    public byte[]? PendingCredentialsCipher { get; private set; }
    /// <summary>Intentos de la operación en curso.</summary>
    public int OperationAttempts { get; private set; }
    /// <summary>Cuándo toca el siguiente intento. <c>null</c> si no hay operación pendiente.</summary>
    public DateTimeOffset? NextAttemptAt { get; private set; }
    /// <summary>Hasta cuándo es de otro proceso el intento en marcha. <c>null</c> si nadie lo ejecuta.</summary>
    public DateTimeOffset? LeaseUntil { get; private set; }
    public string? LastErrorCode { get; private set; }
    public string? LastError { get; private set; }
    /// <summary>Token de concurrencia: sube en cada cambio de estado de la operación.</summary>
    public int Revision { get; private set; }

    public bool IsActive => RevokedAt is null;

    public ServiceBindingStatus Status => this switch
    {
        { RevokedAt: not null } => ServiceBindingStatus.Revoked,
        { RevokeRequestedAt: not null, LastErrorCode: not null } => ServiceBindingStatus.RevokeFailed,
        { RevokeRequestedAt: not null } => ServiceBindingStatus.RevokePending,
        { RotationRequestedAt: not null, LastErrorCode: not null } => ServiceBindingStatus.RotationFailed,
        { RotationRequestedAt: not null } => ServiceBindingStatus.RotationPending,
        { ProvisionedAt: not null } => ServiceBindingStatus.Ready,
        _ => ServiceBindingStatus.Provisioning,
    };

    private ServiceBinding(ServiceBindingId id, ManagedServiceId serviceId, string instanceId,
        string resourceName, byte[] credentialsCipher, BindingPermissions permissions,
        string injectedEnvVarPrefix, MigrationsHook? hook, DateTimeOffset now) : base(id)
    {
        ServiceId = serviceId;
        InstanceId = instanceId;
        ResourceName = resourceName;
        CredentialsCipher = credentialsCipher;
        Permissions = permissions;
        InjectedEnvVarPrefix = injectedEnvVarPrefix;
        MigrationsHook = hook;
        CreatedAt = now;
    }

    public static ServiceBinding Create(ManagedServiceId serviceId, string instanceId, string resourceName,
        byte[] credentialsCipher, BindingPermissions permissions, string? injectedEnvVarPrefix,
        MigrationsHook? hook, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            throw new ArgumentException("InstanceId requerido.", nameof(instanceId));
        }
        if (string.IsNullOrWhiteSpace(resourceName))
        {
            throw new ArgumentException("ResourceName requerido.", nameof(resourceName));
        }
        if (credentialsCipher is null || credentialsCipher.Length == 0)
        {
            throw new ArgumentException("Credenciales cifradas requeridas.", nameof(credentialsCipher));
        }

        var prefix = (injectedEnvVarPrefix ?? string.Empty).Trim().ToUpperInvariant();
        if (prefix.Length > 0 && !prefix.EndsWith('_'))
        {
            prefix += "_";
        }

        var binding = new ServiceBinding(ServiceBindingId.New(), serviceId, instanceId, resourceName.Trim(),
            credentialsCipher, permissions, prefix, hook, now);
        binding.Raise(new ServiceBindingCreatedEvent(binding.Id, serviceId, instanceId, binding.ResourceName));
        return binding;
    }

    public void MarkProvisioned(DateTimeOffset now)
    {
        if (ProvisionedAt is not null) { return; }
        ProvisionedAt = now;
        Raise(new ServiceBindingProvisionedEvent(Id, InstanceId, ResourceName, InjectedEnvVarPrefix));
    }

    /// <summary>
    /// Guarda la intención de revocar. Repetirla adelanta el siguiente intento. Descarta la rotación en
    /// curso; si justo hay un intento suyo en marcha, espera a que venza su plazo para no cruzarse con él.
    /// </summary>
    public void RequestRevoke(DateTimeOffset now)
    {
        if (RevokedAt is not null) { return; }
        if (RevokeRequestedAt is null)
        {
            RevokeRequestedAt = now;
            RotationRequestedAt = null;
            PendingCredentialsCipher = null;
            OperationAttempts = 0;
            ClearError();
        }
        NextAttemptAt = IsAttemptRunning(now) ? LeaseUntil : now;
        Revision++;
    }

    /// <summary>
    /// Guarda la credencial nueva antes de aplicarla en el servicio. Si ya hay una rotación en curso se
    /// conserva la suya (el servicio puede tenerla ya) y solo se adelanta el siguiente intento.
    /// </summary>
    public void RequestRotation(byte[] newCipher, DateTimeOffset now)
    {
        if (!IsActive || RevokeRequestedAt is not null)
        {
            throw new InvalidOperationException("No se pueden rotar credenciales de un binding revocado.");
        }
        if (RotationRequestedAt is null)
        {
            RotationRequestedAt = now;
            PendingCredentialsCipher = newCipher;
            OperationAttempts = 0;
            ClearError();
        }
        NextAttemptAt = now;
        Revision++;
    }

    /// <summary>Cierra la rotación: el servicio y las env vars ya tienen la credencial nueva.</summary>
    public void CompleteRotation(DateTimeOffset now)
    {
        CredentialsCipher = PendingCredentialsCipher
            ?? throw new InvalidOperationException("No hay ninguna rotación en curso.");
        PendingCredentialsCipher = null;
        RotationRequestedAt = null;
        LastRotatedAt = now;
        EndOperation();
        Raise(new ServiceBindingCredentialsRotatedEvent(Id, InstanceId));
    }

    public bool IsAttemptRunning(DateTimeOffset now) => LeaseUntil > now;

    /// <summary>
    /// Toma el intento para este proceso. Si muere a mitad, el siguiente intento sale al vencer el plazo.
    /// </summary>
    public void BeginAttempt(DateTimeOffset now, TimeSpan lease)
    {
        OperationAttempts++;
        LeaseUntil = now + lease;
        NextAttemptAt = LeaseUntil;
        Revision++;
    }

    public void RecordAttemptFailure(string code, string? message, DateTimeOffset now)
    {
        LastErrorCode = Truncate(code, MaxErrorCodeLength);
        LastError = Truncate(message, MaxErrorLength);
        LeaseUntil = null;
        NextAttemptAt = now + RetryDelay(OperationAttempts);
        Revision++;
    }

    /// <summary>1, 2, 4… minutos con tope de una hora. No hay último intento: abandonar dejaría viva una credencial.</summary>
    internal static TimeSpan RetryDelay(int attempts)
        => TimeSpan.FromMinutes(Math.Min(60, Math.Pow(2, Math.Clamp(attempts - 1, 0, 6))));

    /// <summary>Cierra la revocación. Solo tras confirmar que la credencial no existe en el servicio.</summary>
    public void Revoke(DateTimeOffset now)
    {
        if (RevokedAt is not null) { return; }
        RevokedAt = now;
        EndOperation();
        Raise(new ServiceBindingRevokedEvent(Id, InstanceId));
    }

    public void SetMigrationsHook(MigrationsHook? hook)
    {
        MigrationsHook = hook;
    }

    private void EndOperation()
    {
        LeaseUntil = null;
        NextAttemptAt = null;
        ClearError();
        Revision++;
    }

    private void ClearError()
    {
        LastErrorCode = null;
        LastError = null;
    }

    private static string? Truncate(string? value, int max)
        => value is null || value.Length <= max ? value : value[..max];

    // EF Core
    private ServiceBinding() : base()
    {
        InstanceId = string.Empty;
        ResourceName = string.Empty;
        CredentialsCipher = [];
        InjectedEnvVarPrefix = string.Empty;
    }
}
