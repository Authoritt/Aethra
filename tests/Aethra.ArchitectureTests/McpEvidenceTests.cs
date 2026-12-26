using FluentAssertions;
using Xunit;

namespace Aethra.ArchitectureTests;

/// <summary>
/// Una tool MCP que muta no puede presentar lo que el llamante pidió, ni un literal, como si fuera el
/// estado resultante (issue #27).
///
/// <para>
/// <b>Lo que NO prueba:</b> que la Query de relectura lea el objeto correcto, ni que un acuse
/// (<c>deleted = true</c>) sea cierto; solo que el valor sale de la relectura o del comando y que la
/// respuesta lo dice. El comportamiento lo cubre <c>McpPersistedStateTests</c>.
/// </para>
/// </summary>
public sealed class McpEvidenceTests
{
    private const string PorQueObjetivo = "identifica el objeto al que se dirigió la acción, no su estado";
    private const string PorQueEncolado = "la línea solo se alcanza después de publicar el evento: el acuse ES la evidencia";

    /// <summary>Campos que no salen de un comando ni de una relectura, con el motivo por el que son honestos.</summary>
    private static readonly Dictionary<string, string> Exenciones = new(StringComparer.Ordinal)
    {
        ["aethra_delete_env_var.scope_type"] = PorQueObjetivo,
        ["aethra_delete_env_var.key"] = PorQueObjetivo,
        ["aethra_delete_secret.scope_type"] = PorQueObjetivo,
        ["aethra_delete_secret.key"] = PorQueObjetivo,
        ["aethra_set_env_vars.scope"] = PorQueObjetivo,
        ["aethra_deploy_instance_native.serviceName"] = PorQueObjetivo,
        ["aethra_remove_tunnel_hostname.hostname"] = PorQueObjetivo,
        ["aethra_ensure_tunnel_hostname.hostname"] = PorQueObjetivo,
        ["aethra_deploy_instance_native.status"] = PorQueEncolado,
        ["aethra_deploy_tunnel_connector.status"] = PorQueEncolado,
        ["aethra_deploy_app_environment.status"] = PorQueEncolado,
        ["aethra_remove_tunnel_hostname.status"] = "el comando relee el túnel y falla si la regla sigue ahí",
        ["aethra_delete_tunnel.tunnel"] = "acuse del borrado: el comando falla si no había túnel",
        ["aethra_ensure_tunnel_hostname.ingress"] = "dice 'accepted', no que la regla exista; remite a aethra_get_tunnel",
        ["aethra_ensure_tunnel_hostname.dns"] = "cada valor se asigna después de que su comando DNS termine bien",
        ["aethra_ensure_tunnel_hostname.target"] = "CNAME calculado por el servidor, no un argumento del llamante",
        ["aethra_promote_tunnel_remote.source"] = "nombra de dónde leyó el comando las reglas, no un estado",
        ["aethra_get_install_script.data"] = "la Query rota el token y devuelve el script: hace de comando",
        ["aethra_delete_service.deregistered"] = "acuse de la baja, junto al record_status releído",
        ["aethra_delete_service.container_untouched"] = "propiedad fija de la operación: nunca toca el contenedor",
    };

    [Fact]
    public void Toda_tool_que_muta_declara_que_prueba_su_respuesta()
    {
        var analizador = new McpEvidenceAnalyzer(Exenciones);
        foreach (var archivo in Directory.GetFiles(DirectorioDeTools(), "*.cs"))
        {
            analizador.Analizar(File.ReadAllText(archivo));
        }

        analizador.Mutantes.Should().BeGreaterThan(0, "sin tools detectadas el test pasaría vacío");
        analizador.Violaciones.Should().BeEmpty(
            "el estado que devuelve una mutación sale de una relectura o del comando:\n"
            + string.Join("\n", analizador.Violaciones) + "\n");
        Exenciones.Keys.Except(analizador.ExencionesUsadas).Should().BeEmpty("una exención sin uso esconde el próximo fallo");
    }

    [Fact]
    public void Solo_la_relectura_compartida_puede_declarar_estado_persistido()
    {
        Directory.GetFiles(DirectorioDeTools(), "*.cs")
            .Where(f => File.ReadAllText(f).Contains("McpResponses.Persisted(", StringComparison.Ordinal))
            .Select(Path.GetFileName)
            .Should().Equal("McpWriteBack.cs");
    }

    [Theory]
    [InlineData("Receipt", "return McpResponses.Receipt(new { thing_id = thingId, deleted = true });")]
    [InlineData("CommandResult", "return r.IsSuccess ? McpResponses.CommandResult(r.Value) : McpResponses.FromError(r.Error);")]
    [InlineData("CommandResult", "var v = r.Value; return McpResponses.CommandResult(new { thing_id = thingId, name = v.Name });")]
    [InlineData("CommandResult", "return McpResponses.CommandResult(Vista(r.Value));")]
    [InlineData("Persisted", Relee + "x => new { name = x.Name, state_confirmed = true }, (\"thing_id\", thingId), ct).ConfigureAwait(false);")]
    public void Acepta_las_formas_honestas(string evidencia, string cuerpo)
        => Violaciones(evidencia, cuerpo).Should().BeEmpty();

