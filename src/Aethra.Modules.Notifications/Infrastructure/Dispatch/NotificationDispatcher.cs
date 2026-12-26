using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Aethra.Modules.Notifications.Domain;
using Aethra.Modules.Notifications.Infrastructure.Email;
using Aethra.Shared.Kernel.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aethra.Modules.Notifications.Infrastructure.Dispatch;

/// <summary>
/// BackgroundService que polea <see cref="NotificationDelivery"/> Pending cada 5s y dispara
/// segun el tipo del canal. Reintentos con backoff exponencial + jitter, max 5 attempts, despues
/// queda marcada Failed permanente. Cada entrega se reserva en la base antes de enviarse (GH-64).
/// </summary>
public sealed class NotificationDispatcher(
    IServiceScopeFactory scopeFactory,
    IHttpClientFactory httpClientFactory,
    INotificationConfigCodec codec,
    IClock clock,
    ILogger<NotificationDispatcher> logger) : BackgroundService
{
    private const int MaxAttempts = 5;
    private const int PollIntervalMs = 5_000;
    private const int BatchSize = 25;

    /// <summary>Cuánto se reserva una entrega antes de darla por ambigua.</summary>
    internal static readonly TimeSpan SendLease = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(60);

    private const string IdempotencyHeader = "Idempotency-Key";

    private const string AmbiguousRetried =
        "El resultado del envío anterior no se guardó; se reintenta con la misma Idempotency-Key.";
    private const string AmbiguousNotRetried =
        "El resultado del envío no se guardó: puede haberse entregado. No se reenvía para no duplicarlo.";

    /// <summary>Esperas entre intentos de guardar un resultado ya conocido.</summary>
    internal IReadOnlyList<TimeSpan> OutcomeRetryDelays { get; init; } =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15)];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("NotificationDispatcher arrancando (poll cada {Ms}ms)", PollIntervalMs);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessBatchAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "NotificationDispatcher: fallo en loop principal");
            }

            try
            {
                await Task.Delay(PollIntervalMs, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
        }
    }

    internal async Task ProcessBatchAsync(CancellationToken ct)
    {
        await RecoverExpiredLeasesAsync(ct).ConfigureAwait(false);

        List<NotificationDelivery> pending;
        Dictionary<NotificationChannelId, NotificationChannel> channels;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
            var now = clock.UtcNow;
            pending = await db.NotificationDeliveries
                .AsNoTracking()
                .Where(d => d.Status == NotificationDeliveryStatus.Pending
                    && (d.NextAttemptAt == null || d.NextAttemptAt <= now))
                .OrderBy(d => d.CreatedAt)
                .Take(BatchSize)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            if (pending.Count == 0) { return; }

            var channelIds = pending.Select(d => d.ChannelId).Distinct().ToList();
            channels = await db.NotificationChannels
                .AsNoTracking()
                .Where(c => channelIds.Contains(c.Id))
                .ToDictionaryAsync(c => c.Id, ct)
                .ConfigureAwait(false);
        }

        // Cada entrega es independiente: reserva → envío → resultado, con su propio scope. Un fallo al
        // guardar una no borra lo que ya se sabe de las demás (GH-64).
        foreach (var delivery in pending)
        {
            ct.ThrowIfCancellationRequested();
            if (!await TryClaimAsync(delivery.Id, ct).ConfigureAwait(false))
            {
                continue; // otra réplica la reservó
            }

            if (!channels.TryGetValue(delivery.ChannelId, out var channel))
            {
                // Canal borrado mientras la entrega estaba pendiente: marcar failed permanente.
                await RecordOutcomeAsync(delivery.Id, delivered: false, d => d.MarkPermanentlyFailed("Canal no existe", clock.UtcNow))
                    .ConfigureAwait(false);
                continue;
            }
            if (!channel.IsActive)
            {
                await RecordOutcomeAsync(delivery.Id, delivered: false, d => d.MarkPermanentlyFailed("Canal inactivo", clock.UtcNow))
                    .ConfigureAwait(false);
                continue;
            }

            await DeliverClaimedAsync(delivery, channel).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Reserva duradera previa al envío: un UPDATE condicional, así que solo una réplica gana la fila y,
    /// si la base no responde, no sale nada.
    /// </summary>
    private async Task<bool> TryClaimAsync(NotificationDeliveryId id, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        var now = clock.UtcNow;
        var leaseUntil = now + SendLease;
        var claimed = await db.NotificationDeliveries
            .Where(d => d.Id == id
                && d.Status == NotificationDeliveryStatus.Pending
                && (d.NextAttemptAt == null || d.NextAttemptAt <= now))
            .ExecuteUpdateAsync(set => set
                .SetProperty(d => d.Status, NotificationDeliveryStatus.Sending)
                .SetProperty(d => d.NextAttemptAt, (DateTimeOffset?)leaseUntil), ct)
            .ConfigureAwait(false);
        return claimed == 1;
    }

    /// <summary>
    /// Resuelve las reservas vencidas: envíos cuyo resultado no se guardó (caída del proceso o de la base).
    /// <list type="bullet">
    /// <item>Webhook: se reintenta, porque el receptor recibe la misma <c>Idempotency-Key</c> y puede descartar
    /// el duplicado.</item>
    /// <item>Slack, Discord, Telegram y Email no tienen deduplicación: quedan <c>Unknown</c>, sin reenvío.</item>
    /// </list>
    /// Son UPDATE condicionales sobre el mismo instante para que varias réplicas no se pisen.
    /// </summary>
    private async Task RecoverExpiredLeasesAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        var now = clock.UtcNow;
        var expired = db.NotificationDeliveries
            .Where(d => d.Status == NotificationDeliveryStatus.Sending && d.NextAttemptAt <= now);

        var retried = await expired
            .Where(d => d.Attempts + 1 < MaxAttempts
                && db.NotificationChannels.Any(c => c.Id == d.ChannelId && c.Type == NotificationChannelType.Webhook))
            .ExecuteUpdateAsync(set => set
                .SetProperty(d => d.Status, NotificationDeliveryStatus.Pending)
                .SetProperty(d => d.Attempts, d => d.Attempts + 1)
                .SetProperty(d => d.NextAttemptAt, (DateTimeOffset?)now)
                .SetProperty(d => d.Error, AmbiguousRetried), ct)
            .ConfigureAwait(false);

        var unknown = await expired
            .ExecuteUpdateAsync(set => set
                .SetProperty(d => d.Status, NotificationDeliveryStatus.Unknown)
                .SetProperty(d => d.Attempts, d => d.Attempts + 1)
                .SetProperty(d => d.NextAttemptAt, (DateTimeOffset?)null)
                .SetProperty(d => d.Error, AmbiguousNotRetried), ct)
            .ConfigureAwait(false);

        if (retried + unknown > 0)
        {
            logger.LogWarning(
                "NotificationDispatcher: {Total} envíos sin resultado guardado; {Retried} webhooks se reintentan con la misma Idempotency-Key y {Unknown} quedan Unknown (no se reenvían).",
                retried + unknown, retried, unknown);
        }
    }

    public async Task<(bool ok, string? error)> TryDeliverOneAsync(
        NotificationDelivery delivery, NotificationChannel channel, CancellationToken ct)
    {
        // Acotado muy por debajo de SendLease: una reserva no puede vencer con el envío todavía en curso.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(SendTimeout);
        try
        {
            await DispatchByTypeAsync(channel, delivery, timeout.Token).ConfigureAwait(false);
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private async Task DeliverClaimedAsync(NotificationDelivery delivery, NotificationChannel channel)
    {
        // Sin el token de parada: cortar un envío en curso lo volvería ambiguo. Lo acota SendTimeout.
        var (ok, error) = await TryDeliverOneAsync(delivery, channel, CancellationToken.None).ConfigureAwait(false);
        if (ok)
        {
            var sentAt = clock.UtcNow;
            await RecordOutcomeAsync(delivery.Id, delivered: true, d => d.MarkSent(sentAt)).ConfigureAwait(false);
            await TouchChannelAsync(channel.Id, sentAt).ConfigureAwait(false);
            return;
        }

        if (delivery.Attempts + 1 >= MaxAttempts)
        {
            await RecordOutcomeAsync(delivery.Id, delivered: false, d => d.MarkPermanentlyFailed(error ?? "unknown", clock.UtcNow))
                .ConfigureAwait(false);
            logger.LogWarning(
                "NotificationDelivery {Id} failed permanente tras {Attempts} attempts: {Error}",
                delivery.Id, delivery.Attempts + 1, error);
        }
        else
        {
            var backoff = ComputeBackoff(delivery.Attempts);
            await RecordOutcomeAsync(delivery.Id, delivered: false,
                    d => d.MarkAttemptFailed(error ?? "unknown", clock.UtcNow + backoff, clock.UtcNow))
                .ConfigureAwait(false);
            logger.LogInformation(
                "NotificationDelivery {Id} attempt {Attempt} failed, retry en {Seconds}s: {Error}",
                delivery.Id, delivery.Attempts + 1, backoff.TotalSeconds, error);
        }
    }

    /// <summary>
    /// Guarda el resultado de UNA entrega en su propia transacción, reintentando mientras el proceso
    /// todavía lo sabe. Si no se consigue, la fila sigue <c>Sending</c> y la resuelve
    /// <see cref="RecoverExpiredLeasesAsync"/>, nunca el reintento ordinario.
    /// </summary>
    private async Task RecordOutcomeAsync(NotificationDeliveryId id, bool delivered, Action<NotificationDelivery> apply)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
                var delivery = await db.NotificationDeliveries.FirstOrDefaultAsync(d => d.Id == id)
                    .ConfigureAwait(false);
                // Un fallo tardío no pisa lo que otra réplica ya resolvió; una entrega confirmada sí cuenta siempre.
                if (delivery is null || (!delivered && delivery.Status != NotificationDeliveryStatus.Sending))
                {
                    return;
                }
                apply(delivery);
                await db.SaveChangesAsync().ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (attempt < OutcomeRetryDelays.Count)
            {
                logger.LogWarning(ex, "NotificationDelivery {Id}: no se pudo guardar el resultado, se reintenta.", id);
                await Task.Delay(OutcomeRetryDelays[attempt]).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogError(ex,
                    "NotificationDelivery {Id}: el resultado del envío NO quedó guardado; se tratará como ambiguo al vencer la reserva.", id);
                return;
            }
        }
    }

    /// <summary>Dato informativo del canal: su fallo no debe afectar al resultado de la entrega.</summary>
    private async Task TouchChannelAsync(NotificationChannelId id, DateTimeOffset deliveredAt)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
            await db.NotificationChannels.Where(c => c.Id == id)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(c => c.LastDeliveredAt, (DateTimeOffset?)deliveredAt)
                    .SetProperty(c => c.UpdatedAt, deliveredAt))
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "NotificationChannel {Id}: no se pudo actualizar last_delivered_at.", id);
        }
    }

    private async Task DispatchByTypeAsync(NotificationChannel channel, NotificationDelivery delivery, CancellationToken ct)
    {
        var (eventType, payload) = (delivery.EventType, delivery.Payload);
        var configJson = codec.Decode(channel.ConfigCipher);
        switch (channel.Type)
        {
            case NotificationChannelType.Slack:
                await DispatchSlackAsync(configJson, eventType, payload, ct).ConfigureAwait(false);
                break;
            case NotificationChannelType.Discord:
                await DispatchDiscordAsync(configJson, eventType, payload, ct).ConfigureAwait(false);
                break;
            case NotificationChannelType.Telegram:
                await DispatchTelegramAsync(configJson, eventType, payload, ct).ConfigureAwait(false);
                break;
            case NotificationChannelType.Webhook:
                await DispatchWebhookAsync(configJson, delivery.Id, eventType, payload, ct).ConfigureAwait(false);
                break;
            case NotificationChannelType.Email:
                await DispatchEmailAsync(configJson, channel.Name, eventType, payload, ct).ConfigureAwait(false);
                break;
            default:
                throw new NotSupportedException($"Channel type no soportado: {channel.Type}");
        }
    }

    private async Task DispatchSlackAsync(string configJson, string eventType, string payload, CancellationToken ct)
    {
        var cfg = JsonSerializer.Deserialize<SlackConfig>(configJson)
            ?? throw new InvalidOperationException("Config Slack invalida.");
        var text = BuildHumanText(eventType, payload);
        await PostJsonAsync(cfg.WebhookUrl, new { text }, ct).ConfigureAwait(false);
    }

    private async Task DispatchDiscordAsync(string configJson, string eventType, string payload, CancellationToken ct)
    {
        var cfg = JsonSerializer.Deserialize<DiscordConfig>(configJson)
            ?? throw new InvalidOperationException("Config Discord invalida.");
        var text = BuildHumanText(eventType, payload);
        await PostJsonAsync(cfg.WebhookUrl, new { content = text }, ct).ConfigureAwait(false);
    }

    private async Task DispatchTelegramAsync(string configJson, string eventType, string payload, CancellationToken ct)
    {
        var cfg = JsonSerializer.Deserialize<TelegramConfig>(configJson)
            ?? throw new InvalidOperationException("Config Telegram invalida.");
        var text = BuildHumanText(eventType, payload);
        var url = $"https://api.telegram.org/bot{cfg.BotToken}/sendMessage";
        await PostJsonAsync(url, new { chat_id = cfg.ChatId, text }, ct).ConfigureAwait(false);
    }

    private async Task DispatchWebhookAsync(string configJson, NotificationDeliveryId deliveryId, string eventType, string payload, CancellationToken ct)
    {
        var cfg = JsonSerializer.Deserialize<WebhookConfig>(configJson)
            ?? throw new InvalidOperationException("Config Webhook invalida.");

        using var client = httpClientFactory.CreateClient("notifications");
        using var request = new HttpRequestMessage(
            new HttpMethod(string.IsNullOrWhiteSpace(cfg.HttpMethod) ? "POST" : cfg.HttpMethod),
            cfg.Url);
        request.Content = new StringContent(
            JsonSerializer.Serialize(new { event_type = eventType, payload = JsonSerializer.Deserialize<JsonElement>(payload) }),
            Encoding.UTF8, "application/json");

        if (cfg.Headers is not null)
        {
            foreach (var (k, v) in cfg.Headers)
            {
                request.Headers.TryAddWithoutValidation(k, v);
            }
        }

        // Estable entre reintentos: el receptor puede descartar un duplicado. Una cabecera configurada
        // por el operador con ese nombre manda.
        if (!request.Headers.Contains(IdempotencyHeader))
        {
            request.Headers.TryAddWithoutValidation(IdempotencyHeader, deliveryId.ToString());
        }

        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Webhook respondio {(int)response.StatusCode}");
        }
    }

    private async Task DispatchEmailAsync(string configJson, string channelName, string eventType, string payload, CancellationToken ct)
    {
        var cfg = JsonSerializer.Deserialize<EmailConfig>(configJson)
            ?? throw new InvalidOperationException("Config Email invalida.");

        var subject = $"[Aethra] {eventType}";
        var body = BuildHumanText(eventType, payload);

        // Email sender es scoped (lee IIntegrationCredentialResolver tambien scoped).
        // Como este dispatcher es singleton, abrimos scope on-demand para el envio SMTP.
        await using var scope = scopeFactory.CreateAsyncScope();
        var emailSender = scope.ServiceProvider.GetRequiredService<IEmailSender>();
        await emailSender.SendAsync(cfg.SmtpCredentialName, cfg.From, cfg.To, subject, body, ct)
            .ConfigureAwait(false);
    }

    private async Task PostJsonAsync<TPayload>(string url, TPayload body, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            throw new InvalidOperationException($"URL invalida: '{url}'.");
        }
        using var client = httpClientFactory.CreateClient("notifications");
        using var response = await client.PostAsJsonAsync(uri, body, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var responseBody = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new HttpRequestException(
                $"Endpoint respondio {(int)response.StatusCode}: {Truncate(responseBody, 200)}");
        }
    }

    private static string BuildHumanText(string eventType, string payload)
        => $"Aethra event: {eventType}\n{payload}";

    private static string Truncate(string s, int max)
        => string.IsNullOrEmpty(s) ? string.Empty : (s.Length <= max ? s : s[..max]);

    private static TimeSpan ComputeBackoff(int attempts)
    {
        var baseSeconds = Math.Min(Math.Pow(2, attempts), 300);
        var jitter = Random.Shared.NextDouble() * 0.3 * baseSeconds;
        return TimeSpan.FromSeconds(baseSeconds + jitter);
    }

    // ---------- Config DTOs (deserializados desde el JSON cifrado, snake_case desde la UI) ----------
    private sealed record SlackConfig(
        [property: System.Text.Json.Serialization.JsonPropertyName("webhook_url")] string WebhookUrl);
    private sealed record DiscordConfig(
        [property: System.Text.Json.Serialization.JsonPropertyName("webhook_url")] string WebhookUrl);
    private sealed record TelegramConfig(
        [property: System.Text.Json.Serialization.JsonPropertyName("bot_token")] string BotToken,
        [property: System.Text.Json.Serialization.JsonPropertyName("chat_id")] string ChatId);
    private sealed record WebhookConfig(
        [property: System.Text.Json.Serialization.JsonPropertyName("url")] string Url,
        [property: System.Text.Json.Serialization.JsonPropertyName("http_method")] string? HttpMethod,
        [property: System.Text.Json.Serialization.JsonPropertyName("headers")] Dictionary<string, string>? Headers);
    private sealed record EmailConfig(
        [property: System.Text.Json.Serialization.JsonPropertyName("smtp_credential_name")] string SmtpCredentialName,
        [property: System.Text.Json.Serialization.JsonPropertyName("from")] string From,
        [property: System.Text.Json.Serialization.JsonPropertyName("to")] string To);
}
