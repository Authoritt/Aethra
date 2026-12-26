using System.Text.Json;
using Aethra.Modules.Projects.UseCases.Instances.Queries;
using Aethra.Modules.Projects.UseCases.Templates.Queries;
using Aethra.Shared.Kernel.Errors;
using Aethra.Shared.Kernel.Results;
using MediatR;
using ModelContextProtocol.Protocol.Types;
using ModelContextProtocol.Server;

namespace Aethra.Modules.Mcp.Security;

/// <summary>
/// Simulación de las tools que mutan. Contrato: con <c>dryRun=true</c> solo se LEE; la respuesta
/// lleva el endpoint equivalente y el plan (estado actual y lo pedido). Una tool que no pueda
/// simularse lo declara en su descripción con <see cref="ExceptionMarker"/> y el motivo.
/// </summary>
internal static class McpDryRun
{
    public const string Param =
        "Si true, NO ejecuta: devuelve el plan. Comprueba que el objetivo existe cuando aplica, pero no repite "
        + "todas las validaciones de la ejecución real.";

    public const string ExceptionMarker = "[Sin dryRun: ";

    /// <summary>Plan sobre un objeto existente: si no se puede leer, devuelve el mismo error que daría ejecutar.</summary>
    public static async Task<object> PlanAsync<T>(Task<Result<T>> read, string wouldCall, Func<T, object> plan)
    {
        var target = await read.ConfigureAwait(false);
        return target.IsSuccess
            ? McpResponses.DryRun(wouldCall, plan(target.Value))
            : McpResponses.FromError(target.Error);
    }

    /// <summary>Busca en un listado un objeto que no tiene consulta por id.</summary>
    public static async Task<Result<T>> FindAsync<T>(
        Task<Result<IReadOnlyList<T>>> list, Func<T, bool> match, string id)
        where T : class
    {
        var all = await list.ConfigureAwait(false);
        if (!all.IsSuccess)
        {
            return all.Error;
        }
        return all.Value.FirstOrDefault(match) is { } found ? found : NotFound(id);
    }

    /// <summary>Igual, cuando el listado cuelga de un padre (record→zona, binding→servicio).</summary>
    public static async Task<Result<T>> FindInAsync<TParent, T>(
        Task<Result<IReadOnlyList<TParent>>> parents,
        Func<TParent, Task<Result<IReadOnlyList<T>>>> children,
        Func<T, bool> match,
        string id)
        where T : class
    {
        var all = await parents.ConfigureAwait(false);
        if (!all.IsSuccess)
        {
            return all.Error;
        }
        foreach (var parent in all.Value)
        {
            var list = await children(parent).ConfigureAwait(false);
            if (!list.IsSuccess)
            {
                return list.Error;
            }
            if (list.Value.FirstOrDefault(match) is { } found)
            {
                return found;
            }
        }
        return NotFound(id);
    }

    /// <summary>Plan de un deploy nativo: qué servicios, desde qué rama y en qué VM.</summary>
    public static async Task<object> NativeDeployAsync(
        IMediator mediator, string instanceId, string? serviceName, CancellationToken ct)
    {
        var instance = await mediator.Send(new GetInstanceByIdQuery(instanceId), ct).ConfigureAwait(false);
        if (!instance.IsSuccess)
        {
            return McpResponses.FromError(instance.Error);
        }
        var i = instance.Value;
        var template = await mediator.Send(new GetTemplateByIdQuery(i.templateId), ct).ConfigureAwait(false);
        if (!template.IsSuccess)
        {
            return McpResponses.FromError(template.Error);
        }
        var services = template.Value.services
            .Where(s => serviceName is null || string.Equals(s.name, serviceName, StringComparison.OrdinalIgnoreCase))
            .Select(s => new { s.name, s.buildMode, s.image, s.port })
            .ToList();
        if (serviceName is not null && services.Count == 0)
        {
            return McpResponses.FromError(Error.NotFound(
                "mcp.dry_run_service_not_found", $"El template no tiene un servicio '{serviceName}'."));
        }
        return McpResponses.DryRun(
            $"POST /api/instances/{instanceId}/deploy-native",
            new
            {
                action = "deploy nativo en background; reemplaza los contenedores en marcha",
                instanceId,
                i.slug,
                i.environment,
                i.targetVmId,
                trackedRef = i.effectiveTrackedRef,
                services,
            });
    }

    /// <summary>URL sin usuario ni token incrustados: el plan no repite credenciales.</summary>
    public static string WithoutUserInfo(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.UserInfo.Length > 0
            ? uri.GetComponents(UriComponents.AbsoluteUri & ~UriComponents.UserInfo, UriFormat.UriEscaped)
            : url;

    private static Error NotFound(string id)
        => Error.NotFound("mcp.dry_run_target_not_found", $"No existe '{id}': no hay nada que simular.");
}

/// <summary>
/// Pedir una simulación nunca ejecuta. El SDK ignora los argumentos que no conoce, así que
/// <c>dry_run: true</c> (el parámetro es <c>dryRun</c>), o <c>dryRun</c> en una tool que no lo
/// admite, mutaría de verdad. Aquí se rechaza.
/// </summary>
internal sealed class DryRunGuardTool(McpServerTool inner) : DelegatingMcpServerTool(inner)
{
    public override async ValueTask<CallToolResponse> InvokeAsync(
        RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ProtocolTool.Annotations?.ReadOnlyHint != true
            && request.Params?.Arguments is { } arguments
            && arguments.FirstOrDefault(a => IsDryRun(a.Key) && a.Value.ValueKind != JsonValueKind.False).Key is { } key
            && !Accepts(key))
        {
            var rejection = Accepts("dryRun")
                ? McpResponses.Failure("dry_run_misspelled",
                    $"El parámetro se llama 'dryRun', no '{key}'. No se ejecutó nada.", "validation")
                : McpResponses.Failure("dry_run_not_supported",
                    $"'{ProtocolTool.Name}' no admite simulación. No se ejecutó nada.", "validation");
            return McpResponses.ToCallToolResponse(rejection);
        }

        return await base.InvokeAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private bool Accepts(string parameter)
        => ProtocolTool.InputSchema.TryGetProperty("properties", out var properties)
            && properties.TryGetProperty(parameter, out _);

    private static bool IsDryRun(string key)
        => string.Equals(
            key.Replace("_", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal),
            "dryrun", StringComparison.OrdinalIgnoreCase);
}
