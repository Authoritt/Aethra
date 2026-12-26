using Aethra.Modules.Services.Domain;
using Aethra.Modules.Services.Infrastructure.Binding;
using Aethra.Modules.Services.Infrastructure.Provisioning;
using Aethra.Shared.Contracts.Projects;
using Aethra.Shared.Kernel.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Aethra.Modules.Services.Infrastructure.Reconciliation;

/// <summary>
/// Ejecuta un intento de revocar un binding cuya revocación ya está pedida (GH-71). Lo usan la petición
/// del operador y el <see cref="BindingOperationsWorker"/>. El binding solo pasa a revocado si el servicio
/// confirma que la credencial no existe; cualquier otro resultado deja el motivo y el siguiente intento.
/// </summary>
internal sealed class BindingRevoker(
    ServicesDbContext db,
    IEnumerable<IServiceProvisioner> provisioners,
    IBindingCredentialsCodec bindingCodec,
    IEnvVarWriter envVarWriter,
    IClock clock,
    ILogger<BindingRevoker> logger)
{
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromMinutes(1);

    /// <summary>Mayor que <see cref="AttemptTimeout"/>: al vencer, quien tenía el intento ya no lo ejecuta.</summary>
    internal static readonly TimeSpan Lease = TimeSpan.FromMinutes(3);

    /// <summary>Guarda los cambios pendientes de <paramref name="binding"/> junto con la toma del intento.</summary>
    /// <returns>false si otro proceso se adelantó; <paramref name="binding"/> queda recargado.</returns>
    public async Task<bool> AttemptAsync(ServiceBinding binding, CancellationToken cancellationToken)
    {
        binding.BeginAttempt(clock.UtcNow, Lease);
        if (!await TrySaveAsync(binding, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        RevokeOutcome outcome;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(AttemptTimeout);
            try
            {
                // Las env vars se van aunque el servicio no responda: el próximo deploy de la app no debe
                // recibir una credencial que se está retirando.
                await envVarWriter.RemoveBySourceAsync(EnvVarScope.Instance, binding.InstanceId,
                    $"binding:{binding.Id}", timeout.Token).ConfigureAwait(false);
                outcome = await RevokeRemoteAsync(binding, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                outcome = new RevokeOutcome(false, "binding.revoke_timeout",
                    $"El servicio no respondió en {AttemptTimeout.TotalSeconds:0} s.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Error inesperado revocando el binding {Id}", binding.Id);
                outcome = new RevokeOutcome(false, "binding.revoke_error", ex.Message);
            }
        }

        if (outcome.Success)
        {
            binding.Revoke(clock.UtcNow);
        }
        else
        {
            binding.RecordAttemptFailure(outcome.ErrorCode ?? "revoke_failed", outcome.ErrorMessage, clock.UtcNow);
            logger.LogWarning(
                "Revocación sin confirmar del binding {Id} (intento {Attempt}): {Code} {Msg}. Próximo intento: {Next}",
                binding.Id, binding.OperationAttempts, outcome.ErrorCode, outcome.ErrorMessage, binding.NextAttemptAt);
        }
        // El efecto externo ya ocurrió: su resultado se guarda aunque quien lo pidió se haya ido.
        return await TrySaveAsync(binding, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<RevokeOutcome> RevokeRemoteAsync(ServiceBinding binding, CancellationToken cancellationToken)
    {
        if (binding.ProvisionedAt is null)
        {
            // Binding de un tipo sin provisioner: nunca se creó nada fuera de Aethra.
            return new RevokeOutcome(true, null, null);
        }
        var service = await db.ManagedServices
            .FirstAsync(s => s.Id == binding.ServiceId, cancellationToken).ConfigureAwait(false);
        var provisioner = provisioners.FirstOrDefault(p => p.SupportedType == service.Type);
        if (provisioner is null)
        {
            return new RevokeOutcome(false, "binding.provisioner_missing",
                $"No hay provisioner para '{service.Type}': no se puede confirmar la revocación.");
        }

        BindingCredentials credentials;
        try
        {
            credentials = bindingCodec.Decode(binding.CredentialsCipher);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "No se pudieron descifrar las credenciales del binding {Id}", binding.Id);
            return new RevokeOutcome(false, "binding.credentials_unreadable",
                "No se pudieron leer las credenciales originales del binding; no se puede confirmar la revocación.");
        }
        return await provisioner.RevokeAsync(service, binding, credentials, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> TrySaveAsync(ServiceBinding binding, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            logger.LogInformation("Otro proceso ya actualizó el binding {Id}", binding.Id);
            await db.Entry(binding).ReloadAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }
    }
}
