using Aethra.Modules.Vms.Domain;
using Aethra.Modules.Vms.Infrastructure.Security;
using Aethra.Shared.Contracts.Vms;
using Aethra.Shared.Kernel.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aethra.Modules.Vms.Infrastructure.Provisioning;

/// <summary>
/// <see cref="BackgroundService"/> que ejecuta los <see cref="InstallationJob"/> guardados en BD, del más
/// antiguo al más nuevo y de uno en uno por proceso. Para cada trabajo:
/// <list type="bullet">
/// <item>Lo toma con un arrendamiento que renueva mientras trabaja, y en la misma escritura emite el
/// token del satélite y marca <c>Vm.BeginInstall</c>.</item>
/// <item>Crea un IProgress que (a) emite SignalR via <see cref="IInstallProgressNotifier"/>
/// y (b) bufferea las líneas para el log persistido en BD.</item>
/// <item>Llama al <see cref="ISshProvisioner"/>.</item>
/// <item>Marca <c>MarkInstalled</c> / <c>MarkInstallFailed</c> y cierra el trabajo.</item>
/// </list>
/// Si el proceso muere a mitad, el arrendamiento caduca y otro (o este mismo al volver) retoma el trabajo.
/// Repetir es seguro: cada intento reescribe los mismos ficheros en la VM con un token nuevo.
/// </summary>
public sealed class InstallationDispatcher(
    IServiceScopeFactory scopeFactory,
    ILogger<InstallationDispatcher> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan LeaseRenewInterval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("InstallationDispatcher arrancando");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await RunNextAsync(stoppingToken).ConfigureAwait(false))
                {
                    continue;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error procesando la cola de instalaciones de satélite");
            }
            await Task.Delay(PollInterval, stoppingToken).ConfigureAwait(false);
        }
    }

    /// <summary>Toma y ejecuta el siguiente trabajo. Devuelve false si no había ninguno disponible.</summary>
    internal async Task<bool> RunNextAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var services = scope.ServiceProvider;
        var clock = services.GetRequiredService<IClock>();
        var db = services.GetRequiredService<VmsDbContext>();
        var notifier = services.GetRequiredService<IInstallProgressNotifier>();
        var codec = services.GetRequiredService<ISshCredentialsCodec>();

        var now = clock.UtcNow;
        var job = await db.InstallationJobs
            .Where(j => j.Status == InstallationJobStatus.Pending
                || (j.Status == InstallationJobStatus.Running && j.LeaseExpiresAt <= now))
            .OrderBy(j => j.CreatedAt)
            .FirstOrDefaultAsync(ct);
        if (job is null)
        {
            return false;
        }
        var vm = await db.Vms.FirstOrDefaultAsync(v => v.Id == job.VmId, ct);
        if (vm is null)
        {
            // La VM se borró entre las dos lecturas y arrastró el trabajo (FK en cascada).
            return true;
        }

        try
        {
            if (job.Attempts >= InstallationJob.MaxAttempts)
            {
                await FinishAsync(db, notifier, vm, job, new InstallResult(false, "install_interrupted",
                    $"La instalación se interrumpió {job.Attempts} veces sin terminar.", string.Empty), [], now, ct);
                return true;
            }

            SshCredentials credentials;
            try
            {
                credentials = codec.Decode(vm.SshCredentialsCipher ?? []);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Credenciales SSH ilegibles para la VM {VmId}", vm.Id);
                await FinishAsync(db, notifier, vm, job, new InstallResult(false, "ssh_credentials_unreadable",
                    "No se pudieron leer las credenciales SSH guardadas. Vuelva a introducirlas con auto-install.",
                    string.Empty), [], now, ct);
                return true;
            }

            job.Claim(now, Lease);
            vm.BeginInstall(now);
            if (job.Attempts > 1)
            {
                vm.AppendInstallLog($"[{now:HH:mm:ss}] install_resumed attempt={job.Attempts}");
            }
            var token = vm.RotateToken(now);
            await db.SaveChangesAsync(ct);

            await RunClaimedAsync(services, db, notifier, clock, vm, job, credentials, token, ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            logger.LogInformation("El trabajo de instalación {JobId} lo lleva ya otro proceso", job.Id);
        }
        return true;
    }

    private async Task RunClaimedAsync(IServiceProvider services, VmsDbContext db,
        IInstallProgressNotifier notifier, IClock clock, Vm vm, InstallationJob job,
        SshCredentials credentials, string token, CancellationToken ct)
    {
        var provisioner = services.GetRequiredService<ISshProvisioner>();
        var vmId = vm.Id.ToString();
        await notifier.PublishStatusAsync(vmId, "Installing", cancellationToken: ct);

        // Buffer en memoria de las últimas líneas para append a BD al final.
        var lines = new List<string>(capacity: 256);
        // Progress emite a SignalR y bufferea para BD.
        var progress = new Progress<string>(line =>
        {
            try
            {
                lock (lines)
                {
                    lines.Add(line);
                }
                _ = notifier.PublishLogAsync(vmId, line, "info", ct);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Error emitiendo log de install");
            }
        });
        var options = new InstallOptions(job.CentralUrl, token, job.ContainerRuntime,
            job.InstallContainerRuntime, job.ExpectedHostKeyFingerprint);

        // Timeout total 10 min para todo el flow.
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMinutes(10));
        using var leaseLostCts = new CancellationTokenSource();
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, leaseLostCts.Token);
        using var stopRenewing = new CancellationTokenSource();
        var renewal = RenewLeaseAsync(job.Id, job.Attempts, leaseLostCts, stopRenewing.Token);

        InstallResult result;
        try
        {
            result = await provisioner.InstallSatelliteAsync(vmId, credentials, options, progress, runCts.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Apagado ordenado: soltar el trabajo para que se retome al volver, sin esperar a que caduque.
            await SetLeaseAsync(job.Id, job.Attempts, clock.UtcNow, CancellationToken.None);
            throw;
        }
        catch (OperationCanceledException) when (leaseLostCts.IsCancellationRequested)
        {
            logger.LogWarning("Instalación de la VM {VmId} abandonada: otro proceso tomó el trabajo", vmId);
            return;
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            result = new InstallResult(false, "install_timeout", "Install excedió el timeout de 10 minutos.",
                string.Empty);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Provisioner falló para VM {VmId}", vmId);
            result = new InstallResult(false, "provisioner_exception", ex.Message, string.Empty);
        }
        finally
        {
            await stopRenewing.CancelAsync();
            await renewal;
        }

        // Refrescamos la entity para evitar staleness si algo cambió mientras corría.
        await db.Entry(vm).ReloadAsync(ct);
        string[] captured;
        lock (lines)
        {
            captured = [.. lines];
        }
        await FinishAsync(db, notifier, vm, job, result, captured, clock.UtcNow, ct);
    }

    private static async Task FinishAsync(VmsDbContext db, IInstallProgressNotifier notifier, Vm vm,
        InstallationJob job, InstallResult result, IReadOnlyList<string> lines, DateTimeOffset now,
        CancellationToken ct)
    {
        foreach (var line in lines)
        {
            vm.AppendInstallLog(line);
        }
        if (result.Success)
        {
            if (result.VerifiedHostKeyFingerprint is not null)
            {
                vm.SetSshHostKeyFingerprint(result.VerifiedHostKeyFingerprint, now);
            }
            vm.MarkInstalled(now);
        }
        else
        {
            vm.MarkInstallFailed(result.ErrorCode ?? "unknown", result.ErrorMessage ?? "—", now);
        }
        job.Complete(result.Success, now);
        await db.SaveChangesAsync(ct);
        await notifier.PublishStatusAsync(vm.Id.ToString(), vm.InstallStatus.ToString(),
            result.Success ? null : result.ErrorCode, ct);
    }

    private async Task RenewLeaseAsync(Guid jobId, int attempt, CancellationTokenSource leaseLost,
        CancellationToken stop)
    {
        while (true)
        {
            try
            {
                await Task.Delay(LeaseRenewInterval, stop).ConfigureAwait(false);
                if (!await SetLeaseAsync(jobId, attempt, null, stop).ConfigureAwait(false))
                {
                    await leaseLost.CancelAsync();
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "No se pudo renovar el arrendamiento del trabajo {JobId}", jobId);
            }
        }
    }

    /// <summary>
    /// Fija el vencimiento del arrendamiento (por defecto, ahora + <see cref="Lease"/>). Devuelve false si
    /// el trabajo ya no pertenece a este intento.
    /// </summary>
    private async Task<bool> SetLeaseAsync(Guid jobId, int attempt, DateTimeOffset? expiresAt, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<VmsDbContext>();
        var value = expiresAt ?? scope.ServiceProvider.GetRequiredService<IClock>().UtcNow + Lease;
        var rows = await db.InstallationJobs
            .Where(j => j.Id == jobId && j.Attempts == attempt && j.Status == InstallationJobStatus.Running)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.LeaseExpiresAt, value), ct)
            .ConfigureAwait(false);
        return rows > 0;
    }
}
