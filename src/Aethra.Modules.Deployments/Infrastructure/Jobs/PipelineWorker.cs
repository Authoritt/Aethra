using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aethra.Modules.Deployments.Infrastructure.Jobs;

/// <summary>
/// #76 — lazo común de los workers de build y deployment. Ejecuta los trabajos de un tipo de uno en uno
/// por proceso; con varias réplicas, <see cref="PipelineJobQueue"/> reparte y evita el doble trabajo.
///
/// <para>
/// Mientras ejecuta, renueva el arrendamiento. Si no lo consigue a tiempo cancela la ejecución ANTES de
/// que caduque, así que otra réplica nunca lo retoma con esta todavía avanzando. Lo que no se puede
/// retirar es una orden que el satélite ya recibió.
/// </para>
/// </summary>
public abstract class PipelineWorker(
    PipelineJobKind kind,
    PipelineJobQueue queue,
    PipelineJobOptions options,
    IServiceScopeFactory scopeFactory,
    ILogger logger) : BackgroundService
{
    /// <summary>True si el satélite que necesita el trabajo está conectado a este proceso.</summary>
    protected abstract Task<bool> IsSatelliteReadyAsync(IServiceProvider services, PipelineJob job, CancellationToken ct);

    /// <summary>Ejecuta el trabajo hasta un estado terminal.</summary>
    protected abstract Task RunAsync(IServiceProvider services, PipelineJob job, CancellationToken ct);

    /// <summary>Da por fallido un trabajo que se interrumpió demasiadas veces.</summary>
    protected abstract Task AbandonAsync(IServiceProvider services, PipelineJob job, CancellationToken ct);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Worker de {Kind} arrancando", kind);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await RunNextAsync(stoppingToken).ConfigureAwait(false))
                {
                    continue;
                }
                await Task.Delay(options.PollInterval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
#pragma warning disable CA1031 // Lazo principal: un fallo puntual (p. ej. BD caída) no puede matar al worker.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                logger.LogError(ex, "Error en la cola de {Kind}", kind);
                await Task.Delay(options.PollInterval, stoppingToken)
                    .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    /// <summary>Toma y ejecuta el siguiente trabajo. False si no había ninguno disponible.</summary>
    internal async Task<bool> RunNextAsync(CancellationToken stoppingToken)
    {
        var claimStarted = Stopwatch.GetTimestamp();
        var job = await queue.ClaimAsync(kind, stoppingToken).ConfigureAwait(false);
        if (job is null)
        {
            return false;
        }

        using var leaseLost = new CancellationTokenSource();
        ExtendDeadline(leaseLost, claimStarted);
        using var run = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, leaseLost.Token);
        using var stopRenewing = new CancellationTokenSource();
        var renewal = Task.CompletedTask;
        try
        {
            using var scope = scopeFactory.CreateScope();
            var services = scope.ServiceProvider;
            if (job.Attempts > options.MaxAttempts)
            {
                logger.LogError("{Kind} {Id} abandonado tras {Attempts} intentos interrumpidos",
                    kind, job.TargetId, job.Attempts - 1);
                renewal = KeepLeaseAsync(job, leaseLost, stopRenewing.Token);
                await AbandonAsync(services, job, run.Token).ConfigureAwait(false);
            }
            else
            {
                if (!queue.SatelliteWaitExpired(job)
                    && !await IsSatelliteReadyAsync(services, job, run.Token).ConfigureAwait(false))
                {
                    await queue.WaitForSatelliteAsync(job, run.Token).ConfigureAwait(false);
                    return true;
                }
                renewal = KeepLeaseAsync(job, leaseLost, stopRenewing.Token);
                await RunAsync(services, job, run.Token).ConfigureAwait(false);
            }

            // Si esto falla, el trabajo se vuelve a tomar, encuentra el agregado terminado y se cierra.
            await queue.CompleteAsync(job, stoppingToken).ConfigureAwait(false);
        }
        catch (Exception) when (leaseLost.IsCancellationRequested && !stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning("{Kind} {Id} interrumpido: se perdió el arrendamiento; se retomará", kind, job.TargetId);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await queue.ReleaseAsync(job, limit.Token).ConfigureAwait(false);
            throw;
        }
#pragma warning disable CA1031 // El orquestador ya traduce los fallos previstos; aquí llega lo que no pudo guardar.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            logger.LogError(ex, "Error procesando {Kind} {Id}; se reintentará", kind, job.TargetId);
            await queue.RetryLaterAsync(job, stoppingToken).ConfigureAwait(false);
        }
        finally
        {
            await stopRenewing.CancelAsync().ConfigureAwait(false);
            await renewal.ConfigureAwait(false);
        }
        return true;
    }

    private async Task KeepLeaseAsync(PipelineJob job, CancellationTokenSource leaseLost, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var started = Stopwatch.GetTimestamp();
                if (!await queue.RenewAsync(job, stop).ConfigureAwait(false))
                {
                    await leaseLost.CancelAsync().ConfigureAwait(false);
                    return;
                }
                ExtendDeadline(leaseLost, started);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // Se reintenta; si no se recupera a tiempo, vence el plazo de leaseLost.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                logger.LogWarning(ex, "No se pudo renovar el arrendamiento de {Kind} {Id}", kind, job.TargetId);
            }
            await Task.Delay(options.RenewInterval, stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>
    /// Fija cuándo se da por perdida la toma: al 80 % del arrendamiento, contado desde que se ENVIÓ la
    /// última escritura confirmada (la base lo cuenta desde que la recibió, que es más tarde).
    /// </summary>
    private void ExtendDeadline(CancellationTokenSource leaseLost, long confirmedFrom)
    {
        var remaining = options.Lease * 0.8 - Stopwatch.GetElapsedTime(confirmedFrom);
        leaseLost.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
    }
}
