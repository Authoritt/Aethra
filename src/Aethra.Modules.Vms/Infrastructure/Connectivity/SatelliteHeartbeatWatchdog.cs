using Aethra.Modules.Vms.Domain;
using Aethra.Shared.Contracts.Containers;
using Aethra.Shared.Contracts.Vms;
using Aethra.Shared.Infrastructure.Outbox;
using Aethra.Shared.Kernel.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Aethra.Modules.Vms.Infrastructure.Connectivity;

/// <summary>
/// Da por desconectada a la VM que sigue <see cref="VmStatus.Connected"/> sin latidos. SignalR solo
/// avisa de las desconexiones que él observa: si el central se reinicia mientras la máquina cae, o el
/// transporte sigue abierto con el satélite colgado, nadie más corrige el estado (issue #19).
/// </summary>
public sealed partial class SatelliteHeartbeatWatchdog(
    IServiceScopeFactory scopeFactory,
    ISatelliteConnectionRegistry registry,
    IClock clock,
    IOptions<SatelliteHeartbeatOptions> options,
    ILogger<SatelliteHeartbeatWatchdog> logger) : BackgroundService
{
    /// <summary>Motivo publicado; distingue la pérdida de latidos de un cierre de conexión.</summary>
    public const string TimeoutReason = "heartbeat_timeout";

    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(10);

    private readonly TimeSpan _timeout = options.Value.ResolveTimeout();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // Tras un reinicio del central, los LastSeenAt son de antes de caer. Un plazo entero de
            // espera deja reconectar a los satélites sanos en vez de anunciarlos todos como muertos.
            await Task.Delay(_timeout, stoppingToken).ConfigureAwait(false);

            using var timer = new PeriodicTimer(SweepInterval);
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    await SweepAsync(stoppingToken).ConfigureAwait(false);
                }
#pragma warning disable CA1031 // Lazo principal: un error de BD no puede matar al vigilante.
                catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
                {
                    logger.LogError(ex, "El barrido de latidos de satélites falló");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Apagado normal.
        }
    }

    internal async Task SweepAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<VmsDbContext>();
        var bus = scope.ServiceProvider.GetRequiredService<IIntegrationEventBus>();

        var now = clock.UtcNow;
        var silent = await SilentSince(db, now - _timeout).ToListAsync(ct).ConfigureAwait(false);

        foreach (var vm in silent)
        {
            var vmId = vm.Id.ToString();
            vm.RecordDisconnected(TimeoutReason, now);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            // Los planificadores y el cliente RPC deciden por el registro vivo: una conexión que no
            // late no puede seguir ofreciéndose como destino. Si revive, el hub la vuelve a registrar.
            if (registry.GetConnectionId(vmId) is { } connectionId)
            {
                registry.Unregister(vmId, connectionId);
            }

            LogHeartbeatTimeout(vmId, vm.LastSeenAt, _timeout.TotalSeconds);
            await bus.PublishAsync(new SatelliteDisconnectedEvent(vmId, TimeoutReason), ct).ConfigureAwait(false);
        }
    }

    internal static IQueryable<Vm> SilentSince(VmsDbContext db, DateTimeOffset cutoff)
        => db.Vms.Where(v => v.Status == VmStatus.Connected
            && (v.LastSeenAt ?? v.LastConnectedAt ?? v.UpdatedAt) < cutoff);

    [LoggerMessage(EventId = 1901, EventName = "SatelliteHeartbeatTimeout", Level = LogLevel.Warning,
        Message = "VM {VmId} sin latidos desde {LastSeenAt} (límite {TimeoutSeconds}s): se marca Disconnected")]
    private partial void LogHeartbeatTimeout(string vmId, DateTimeOffset? lastSeenAt, double timeoutSeconds);
}
