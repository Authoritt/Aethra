using Aethra.Modules.Mcp.Tools;
using Aethra.Shared.Kernel.Errors;

namespace Aethra.Modules.Mcp.Security;

/// <summary>
/// Helpers para que las tools devuelvan errores estructurados JSON al cliente MCP
/// (cualquier excepción que escape de una tool quedaría como un error opaco del SDK).
/// </summary>
internal static class McpResponses
{
    /// <summary>Forma estable: <c>{ ok: false, error: { code, message, type } }</c>.</summary>
    public static object Failure(string code, string message, string? type = null) => new
    {
        ok = false,
        error = new
        {
            code,
            message,
            type = type ?? "failure",
        },
    };

    public static object FromError(Error error) => Failure(error.Code, error.Message, error.Type.ToString().ToLowerInvariant());

    /// <summary>Falta de scope. El cliente debería pedir una API key con el scope indicado.</summary>
    public static object InsufficientScope(string required) => Failure(
        code: "insufficient_scope",
        message: $"Se requiere el scope '{required}' para invocar esta tool.",
        type: "forbidden");

    /// <summary>Tool reconocida pero no implementada todavía (devuelve la fase que la entregará).</summary>
    public static object NotImplemented(string toolName, string plannedIn) => Failure(
        code: "not_implemented",
        message: $"La tool '{toolName}' aún no está implementada. Planeada para {plannedIn}.",
        type: "failure");

    /// <summary>
    /// Éxito de una tool de SOLO LECTURA: <c>{ ok: true, data }</c>. Una tool que muta no puede usarlo:
    /// declara qué prueba su respuesta con <see cref="Receipt"/>, <see cref="CommandResult"/> o
    /// <see cref="McpWriteBack"/>. Lo vigila <c>McpEvidenceTests</c> (issue #27).
    /// </summary>
    public static object Ok(object data) => new { ok = true, data };

    /// <summary>
    /// Sugerencia de siguiente tool para el agente IA. Devuelta como parte del array
    /// <c>next_actions</c> tras mutaciones para guiar el flujo (ej. tras crear un channel,
    /// sugerir test_channel).
    /// </summary>
    public sealed record NextAction(string Tool, string Why, object? SuggestedArgs);

    /// <summary>
    /// Acuse: el comando terminó sin error y nada más. Solo lleva el objeto al que se dirigió y el
    /// nombre de la acción; nunca los valores pedidos, que parecerían el estado resultante.
    /// </summary>
    public static object Receipt(object data, IReadOnlyList<NextAction>? nextActions = null)
        => ConEvidencia(McpEvidence.Receipt, data, nextActions);

    /// <summary>
    /// Valores que devolvió el propio comando (la entidad que guardó, el id que generó). No hubo una
    /// lectura posterior: una escritura concurrente pudo cambiarlos después.
    /// </summary>
    public static object CommandResult(object? data, IReadOnlyList<NextAction>? nextActions = null)
        => ConEvidencia(McpEvidence.CommandResult, data, nextActions);

    /// <summary>
    /// Estado releído después de escribir. Solo lo llama <see cref="McpWriteBack"/>, que es quien hace
    /// la relectura: invocarlo a mano sería afirmar algo que nadie comprobó.
    /// </summary>
    public static object Persisted(object data, IReadOnlyList<NextAction>? nextActions = null)
        => ConEvidencia(McpEvidence.Persisted, data, nextActions);

    private static object ConEvidencia(string evidence, object? data, IReadOnlyList<NextAction>? nextActions)
        => nextActions is null
            ? new { ok = true, evidence, data }
            : new { ok = true, evidence, data, next_actions = nextActions };

    /// <summary>Éxito de solo lectura con sugerencias de siguientes pasos para el agente IA.</summary>
    public static object OkWithNextActions(object data, IReadOnlyList<NextAction> nextActions) => new
    {
        ok = true,
        data,
        next_actions = nextActions,
    };

    /// <summary>
    /// Respuesta de dry_run: no se ejecuta la mutación. Devuelve el plan + el endpoint REST
    /// que se hubiera llamado + las sugerencias de siguientes pasos.
    /// </summary>
    public static object DryRun(string wouldCall, object plan, IReadOnlyList<NextAction>? nextActions = null) => new
    {
        ok = true,
        dry_run = true,
        would_call = wouldCall,
        plan,
        next_actions = nextActions ?? [],
    };
}
