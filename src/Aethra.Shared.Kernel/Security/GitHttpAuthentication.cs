using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Aethra.Shared.Kernel.Security;

/// <summary>
/// Autenticación de git por HTTP(S) sin que la credencial viaje en argv ni quede en <c>.git/config</c>
/// (#81, #135): se pasa por entorno con <c>GIT_CONFIG_*</c>, limitada al origen del repositorio.
/// </summary>
public static partial class GitHttpAuthentication
{
    /// <summary>
    /// Separa la credencial de la URL. Devuelve la URL que puede ir en argv y las variables de entorno que
    /// debe llevar el proceso git (null si no hace falta ninguna).
    /// <list type="bullet">
    /// <item><c>usuario:clave@</c> en la URL: cabecera Basic con esa credencial, que manda sobre
    /// <paramref name="accessToken"/>.</item>
    /// <item>Solo <c>usuario@</c>: se conserva como <c>credential.username</c>, que para git equivale a
    /// llevarlo en la URL. No se manda como cabecera: un repo público respondería 401 a una clave vacía.</item>
    /// <item><paramref name="accessToken"/>: cabecera Basic, solo por <c>https</c>.</item>
    /// </list>
    /// Las URLs que no son HTTP(S) (ssh, SCP, file) se devuelven sin tocar.
    /// </summary>
    /// <param name="baseEnvironment">Entorno que heredará git; por defecto, el del proceso. Si ya define
    /// <c>GIT_CONFIG_COUNT</c>, la entrada nueva se añade detrás de las existentes.</param>
    public static (string Url, IReadOnlyDictionary<string, string>? Environment) Prepare(
        string repoUrl, string? accessToken = null, IReadOnlyDictionary<string, string>? baseEnvironment = null)
    {
        ArgumentNullException.ThrowIfNull(repoUrl);
        if (!Uri.TryCreate(repoUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return (repoUrl, null);
        }

        var url = uri.UserInfo.Length == 0 ? repoUrl : UserInfoRegex().Replace(repoUrl.Trim(), "$1", 1);
        var prefix = $"{uri.Scheme}://{uri.Authority}/";
        var token = string.IsNullOrWhiteSpace(accessToken) || uri.Scheme != Uri.UriSchemeHttps ? null : accessToken;

        var colon = uri.UserInfo.IndexOf(':', StringComparison.Ordinal);
        var user = Uri.UnescapeDataString(colon < 0 ? uri.UserInfo : uri.UserInfo[..colon]);
        var password = colon < 0 ? token : Uri.UnescapeDataString(uri.UserInfo[(colon + 1)..]);

        if (password is not null)
        {
            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes(
                $"{(uri.UserInfo.Length == 0 ? "x-access-token" : user)}:{password}"));
            // La credencial explícita es la única que se prueba: si el servidor la rechaza, un credential
            // helper del host solo podría retrasar el fallo o contestar con la identidad de otro.
            return (url, Config(baseEnvironment,
                ($"http.{prefix}.extraHeader", $"Authorization: Basic {basic}"),
                ("credential.helper", string.Empty)));
        }
        return user.Length == 0
            ? (url, null)
            : (url, Config(baseEnvironment, ($"credential.{prefix}.username", user)));
    }

    /// <summary>
    /// ¿El stderr de git indica que el servidor rechazó la credencial o que falta una (401/403)? Un 404 no
    /// cuenta: puede ser un repositorio inexistente. Los textos son los de git en inglés, así que el proceso
    /// debe lanzarse con <c>LC_ALL=C</c>.
    /// </summary>
    public static bool IsAuthenticationFailure(string? stderr)
        => !string.IsNullOrEmpty(stderr) && AuthenticationFailureRegex().IsMatch(stderr);

    private static Dictionary<string, string> Config(IReadOnlyDictionary<string, string>? baseEnvironment,
        params ReadOnlySpan<(string Key, string Value)> entries)
    {
        var inherited = baseEnvironment is null
            ? System.Environment.GetEnvironmentVariable("GIT_CONFIG_COUNT")
            : baseEnvironment.GetValueOrDefault("GIT_CONFIG_COUNT");
        var index = int.TryParse(inherited, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in entries)
        {
            environment[$"GIT_CONFIG_KEY_{index}"] = key;
            environment[$"GIT_CONFIG_VALUE_{index}"] = value;
            index++;
        }
        environment["GIT_CONFIG_COUNT"] = index.ToString(CultureInfo.InvariantCulture);
        return environment;
    }

    [GeneratedRegex(@"^([a-z]+://)[^/?#]*@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UserInfoRegex();

    [GeneratedRegex(
        @"Authentication failed for|could not read (Username|Password) for|returned error: 40[13]\b"
        + @"|Permission denied \(publickey",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AuthenticationFailureRegex();
}
