using Aethra.Shared.Contracts.Containers;

namespace Aethra.Modules.Deployments.Rollout;

/// <summary>
/// <c>gh#104</c> — lee la configuración del contenedor que se va a sustituir. Sin ella el rollback solo
/// puede reusar la del despliegue nuevo, que es la primera sospechosa de haberlo tumbado.
/// </summary>
public static class PreviousRevisionInspector
{
    /// <summary>
    /// Completa <paramref name="replacement"/> con la configuración del contenedor previo. Debe llamarse
    /// antes del <c>SendRemoveAsync</c>.
    ///
    /// <para>No se intenta si el satélite no informó el ID de la imagen: es anterior a este comando y la
    /// llamada solo agotaría el timeout.</para>
    ///
    /// <para>Un fallo NO aborta el despliegue (la imagen previa ya está identificada, así que sigue
    /// habiendo rollback), pero se devuelve como aviso: ese rollback usaría la configuración nueva.</para>
    /// </summary>
    public static async Task<(ServiceReplacement Replacement, string? Warning)> CaptureConfigurationAsync(
        ISatelliteRpcClient satellite, string vmId, ServiceReplacement replacement, CancellationToken ct)
    {
        if (replacement.PreviousImageId is null)
        {
            return (replacement, null);
        }
        try
        {
            var spec = await satellite
                .SendInspectContainerAsync(vmId, replacement.PreviousContainerId ?? replacement.ContainerName, ct)
                .ConfigureAwait(false);
            return (replacement with { PreviousSpec = spec }, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (replacement,
                $"no se pudo leer la configuración actual de {replacement.ContainerName}: {ex.Message}. "
                + "Si este despliegue falla, el rollback restaurará su imagen con la configuración NUEVA.");
        }
    }
}