    [Theory]
    // El caso original del issue: el argumento del llamante devuelto como resultado.
    [InlineData("Receipt", "return McpResponses.Receipt(new { thing_id = thingId, enabled });", ".enabled")]
    [InlineData("Receipt", "return McpResponses.Receipt(new { thing_id = thingId, status = \"Stopped\" });", ".status")]
    [InlineData("Receipt", "return McpResponses.Receipt(new { thing_id = thingId, updated = true });", ".updated")]
    [InlineData("Receipt", "return McpResponses.Receipt(r.Value);", ".data")]
    [InlineData("CommandResult", "return McpResponses.CommandResult(new { name });", ".name")]
    [InlineData("CommandResult", "return McpResponses.CommandResult(new { enabled = r.IsSuccess });", ".enabled")]
    [InlineData("CommandResult", "return McpResponses.CommandResult(VistaConLiteral(r.Value));", ".status")]
    [InlineData("CommandResult", "var q = await mediator.Send(new GetThingQuery(thingId), ct); return McpResponses.CommandResult(q.Value);", ".data")]
    [InlineData("Persisted", Relee + "x => new { enabled, name = x.Name, state_confirmed = true }, (\"thing_id\", thingId), ct);", ".enabled")]
    [InlineData("Persisted", Relee + "x => new { thing_id = thingId, state_confirmed = true }, (\"thing_id\", thingId), ct);", "nada de lo releído")]
    [InlineData("Persisted", Relee + "x => new { name = x.Name }, (\"thing_id\", thingId), ct);", "state_confirmed")]
    [InlineData("Persisted", Relee + "x => new { name = x.Name, state_confirmed = true }, m => new { name, state_confirmed = false }, ct);", ".name")]
    [InlineData("Persisted", Relee + "x => new { name = x.Name, state_confirmed = true }, m => new { written = true }, ct);", "no lo dice")]
    [InlineData("Persisted", "return await McpWriteBack.ConfirmarAsync(c => Task.FromResult(r), x => new { name = x.Name, state_confirmed = true }, (\"thing_id\", thingId), ct);", "ninguna Query")]
    [InlineData("", "return McpResponses.Ok(new { thing_id = thingId });", "'McpResponses.Ok'")]
    [InlineData("", "return McpResponses.Persisted(new { name });", "'McpResponses.Persisted'")]
    [InlineData("", "return new { ok = true, enabled };", "no analizable")]
    [InlineData("", "var salida = McpResponses.FromError(r.Error); return salida;", "no analizable")]
    // La descripción promete algo distinto de lo que devuelve.
    [InlineData("Persisted", "return McpResponses.Receipt(new { thing_id = thingId, deleted = true });", "no coinciden")]
    [InlineData("", "return McpResponses.Receipt(new { thing_id = thingId, deleted = true });", "no coinciden")]
    public void Acusa_las_formas_que_no_prueban_lo_que_dicen(string evidencia, string cuerpo, string esperado)
        => Violaciones(evidencia, cuerpo).Should().Contain(v => v.Contains(esperado, StringComparison.Ordinal));

    [Fact]
    public void Marcarse_de_solo_lectura_no_evita_la_valla()
        => Violaciones("", "return McpResponses.Ok(r.Value);", soloLectura: true)
            .Should().ContainSingle().Which.Should().Contain("ReadOnly");

    private const string Relee = "return await McpWriteBack.ConfirmarAsync(c => mediator.Send(new GetThingQuery(thingId), c), ";

    private static List<string> Violaciones(string evidencia, string cuerpo, bool soloLectura = false)
    {
        var descripcion = evidencia.Length == 0 ? "\"x\"" : "\"x\" + McpEvidence.Describe" + evidencia;
        var analizador = new McpEvidenceAnalyzer(new Dictionary<string, string>());
        analizador.Analizar($$"""
            public sealed class Falsas(IMediator mediator)
            {
                [McpServerTool(Name = "aethra_falsa", ReadOnly = {{(soloLectura ? "true" : "false")}})]
                [Description({{descripcion}})]
                public async Task<object> Falsa(string thingId, string name, bool enabled, CancellationToken ct)
                {
                    var r = await mediator.Send(new SetThingCommand(thingId, name, enabled), ct);
                    {{cuerpo}}
                }

                private static object Vista(Thing t) => new { name = t.Name };
                private static object VistaConLiteral(Thing t) => new { name = t.Name, status = "Running" };
            }
            """);
        return analizador.Violaciones;
    }

    private static string DirectorioDeTools()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Aethra.slnx")))
        {
            dir = dir.Parent;
        }
        return Path.Combine(
            dir?.FullName ?? throw new InvalidOperationException("No se encontró Aethra.slnx subiendo desde " + AppContext.BaseDirectory),
            "src", "Aethra.Modules.Mcp", "Tools");
    }
}
