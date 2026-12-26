using Aethra.Modules.Identity.Domain;
using Aethra.Modules.Identity.Infrastructure.Authentication;
using Microsoft.Extensions.Options;

namespace Aethra.Modules.Identity.Infrastructure;

/// <summary>
/// Almacen de un unico usuario admin durante F0 — sin BD.
/// Permite verificar credenciales contra el hash en memoria.
/// </summary>
public sealed class SingleUserStore
{
    public string AdminEmail { get; }
    private readonly string? _hash;

    /// <summary>
    /// GH #141: sin <c>AdminPasswordHash</c> ni <c>AdminPasswordSeed</c> no hay credencial de bootstrap y se
    /// rechaza cualquier contraseña. No existe contraseña por defecto en ningún entorno: producción corre con
    /// <c>ASPNETCORE_ENVIRONMENT=Development</c>, así que mirar el entorno tampoco la haría segura.
    /// </summary>
    public bool HasCredential => _hash is not null;

    public SingleUserStore(IOptions<IdentityOptions> options)
    {
        var opts = options.Value;
        AdminEmail = opts.AdminEmail;

        if (!string.IsNullOrWhiteSpace(opts.AdminPasswordHash))
        {
            _hash = opts.AdminPasswordHash;
        }
        else if (!string.IsNullOrWhiteSpace(opts.AdminPasswordSeed))
        {
            _hash = PasswordHasher.Hash(opts.AdminPasswordSeed);
        }
    }

    public bool ValidateCredentials(string email, string password)
    {
        if (!string.Equals(email, AdminEmail, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return _hash is not null && PasswordHasher.Verify(password, _hash);
    }

    public async ValueTask<bool> ValidateCredentialsAsync(
        string? email,
        string password,
        IAuthenticationAttemptLimiter attemptLimiter,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(attemptLimiter);

        if (_hash is null || string.IsNullOrWhiteSpace(email))
        {
            return false;
        }

        var canonicalAdminEmail = User.NormalizeEmail(AdminEmail);
        if (!string.Equals(User.NormalizeEmail(email), canonicalAdminEmail, StringComparison.Ordinal))
        {
            return false;
        }

        var lease = await attemptLimiter.AcquirePasswordAsync(canonicalAdminEmail, cancellationToken);
        if (!lease.IsAllowed || !PasswordHasher.Verify(password, _hash))
        {
            return false;
        }

        await attemptLimiter.ResetPasswordAsync(canonicalAdminEmail, cancellationToken);
        return true;
    }
}
