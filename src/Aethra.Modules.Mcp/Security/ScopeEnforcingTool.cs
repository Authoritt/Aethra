using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol.Types;
using ModelContextProtocol.Server;
using ModelContextProtocol.Utils.Json;

namespace Aethra.Modules.Mcp.Security;

/// <summary>
/// Comprueba los scopes declarados con <see cref="RequiresScopeAttribute"/> antes de delegar en la
/// tool. Si faltan, el cuerpo no llega a ejecutarse (ni a construirse la clase que lo contiene).
/// </summary>
internal sealed class ScopeEnforcingTool(McpServerTool inner, IReadOnlyList<RequiresScopeAttribute> requirements)
    : DelegatingMcpServerTool(inner)
{
    public override async ValueTask<CallToolResponse> InvokeAsync(
        RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var services = request.Services
            ?? throw new InvalidOperationException("La llamada MCP no trae servicios: no se puede comprobar el scope.");
        var caller = services.GetRequiredService<IMcpCallerContext>();

        foreach (var requirement in requirements)
        {
            if (!requirement.AnyOf.Any(caller.HasScope))
            {
                return Denied(requirement);
            }
        }

        return await base.InvokeAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Mismo JSON que devolvía la guarda del cuerpo: los clientes no notan el cambio.</summary>
    private static CallToolResponse Denied(RequiresScopeAttribute requirement) => new()
    {
        Content =
        [
            new Content
            {
                Type = "text",
                Text = JsonSerializer.Serialize(
                    McpResponses.InsufficientScope(string.Join("' o '", requirement.AnyOf)),
                    McpJsonUtilities.DefaultOptions),
            },
        ],
    };
}

internal static class ScopeEnforcingToolRegistration
{
    private const BindingFlags ToolMethods =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

    /// <summary>
    /// Registra las tools de <paramref name="toolTypes"/> envueltas en <see cref="ScopeEnforcingTool"/>.
    /// Lanza si alguna no declara su scope: la ausencia no puede ser el estado silencioso.
    /// </summary>
    public static IServiceCollection AddScopeEnforcedTools(this IServiceCollection services, IEnumerable<Type> toolTypes)
    {
        var undeclared = new List<string>();

        foreach (var type in toolTypes.Where(t => t.IsDefined(typeof(McpServerToolTypeAttribute))))
        {
            foreach (var method in type.GetMethods(ToolMethods))
            {
                if (method.GetCustomAttribute<McpServerToolAttribute>() is not { } tool)
                {
                    continue;
                }

                var requirements = method.GetCustomAttributes<RequiresScopeAttribute>().ToArray();
                if (requirements.Length == 0
                    || requirements.Any(r => r.AnyOf.Count == 0 || r.AnyOf.Any(string.IsNullOrWhiteSpace)))
                {
                    undeclared.Add($"{tool.Name ?? method.Name} ({type.Name}.{method.Name})");
                    continue;
                }

                services.AddSingleton<McpServerTool>(sp => new ScopeEnforcingTool(
                    method.IsStatic
                        ? McpServerTool.Create(method, (object?)null, new McpServerToolCreateOptions { Services = sp })
                        : McpServerTool.Create(method, type, new McpServerToolCreateOptions { Services = sp }),
                    requirements));
            }
        }

        return undeclared.Count == 0
            ? services
            : throw new InvalidOperationException(
                "Tools MCP sin [RequiresScope(...)]: " + string.Join(", ", undeclared));
    }

    /// <summary>
    /// Segunda red: una tool registrada por otra vía (<c>WithTools</c>, <c>WithToolsFromAssembly</c>)
    /// llegaría al servidor sin envolver. Se comprueba al arrancar sobre la colección final.
    /// </summary>
    public static IServiceCollection ValidateAllToolsEnforceScopes(this IServiceCollection services)
    {
        services.AddOptions<McpServerOptions>()
            .Validate(
                options => options.Capabilities?.Tools?.ToolCollection is not { } tools
                    || tools.All(t => t is ScopeEnforcingTool),
                "Hay tools MCP registradas fuera de AddScopeEnforcedTools: se ejecutarían sin comprobar su scope.")
            .ValidateOnStart();
        return services;
    }
}
