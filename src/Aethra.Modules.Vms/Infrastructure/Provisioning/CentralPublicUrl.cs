using System.Net;
using Aethra.Shared.Kernel.Errors;
using Aethra.Shared.Kernel.Results;
using Microsoft.Extensions.Configuration;

namespace Aethra.Modules.Vms.Infrastructure.Provisioning;

/// <summary>
/// GH-35: la URL del central que se escribe en una VM remota (descarga del binario y
/// <c>AETHRA_CENTRAL_URL</c> de su unidad systemd). No hay valor por defecto: <c>localhost</c> en la VM
/// es la propia VM, así que sin una URL alcanzable se falla ANTES de rotar el token o encolar nada.
/// <para>
/// El bucle local solo se acepta con <see cref="AllowLoopbackKey"/>, nunca por el nombre del entorno:
/// hay instalaciones de producción que corren con <c>ASPNETCORE_ENVIRONMENT=Development</c>.
/// </para>
/// </summary>
internal static class CentralPublicUrl
{
    public const string UrlKey = "Aethra:CentralPublicUrl";
    public const string AllowLoopbackKey = "Aethra:AllowLoopbackCentralUrl";

    public static Result<string> Resolve(IConfiguration configuration)
    {
        var configured = configuration[UrlKey]?.Trim();
        if (string.IsNullOrEmpty(configured))
        {
            return Error.Validation("vm.central_url_not_configured",
                $"Falta '{UrlKey}' (variable de entorno Aethra__CentralPublicUrl): la URL http(s) con la que la VM "
                + "alcanza a este central, p. ej. https://aethra.example.com. Sin ella el satélite no puede "
                + "descargarse ni conectarse. No se cambió nada en la VM.");
        }

        // El valor no se repite en el mensaje: una URL con userinfo filtraría la credencial.
        if (!Uri.TryCreate(configured, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            return Error.Validation("vm.central_url_invalid",
                $"'{UrlKey}' (Aethra__CentralPublicUrl) debe ser una URL http(s) absoluta, sin usuario, query ni "
                + "fragmento, p. ej. https://aethra.example.com.");
        }

        if (PointsToTheVmItself(uri) && !AllowsLoopback(configuration))
        {
            return Error.Validation("vm.central_url_loopback",
                $"'{UrlKey}' (Aethra__CentralPublicUrl) apunta a '{uri.Host}', que en la VM remota es la propia VM. "
                + "Configure una URL alcanzable desde la VM. Solo para desarrollo con el satélite en esta misma "
                + $"máquina: '{AllowLoopbackKey}=true'.");
        }

        return Result.Success(uri.GetLeftPart(UriPartial.Path).TrimEnd('/'));
    }

    private static bool AllowsLoopback(IConfiguration configuration)
        => bool.TryParse(configuration[AllowLoopbackKey], out var allowed) && allowed;

    private static bool PointsToTheVmItself(Uri uri)
    {
        if (IPAddress.TryParse(uri.IdnHost, out var ip))
        {
            var address = ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
            return IPAddress.IsLoopback(address)
                || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any);
        }

        var host = uri.IdnHost.TrimEnd('.');
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
    }
}
