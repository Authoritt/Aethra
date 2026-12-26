namespace Aethra.Modules.Mcp.Security;

/// <summary>
/// Qué prueba la respuesta exitosa de una tool que muta. Viaja en el campo <c>evidence</c> y en la
/// descripción de la tool, para que un agente no confunda "el comando se aceptó" con "así quedó".
/// </summary>
internal static class McpEvidence
{
    public const string Receipt = "command_receipt";
    public const string CommandResult = "command_result";
    public const string Persisted = "persisted_state";

    public const string DescribeReceipt =
        " [evidence=command_receipt: el comando terminó sin error; no prueba el estado final, compruébalo con una tool de lectura.]";

    public const string DescribeCommandResult =
        " [evidence=command_result: valores que devolvió el comando, sin relectura posterior.]";

    public const string DescribePersisted =
        " [evidence=persisted_state: valores releídos tras escribir. Si la relectura falla responde command_receipt con state_confirmed=false.]";
}
