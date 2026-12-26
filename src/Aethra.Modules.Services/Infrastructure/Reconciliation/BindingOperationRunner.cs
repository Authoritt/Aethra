using Aethra.Modules.Services.Domain;
using Aethra.Modules.Services.Infrastructure.Binding;
using Aethra.Modules.Services.Infrastructure.Provisioning;
using Aethra.Shared.Contracts.Projects;
using Aethra.Shared.Kernel.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Aethra.Modules.Services.Infrastructure.Reconciliation;

/// <summary>
/// Ejecuta un intento de la operación pendiente de un binding: revocarlo (GH-71) o rotar su credencial
/// (GH-74). Lo usan la petición del operador y el <see cref="BindingOperationsWorker"/>. La operación solo
/// se cierra si todos sus pasos salen bien; si no, quedan el motivo y el siguiente intento. Repetir un
/// intento es seguro: cada paso deja el mismo resultado aunque ya se hubiera aplicado.
/// </summary>
internal sealed class BindingOperationRunner(
    ServicesDbContext db,
    IEnumerable<IServiceProvisioner> provisioners,
    IBindingCredentialsCodec bindingCodec,
    IEnvVarWriter envVarWriter,
    IBindingEnvVarMapper envVarMapper,
    IClock clock,
    ILogger<BindingOperationRunner> logger)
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

        var revoking = binding.RevokeRequestedAt is not null;
        StepOutcome outcome;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(AttemptTimeout);
            try
            {
                outcome = revoking
                    ? await RevokeAsync(binding, timeout.Token).ConfigureAwait(false)
                    : await RotateAsync(binding, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                outcome = new StepOutcome(false, revoking ? "binding.revoke_timeout" : "binding.rotate_timeout",
                    $"El servicio no respondió en {AttemptTimeout.TotalSeconds:0} s.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Error inesperado en la operación pendiente del binding {Id}", binding.Id);
                outcome = new StepOutcome(false, revoking ? "binding.revoke_error" : "binding.rotate_error",
                    ex.Message);
            }
        }

        if (!outcome.Success)
        {
            binding.RecordAttemptFailure(outcome.ErrorCode ?? (revoking ? "revoke_failed" : "rotate_failed"),
                outcome.ErrorMessage, clock.UtcNow);
            logger.LogWarning(
                "{Operation} sin confirmar del binding {Id} (intento {Attempt}): {Code} {Msg}. Próximo intento: {Next}",
                revoking ? "Revocación" : "Rotación", binding.Id, binding.OperationAttempts, outcome.ErrorCode,
                outcome.ErrorMessage, binding.NextAttemptAt);
        }
        else if (revoking)
        {
            binding.Revoke(clock.UtcNow);
        }
        else
        {
            binding.CompleteRotation(clock.UtcNow);
        }
        // El efecto externo ya ocurrió: su resultado se guarda aunque quien lo pidió se haya ido.
        return await TrySaveAsync(binding, CancellationToken.None).ConfigureAwait(false);
    }

    private sealed record StepOutcome(bool Success, string? ErrorCode, string? ErrorMessage);

    /// <summary>
    /// Primero el servicio y luego las env vars, siempre con la credencial guardada en el binding. Si falla
    /// entre medias, repetirlo vuelve a poner la misma en los dos sitios.
    /// </summary>
    private async Task<StepOutcome> RotateAsync(ServiceBinding binding, CancellationToken cancellationToken)
    {
        BindingCredentials credentials;
        try
        {
            credentials = bindingCodec.Decode(binding.PendingCredentialsCipher ?? []);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "No se pudo descifrar la credencial nueva del binding {Id}", binding.Id);
            return new StepOutcome(false, "binding.credentials_unreadable",
                "No se pudo leer la credencial nueva de la rotación en curso.");
        }
        var service = await db.ManagedServices
            .FirstAsync(s => s.Id == binding.ServiceId, cancellationToken).ConfigureAwait(false);
        if (provisioners.FirstOrDefault(p => p.SupportedType == service.Type) is { } provisioner)
        {
            var remote = await provisioner.RotateAsync(service, binding, credentials, cancellationToken)
                .ConfigureAwait(false);
            if (!remote.Success)
            {
                return new StepOutcome(false, remote.ErrorCode, remote.ErrorMessage);
            }
        }
        await envVarWriter.UpsertManyAsync(EnvVarScope.Instance, binding.InstanceId, $"binding:{binding.Id}",
            envVarMapper.Build(service, binding, credentials), cancellationToken).ConfigureAwait(false);
        return new StepOutcome(true, null, null);
    }

    private async Task<StepOutcome> RevokeAsync(ServiceBinding binding, CancellationToken cancellationToken)
    {
        // Las env vars se van aunque el servicio no responda: el próximo deploy de la app no debe recibir una
        // credencial que se está retirando.
        await envVarWriter.RemoveBySourceAsync(EnvVarScope.Instance, binding.InstanceId,
            $"binding:{binding.Id}", cancellationToken).ConfigureAwait(false);
        if (binding.ProvisionedAt is null)
        {
            // Binding de un tipo sin provisioner: nunca se creó nada fuera de Aethra.
            return new StepOutcome(true, null, null);
        }
        var service = await db.ManagedServices
            .FirstAsync(s => s.Id == binding.ServiceId, cancellationToken).ConfigureAwait(false);
        var provisioner = provisioners.FirstOrDefault(p => p.SupportedType == service.Type);
        if (provisioner is null)
        {
            return new StepOutcome(false, "binding.provisioner_missing",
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
            return new StepOutcome(false, "binding.credentials_unreadable",
                "No se pudieron leer las credenciales originales del binding; no se puede confirmar la revocación.");
        }
        var outcome = await provisioner.RevokeAsync(service, binding, credentials, cancellationToken)
            .ConfigureAwait(false);
        return new StepOutcome(outcome.Success, outcome.ErrorCode, outcome.ErrorMessage);
    }

    /// <returns>false si otro proceso cambió el binding antes; queda recargado con lo que hizo.</returns>
    public async Task<bool> TrySaveAsync(ServiceBinding binding, CancellationToken cancellationToken)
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
