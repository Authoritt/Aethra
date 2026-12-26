using Aethra.Modules.Identity.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Aethra.Modules.Identity.Infrastructure.Authentication;

/// <summary>
/// #90 — usos de API keys pendientes de persistir. <see cref="Record"/> solo toca memoria: guarda
/// UNA marca por key (la más reciente), así que lo pendiente está acotado por el número de keys
/// existentes y no por el tráfico, aunque la BD esté lenta o caída.
/// </summary>
public sealed class ApiKeyUsageRecorder
{
    private readonly Lock _gate = new();
    private Dictionary<ApiKeyId, DateTimeOffset> _pending = [];

    /// <summary>Anota un uso. Solo debe llamarse con keys ya autenticadas.</summary>
    public void Record(ApiKeyId id, DateTimeOffset usedAt)
    {
        lock (_gate)
        {
            if (!_pending.TryGetValue(id, out var current) || usedAt > current)
            {
                _pending[id] = usedAt;
            }
        }
    }

    /// <summary>Retira y devuelve todo lo pendiente.</summary>
    internal IReadOnlyDictionary<ApiKeyId, DateTimeOffset> TakePending()
    {
        lock (_gate)
        {
            var taken = _pending;
            _pending = [];
            return taken;
        }
    }

    internal int PendingCount
    {
        get
        {
            lock (_gate)
            {
                return _pending.Count;
            }
        }
    }
}

/// <summary>
/// #90 — único escritor de <c>api_keys.last_used_at</c>. Cada
/// <see cref="IdentityOptions.ApiKeyLastUsedFlushSeconds"/> vuelca en un solo lote lo acumulado en
/// <see cref="ApiKeyUsageRecorder"/>. Nunca hay dos volcados a la vez: si la BD va lenta, el
/// siguiente espera y las marcas nuevas se funden en memoria.
///
/// Parada: el host detiene antes el servidor HTTP; después, <see cref="StopAsync"/> corta el lazo y
/// hace un último volcado con tope <see cref="ShutdownFlushTimeout"/>. Si no llega a tiempo (o el
/// proceso muere de golpe) se pierde como mucho un intervalo de telemetría.
/// </summary>
internal sealed class ApiKeyUsageFlushWorker(
    ApiKeyUsageRecorder recorder,
    IServiceScopeFactory scopeFactory,
    IOptions<IdentityOptions> options,
    ILogger<ApiKeyUsageFlushWorker> logger) : BackgroundService
{
    /// <summary>Tope del último volcado durante la parada. Solo lo cambian las pruebas.</summary>
    internal TimeSpan ShutdownFlushTimeout { get; set; } = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Clamp(options.Value.ApiKeyLastUsedFlushSeconds, 1, 3600));
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await FlushAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Parada normal: el último volcado lo hace StopAsync.
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ShutdownFlushTimeout);
        try
        {
            await FlushAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning(
                "Parada sin persistir LastUsedAt de {Count} API key(s): se agotó el tiempo de drenaje",
                recorder.PendingCount);
        }
    }

    /// <summary>
    /// Persiste lo pendiente en una sola pasada. Si falla, lo devuelve al registro (sin pisar usos
    /// más recientes) para el siguiente intervalo.
    /// </summary>
    internal async Task FlushAsync(CancellationToken ct)
    {
        var batch = recorder.TakePending();
        if (batch.Count == 0)
        {
            return;
        }

        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var ids = batch.Keys.ToList();
            var keys = await db.ApiKeys.Where(k => ids.Contains(k.Id)).ToListAsync(ct).ConfigureAwait(false);
            foreach (var key in keys)
            {
                key.MarkUsed(batch[key.Id]);
            }
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Telemetría: un fallo de BD no puede tumbar el host ni la autenticación.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            foreach (var (id, usedAt) in batch)
            {
                recorder.Record(id, usedAt);
            }
            if (ex is OperationCanceledException && ct.IsCancellationRequested)
            {
                throw;
            }
            logger.LogWarning(ex,
                "No se pudo actualizar LastUsedAt de {Count} API key(s); se reintenta en el próximo volcado",
                batch.Count);
        }
    }
}
