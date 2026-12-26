namespace Aethra.Modules.Services.Domain;

/// <summary>Estado visible de un <see cref="ServiceBinding"/>, derivado de sus marcas de tiempo.</summary>
public enum ServiceBindingStatus
{
    Provisioning = 0,
    Ready = 1,
    /// <summary>Se pidió revocar y aún no se ha confirmado.</summary>
    RevokePending = 2,
    /// <summary>El último intento de revocar falló: la credencial puede seguir viva. Se reintenta.</summary>
    RevokeFailed = 3,
    Revoked = 4,
    /// <summary>Hay una credencial nueva guardada y aún no aplicada en todas partes.</summary>
    RotationPending = 5,
    /// <summary>El último intento de rotar falló. La credencial en uso puede ser la nueva o la anterior.</summary>
    RotationFailed = 6,
}

public static class ServiceBindingStatusExtensions
{
    public static string ToWireName(this ServiceBindingStatus status) => status switch
    {
        ServiceBindingStatus.Provisioning => "provisioning",
        ServiceBindingStatus.Ready => "ready",
        ServiceBindingStatus.RevokePending => "revoke_pending",
        ServiceBindingStatus.RevokeFailed => "revoke_failed",
        ServiceBindingStatus.Revoked => "revoked",
        ServiceBindingStatus.RotationPending => "rotation_pending",
        ServiceBindingStatus.RotationFailed => "rotation_failed",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
    };
}
