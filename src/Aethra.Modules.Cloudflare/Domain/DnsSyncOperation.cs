namespace Aethra.Modules.Cloudflare.Domain;

/// <summary>Operación pedida a Cloudflare sobre un <see cref="DnsRecord"/> cuyo resultado aún no consta.</summary>
public enum DnsSyncOperation
{
    Create,
    Update,
    Delete
}
