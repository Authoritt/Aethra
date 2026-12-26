namespace Aethra.Modules.Mcp.Security;

/// <summary>
/// Scope que exige una tool MCP. <see cref="ScopeEnforcingTool"/> lo comprueba ANTES de ejecutar
/// el cuerpo, y una tool sin este atributo impide que el proceso arranque.
///
/// <para>
/// Misma semántica que <c>[Authorize]</c>: dentro de un atributo basta con UNO de los scopes;
/// si hay varios atributos, se exigen TODOS.
/// </para>
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true, Inherited = false)]
internal sealed class RequiresScopeAttribute(params string[] anyOf) : Attribute
{
    public IReadOnlyList<string> AnyOf { get; } = anyOf;

    /// <summary>
    /// Scopes que el cuerpo consulta además, sin ser requisito de entrada: secciones que se omiten
    /// si faltan. Es una declaración: no la aplica el decorador, la aplica el cuerpo.
    /// </summary>
    public string[] AlsoChecks { get; init; } = [];
}
