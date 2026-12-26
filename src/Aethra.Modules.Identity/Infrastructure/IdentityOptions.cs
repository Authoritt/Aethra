namespace Aethra.Modules.Identity.Infrastructure;

/// <summary>
/// Configuracion del modulo Identity desde appsettings:Identity.
///
/// F0: single user, credenciales en config.
/// F1+: tabla User + multi-user (campo OwnerId ya reservado).
/// </summary>
public sealed class IdentityOptions
{
    public string AdminEmail { get; set; } = "admin@aethra.local";

    /// <summary>
    /// Habilita de forma explicita la credencial de bootstrap cuando aun no existe ningun
    /// usuario persistido. El default es <see langword="false"/> para que una instalacion con
    /// migraciones externas no exponga un admin permanente por tener la tabla vacia.
    /// En cuanto existe un usuario, la ruta bootstrap queda cerrada aunque esta bandera siga activa.
    /// </summary>
    public bool AllowBootstrapLogin { get; set; }

    /// <summary>
    /// Si esta presente, se trata como password en texto plano que se hashea en memoria
    /// al arranque. Recomendado: settear via variable de entorno
    /// <c>Identity__AdminPasswordSeed</c> en primer arranque y removerla despues.
    /// Si no se configura (null o espacios), el seeder asegura los roles builtin pero no crea
    /// ningun usuario admin inicial (sin contraseñas por defecto).
    /// </summary>
    public string? AdminPasswordSeed { get; set; }

    /// <summary>
    /// Alternativa: hash ya generado (formato del <c>PasswordHasher</c>).
    /// Tiene precedencia sobre <see cref="AdminPasswordSeed"/>.
    /// </summary>
    public string? AdminPasswordHash { get; set; }

    /// <summary>
    /// F12.1B — issuer mostrado en Google Authenticator / 1Password / Authy cuando el
    /// usuario escanea el QR. Default <c>Aethra</c>.
    /// </summary>
    public string TotpIssuer { get; set; } = "Aethra";

    /// <summary>
    /// F12.1B — secret HMAC para firmar el JWT corto del segundo step del login (entre
    /// password OK y TOTP code OK). Si no se setea, se autogenera al arranque y persiste en
    /// memoria solo por la vida del proceso (los tokens emitidos antes de un restart pierden
    /// validez — aceptable porque tienen TTL 15min). En despliegues con varias replicas es
    /// obligatorio configurar el mismo valor en todas para que cualquier replica pueda validar
    /// un challenge emitido por otra.
    /// </summary>
    public string? TotpChallengeSigningKey { get; set; }

    /// <summary>Presupuesto compartido de intentos para el paso de contrasena del login.</summary>
    public AuthenticationRateLimitOptions RateLimit { get; set; } = new();

    /// <summary>
    /// Ventana en segundos durante la cual se confía en la validación previa de la cookie
    /// de sesión sin consultar la base de datos (#82).
    /// El valor predeterminado es 0 (revalida contra la BD en cada petición entrante).
    /// Si es mayor a 0, la hora de la última validación exitosa se guarda en las propiedades
    /// de autenticación de la cookie y las peticiones dentro del intervalo se consideran válidas
    /// sin consultar la base de datos.
    /// </summary>
    public int SessionValidationIntervalSeconds { get; set; }

    /// <summary>
    /// Cada cuántos segundos se persiste <c>LastUsedAt</c> de las API keys usadas (#90). Es
    /// telemetría aproximada, no auditoría: el valor visible puede ir atrasado hasta este intervalo
    /// (más lo que tarde la escritura), y cada key genera como mucho una escritura por intervalo y
    /// réplica. Se acota a 1–3600.
    /// </summary>
    public int ApiKeyLastUsedFlushSeconds { get; set; } = 60;
}

public sealed class AuthenticationRateLimitOptions
{
    /// <summary>Intentos de contrasena permitidos por cuenta dentro de la ventana.</summary>
    public int PasswordAttemptLimit { get; set; } = 5;

    /// <summary>
    /// Ventana fija en segundos. Seguir intentando durante el bloqueo no la prolonga.
    /// </summary>
    public int PasswordWindowSeconds { get; set; } = 300;
}
