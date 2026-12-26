using Aethra.Shared.Kernel.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aethra.Modules.Services.Infrastructure.Reconciliation;

/// <summary>
/// Retoma las operaciones de bindings que quedaron pendientes. El estado vive en
/// <c>service_bindings</c>, así que sobrevive a reinicios y lo puede ejecutar cualquier réplica.
/// </summary>
internal sealed class BindingOperationsWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<BindingOperationsWorker> logger)
    : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    private const int BatchSize = 20;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                await RunDueAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Fallo reintentando operaciones de bindings");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    internal async Task RunDueAsync(CancellationToken cancellationToken)
    {
        List<Domain.ServiceBindingId> due;
        using (var scope = scopeFactory.CreateScope())
        {
            var now = scope.ServiceProvider.GetRequiredService<IClock>().UtcNow;
            due = await scope.ServiceProvider.GetRequiredService<ServicesDbContext>().ServiceBindings
                .Where(b => b.RevokedAt == null && b.RevokeRequestedAt != null && b.NextAttemptAt <= now)
                .OrderBy(b => b.NextAttemptAt)
                .Select(b => b.Id)
                .Take(BatchSize)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        foreach (var id in due)
        {
            // Un contexto por binding: el fallo de uno no arrastra a los demás.
            using var scope = scopeFactory.CreateScope();
            var services = scope.ServiceProvider;
            var binding = await services.GetRequiredService<ServicesDbContext>().ServiceBindings
                .FirstOrDefaultAsync(b => b.Id == id, cancellationToken).ConfigureAwait(false);
            if (binding is null || binding.RevokedAt is not null
                || binding.NextAttemptAt > services.GetRequiredService<IClock>().UtcNow)
            {
                continue;
            }
            try
            {
                await services.GetRequiredService<BindingRevoker>()
                    .AttemptAsync(binding, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Fallo reintentando la revocación del binding {Id}", id);
            }
        }
    }
}
