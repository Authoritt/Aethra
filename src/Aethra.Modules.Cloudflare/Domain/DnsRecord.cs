using Aethra.Modules.Cloudflare.Domain.Events;
using Aethra.Shared.Kernel.Domain;

namespace Aethra.Modules.Cloudflare.Domain;

/// <summary>
/// Un DNS record gestionado en Cloudflare. Aethra mantiene una copia local para evitar
/// listar el zone en cada operacion y para tener trazabilidad (created/updated/synced).
/// El record vive ligado a una <see cref="CloudflareZone"/> via <see cref="ZoneId"/>.
/// </summary>
public sealed class DnsRecord : AggregateRoot<DnsRecordId>
{
    /// <summary>Zona local a la que pertenece (FK).</summary>
    public CloudflareZoneId ZoneId { get; private set; }

    /// <summary>
    /// Id que Cloudflare devuelve cuando el record fue creado en su lado. Nulo hasta
    /// que <see cref="MarkSynced"/> registra la respuesta del API.
    /// </summary>
    public string? ExternalRecordId { get; private set; }

    public DnsRecordType Type { get; private set; }

    /// <summary>Nombre completo del record (FQDN). Cloudflare normaliza a lowercase.</summary>
    public string Name { get; private set; }

    /// <summary>IP, FQDN o texto segun el tipo. Cloudflare valida segun <see cref="Type"/>.</summary>
    public string Content { get; private set; }

    /// <summary>TTL en segundos. <c>1</c> significa "auto" en Cloudflare.</summary>
    public int Ttl { get; private set; }

    /// <summary>Indica si el trafico pasa por el proxy de Cloudflare (naranja).</summary>
    public bool Proxied { get; private set; }

    public string? Comment { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public DateTimeOffset? SyncedAt { get; private set; }
    public string? LastError { get; private set; }

    /// <summary>
    /// Operación pedida a Cloudflare cuyo resultado aún no consta. Se guarda ANTES de llamar al API: si el
    /// proceso cae o la base falla después, esta fila es el registro duradero que permite terminarla (#62).
    /// Nulo = la copia local coincide con lo último confirmado.
    /// </summary>
    public DnsSyncOperation? PendingOperation { get; private set; }

    /// <summary>
    /// Con la operación en curso, plazo tras el que se da por interrumpida; si falló, hora del próximo intento.
    /// </summary>
    public DateTimeOffset? NextSyncAt { get; private set; }

    public int SyncAttempts { get; private set; }

    /// <summary>Token de concurrencia: solo un proceso puede quedarse con la operación pendiente.</summary>
    public int SyncVersion { get; private set; }

    private DnsRecord(
        DnsRecordId id,
        CloudflareZoneId zoneId,
        DnsRecordType type,
        string name,
        string content,
        int ttl,
        bool proxied,
        string? comment,
        DateTimeOffset now) : base(id)
    {
        ZoneId = zoneId;
        Type = type;
        Name = name;
        Content = content;
        Ttl = ttl;
        Proxied = proxied;
        Comment = comment;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public static DnsRecord Create(
        CloudflareZoneId zoneId,
        DnsRecordType type,
        string name,
        string content,
        int ttl,
        bool proxied,
        string? comment,
        DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(content);
        if (ttl < 1 || ttl > 86400)
        {
            throw new ArgumentOutOfRangeException(nameof(ttl), "TTL debe estar entre 1 y 86400 segundos.");
        }
        var record = new DnsRecord(
            DnsRecordId.New(),
            zoneId,
            type,
            name.Trim().ToLowerInvariant(),
            content.Trim(),
            ttl,
            proxied,
            string.IsNullOrWhiteSpace(comment) ? null : comment.Trim(),
            now);
        return record;
    }

    /// <summary>
    /// Actualiza campos editables. Cualquier valor null deja el actual sin tocar.
    /// </summary>
    public void UpdateContent(string? content, int? ttl, bool? proxied, string? comment, DateTimeOffset now)
    {
        if (content is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(content);
            Content = content.Trim();
        }
        if (ttl is { } t)
        {
            if (t < 1 || t > 86400)
            {
                throw new ArgumentOutOfRangeException(nameof(ttl), "TTL debe estar entre 1 y 86400 segundos.");
            }
            Ttl = t;
        }
        if (proxied is { } p)
        {
            Proxied = p;
        }
        if (comment is not null)
        {
            Comment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim();
        }
        UpdatedAt = now;
        Raise(new DnsRecordUpdatedEvent(Id, ZoneId, Type, Name));
    }

    /// <summary>
    /// Registra que el record existe en Cloudflare con el id externo entregado.
    /// </summary>
    public void MarkSynced(string externalRecordId, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(externalRecordId);
        ExternalRecordId = externalRecordId.Trim();
        SyncedAt = now;
        UpdatedAt = now;
        ClearPending();
        Raise(new DnsRecordCreatedEvent(Id, ZoneId, ExternalRecordId, Type, Name));
    }

    /// <summary>Deja constancia de la operación antes de pedirla a Cloudflare.</summary>
    public void BeginSync(DnsSyncOperation operation, DateTimeOffset leaseUntil)
    {
        PendingOperation = operation;
        NextSyncAt = leaseUntil;
        LastError = null;
        SyncAttempts++;
        SyncVersion++;
    }

    /// <summary>Hay una llamada a Cloudflare en curso: nadie más debe tocar el record todavía.</summary>
    public bool IsSyncInFlight(DateTimeOffset now)
        => PendingOperation is not null && LastError is null && NextSyncAt > now;

    /// <summary>Cloudflare confirmó la actualización pendiente.</summary>
    public void CompleteUpdate(DateTimeOffset now)
    {
        SyncedAt = now;
        ClearPending();
    }

    /// <summary>La operación sigue pendiente; se reintenta a partir de <paramref name="retryAt"/>.</summary>
    public void MarkSyncFailed(string error, DateTimeOffset retryAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(error);
        LastError = error;
        NextSyncAt = retryAt;
        SyncVersion++;
    }

    private void ClearPending()
    {
        PendingOperation = null;
        NextSyncAt = null;
        SyncAttempts = 0;
        LastError = null;
        SyncVersion++;
    }

    public void MarkRemoved()
    {
        Raise(new DnsRecordDeletedEvent(Id, ZoneId, Name));
    }

    // EF Core
    private DnsRecord() : base()
    {
        Name = string.Empty;
        Content = string.Empty;
    }
}
