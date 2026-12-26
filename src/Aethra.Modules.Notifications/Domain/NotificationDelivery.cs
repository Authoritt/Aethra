using Aethra.Shared.Kernel.Domain;

namespace Aethra.Modules.Notifications.Domain;

public enum NotificationDeliveryStatus
{
    Pending = 0,
    Sent = 1,
    Failed = 2,

    /// <summary>
    /// Reservada ANTES del envío externo (GH-64). Mientras dura, <c>NextAttemptAt</c> es el vencimiento
    /// de la reserva; una reserva vencida es un envío del que no se sabe si salió.
    /// </summary>
    Sending = 3,

    /// <summary>
    /// Terminal: el envío empezó pero su resultado no llegó a guardarse. Puede haberse entregado, así
    /// que no se reenvía solo.
    /// </summary>
    Unknown = 4,
}

/// <summary>
/// Registro de una entrega individual al canal: payload, status y reintentos. El
/// dispatcher BackgroundService reserva cada Pending (Sending), la envía y guarda el resultado;
/// aplica backoff con jitter (max 5 attempts) antes de marcarlo Failed.
/// </summary>
public sealed class NotificationDelivery : AggregateRoot<NotificationDeliveryId>
{
    public NotificationChannelId ChannelId { get; private set; }
    public string EventType { get; private set; }
    public string Payload { get; private set; }
    public NotificationDeliveryStatus Status { get; private set; }
    public int Attempts { get; private set; }
    public string? Error { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? SentAt { get; private set; }
    public DateTimeOffset? NextAttemptAt { get; private set; }

    private NotificationDelivery(
        NotificationDeliveryId id,
        NotificationChannelId channelId,
        string eventType,
        string payload,
        DateTimeOffset now) : base(id)
    {
        ChannelId = channelId;
        EventType = eventType;
        Payload = payload;
        Status = NotificationDeliveryStatus.Pending;
        CreatedAt = now;
        NextAttemptAt = now;
    }

    public static NotificationDelivery Queue(
        NotificationChannelId channelId,
        string eventType,
        string payload,
        DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(eventType))
        {
            throw new ArgumentException("EventType requerido.", nameof(eventType));
        }
        return new NotificationDelivery(
            NotificationDeliveryId.New(),
            channelId,
            eventType.Trim(),
            payload ?? string.Empty,
            now);
    }

    /// <summary>Reserva la entrega para enviarla ya: el poller no la toma hasta <paramref name="leaseUntil"/>.</summary>
    public void BeginSending(DateTimeOffset leaseUntil)
    {
        if (Status != NotificationDeliveryStatus.Pending)
        {
            throw new InvalidOperationException($"No se puede enviar una entrega en estado {Status}.");
        }
        Status = NotificationDeliveryStatus.Sending;
        NextAttemptAt = leaseUntil;
    }

    public void MarkSent(DateTimeOffset now)
    {
        Status = NotificationDeliveryStatus.Sent;
        SentAt = now;
        Attempts++;
        Error = null;
        NextAttemptAt = null;
    }

    public void MarkAttemptFailed(string error, DateTimeOffset? nextAttemptAt, DateTimeOffset now)
    {
        Attempts++;
        Error = Truncate(error, 2000);
        NextAttemptAt = nextAttemptAt;
        // Vuelve a Pending (o sigue) mientras quedan reintentos.
        Status = NotificationDeliveryStatus.Pending;
    }

    public void MarkPermanentlyFailed(string error, DateTimeOffset now)
    {
        Status = NotificationDeliveryStatus.Failed;
        Error = Truncate(error, 2000);
        Attempts++;
        NextAttemptAt = null;
    }

    private static string Truncate(string s, int max)
        => string.IsNullOrEmpty(s) ? string.Empty : (s.Length <= max ? s : s[..max]);

    // EF Core
    private NotificationDelivery() : base()
    {
        EventType = string.Empty;
        Payload = string.Empty;
    }
}
