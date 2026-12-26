namespace Aethra.Modules.Vms.Domain;

/// <summary>
/// Quién pide rotar la huella SSH de una VM y por dónde. Los comandos lo exigen para poder rotar: sin
/// origen no hay rotación, así que ninguna superficie puede cambiar la huella sin quedar registrada.
/// </summary>
/// <param name="ActorType"><c>user</c>, <c>api_key</c> o <c>bootstrap</c> (sesión inicial, sin id propio).</param>
/// <param name="ActorId">Id del usuario o de la API key; null en la sesión bootstrap.</param>
/// <param name="Surface"><see cref="HttpSurface"/>, <see cref="McpSurface"/> o <see cref="InstallSurface"/>.</param>
public sealed record HostKeyRotationOrigin(string ActorType, string? ActorId, string Surface)
{
    public const string HttpSurface = "http";
    public const string McpSurface = "mcp";
    public const string InstallSurface = "install";

    public const string UserActor = "user";
    public const string ApiKeyActor = "api_key";
    public const string BootstrapActor = "bootstrap";

    /// <summary>La API key manda: su handler también emite el id de la key como NameIdentifier.</summary>
    public static HostKeyRotationOrigin FromIds(string? apiKeyId, string? userId, string surface)
        => !string.IsNullOrWhiteSpace(apiKeyId) ? new(ApiKeyActor, apiKeyId, surface)
            : !string.IsNullOrWhiteSpace(userId) ? new(UserActor, userId, surface)
            : new(BootstrapActor, null, surface);
}

/// <summary>
/// Registro de auditoría, solo de alta, de un cambio de la huella SSH de confianza de una VM (GH-137).
/// No tiene FK a la VM para que sobreviva a su borrado.
/// </summary>
public sealed class SshHostKeyRotation
{
    public Guid Id { get; private set; }
    public VmId VmId { get; private set; }

    /// <summary>Huella anterior; null si la VM no tenía ninguna fijada.</summary>
    public string? PreviousFingerprint { get; private set; }
    public string NewFingerprint { get; private set; } = string.Empty;
    public string ActorType { get; private set; } = string.Empty;
    public string? ActorId { get; private set; }
    public string Surface { get; private set; } = string.Empty;
    public DateTimeOffset RotatedAt { get; private set; }

    private SshHostKeyRotation()
    {
    }

    internal static SshHostKeyRotation Create(VmId vmId, string? previous, string current,
        HostKeyRotationOrigin origin, DateTimeOffset now) => new()
        {
            Id = Guid.CreateVersion7(now),
            VmId = vmId,
            PreviousFingerprint = previous,
            NewFingerprint = current,
            ActorType = origin.ActorType,
            ActorId = origin.ActorId,
            Surface = origin.Surface,
            RotatedAt = now,
        };
}
