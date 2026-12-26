using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Aethra.ArchitectureTests;

/// <summary>
/// Lee el fuente de las tools MCP que mutan y comprueba que cada respuesta exitosa declara qué prueba,
/// y que sus campos salen de donde dice. Acusa por defecto: lo que no sabe analizar es una violación.
/// Lo usan la valla sobre el repo y los casos sintéticos, para que se pruebe el mismo código que vigila.
/// </summary>
internal sealed class McpEvidenceAnalyzer(IReadOnlyDictionary<string, string> exenciones)
{
    /// <summary>Acciones que un acuse puede nombrar: "hice esto", no "el objeto está así".</summary>
    private static readonly HashSet<string> Acuses = new(StringComparer.Ordinal)
    {
        "deleted", "deregistered", "restored", "revoked", "rotated", "sessions_revoked", "written",
    };

    private static readonly HashSet<string> SinExito = new(StringComparer.Ordinal)
    {
        "Failure", "FromError", "InsufficientScope", "NotImplemented", "DryRun",
    };

    public int Mutantes { get; private set; }
    public List<string> Violaciones { get; } = [];
    public HashSet<string> ExencionesUsadas { get; } = new(StringComparer.Ordinal);

    public void Analizar(string fuente)
    {
        var raiz = CSharpSyntaxTree.ParseText(fuente).GetCompilationUnitRoot();
        foreach (var metodo in raiz.DescendantNodes().OfType<MethodDeclarationSyntax>())
        {
            var atributo = Atributo(metodo, "McpServerTool");
            if (atributo is null)
            {
                continue;
            }
            var tool = ArgumentoDe(atributo, "Name") is LiteralExpressionSyntax l ? l.Token.ValueText : metodo.Identifier.Text;
            if (ArgumentoDe(atributo, "ReadOnly")?.IsKind(SyntaxKind.TrueLiteralExpression) == true)
            {
                // Marcarse de solo lectura no puede ser la forma de escapar de la valla.
                if (metodo.DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
                    .Any(n => n.Type.ToString().EndsWith("Command", StringComparison.Ordinal)))
                {
                    Violaciones.Add($"{tool}: declara ReadOnly = true pero crea un Command");
                }
                continue;
            }
            Mutantes++;
            AnalizarTool(tool, metodo);
        }
    }

    private void AnalizarTool(string tool, MethodDeclarationSyntax metodo)
    {
        var formas = new HashSet<string>(StringComparer.Ordinal);
        var datos = DatosDelComando(metodo);

        foreach (var hoja in Retornos(metodo).SelectMany(Hojas))
        {
            if (hoja is not InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax acceso } llamada)
            {
                Violaciones.Add($"{tool}: retorno no analizable '{Corto(hoja)}'");
                continue;
            }
            var destino = $"{acceso.Expression}.{acceso.Name.Identifier.Text}";
            var argumentos = llamada.ArgumentList.Arguments;
            switch (destino)
            {
                case "McpResponses.Receipt":
                    formas.Add("Receipt");
                    AnalizarCampos(tool, Argumento(argumentos, "data", 0), (n, v) =>
                        EsObjetivo(v) || EsAcuse(n, v));
                    break;
                case "McpResponses.CommandResult":
                    formas.Add("CommandResult");
                    AnalizarDerivado(tool, Argumento(argumentos, "data", 0), metodo, datos);
                    break;
                case "McpWriteBack.ConfirmarAsync":
                    formas.Add("Persisted");
                    AnalizarRelectura(tool, argumentos, metodo);
                    break;
                default:
                    if (acceso.Expression.ToString() != "McpResponses" || !SinExito.Contains(acceso.Name.Identifier.Text))
                    {
                        Violaciones.Add($"{tool}: '{destino}' no declara qué prueba la respuesta");
                    }
                    break;
            }
        }

        var descripcion = Atributo(metodo, "Description")?.ToString() ?? "";
        foreach (var forma in new[] { "Receipt", "CommandResult", "Persisted" })
        {
            if (descripcion.Contains("McpEvidence.Describe" + forma, StringComparison.Ordinal) != formas.Contains(forma))
            {
                Violaciones.Add($"{tool}: la descripción y la respuesta no coinciden en la evidencia {forma}");
            }
        }
    }

    /// <summary>CommandResult: todo sale del <c>.Value</c> de un comando.</summary>
    private void AnalizarDerivado(
        string tool, ExpressionSyntax? dato, MethodDeclarationSyntax metodo, Origen origen)
    {
        if (dato is AnonymousObjectCreationExpressionSyntax)
        {
            AnalizarCampos(tool, dato, (_, v) => EsObjetivo(v) || EsNulo(v) || origen.Alcanza(v));
            return;
        }
        if (dato is null || !origen.Alcanza(dato))
        {
            AcusarSalvoExencion(tool, "data", dato);
            return;
        }
        if (AyudanteDe(dato, metodo) is { } ayudante)
        {
            AnalizarAyudante(tool, (InvocationExpressionSyntax)dato, ayudante, origen);
        }
    }

    private void AnalizarRelectura(
        string tool, SeparatedSyntaxList<ArgumentSyntax> argumentos, MethodDeclarationSyntax metodo)
    {
        var releer = Argumento(argumentos, "releer", 0);
        if (releer is null || !releer.DescendantNodes().OfType<InvocationExpressionSyntax>().Any(EsEnvioDeConsulta))
        {
            Violaciones.Add($"{tool}: la relectura no envía ninguna Query");
        }

        if (Argumento(argumentos, "proyectar", 1) is not SimpleLambdaExpressionSyntax { ExpressionBody: { } cuerpo } lambda)
        {
            Violaciones.Add($"{tool}: proyección no analizable");
            return;
        }
        var origen = new Origen([], [lambda.Parameter.Identifier.Text]);
        if (cuerpo is AnonymousObjectCreationExpressionSyntax)
        {
            AnalizarProyeccion(tool, cuerpo, origen);
        }
        else if (origen.Alcanza(cuerpo) && AyudanteDe(cuerpo, metodo) is { } ayudante)
        {
            AnalizarAyudante(tool, (InvocationExpressionSyntax)cuerpo, ayudante, origen);
        }
        else
        {
            Violaciones.Add($"{tool}: proyección no analizable");
        }

        switch (Argumento(argumentos, "sinConfirmar", 2) ?? Argumento(argumentos, "objeto", 2))
        {
            case TupleExpressionSyntax { Arguments.Count: 2 } tupla when EsObjetivo(tupla.Arguments[1].Expression):
                break;
            case SimpleLambdaExpressionSyntax { ExpressionBody: AnonymousObjectCreationExpressionSyntax sinConfirmar } l:
                var motivo = l.Parameter.Identifier.Text;
                AnalizarCampos(tool, sinConfirmar, (n, v) =>
                    EsObjetivo(v) || EsAcuse(n, v) || v.ToString() == motivo
                    || (n == "state_confirmed" && v.IsKind(SyntaxKind.FalseLiteralExpression)));
                if (!sinConfirmar.Initializers.Any(i => Nombre(i) == "state_confirmed"))
                {
                    Violaciones.Add($"{tool}: el caso sin confirmar no lo dice (state_confirmed)");
                }
                break;
            default:
                Violaciones.Add($"{tool}: caso sin confirmar no analizable");
                break;
        }
    }

    private void AnalizarProyeccion(string tool, ExpressionSyntax cuerpo, Origen origen)
    {
        AnalizarCampos(tool, cuerpo, (n, v) =>
            EsObjetivo(v) || origen.Alcanza(v)
            || (n == "state_confirmed" && v.IsKind(SyntaxKind.TrueLiteralExpression)));
        var campos = ((AnonymousObjectCreationExpressionSyntax)cuerpo).Initializers;
        if (!campos.Any(c => origen.Alcanza(c.Expression)))
        {
            Violaciones.Add($"{tool}: la proyección no usa nada de lo releído");
        }
        if (!campos.Any(c => Nombre(c) == "state_confirmed"))
        {
            Violaciones.Add($"{tool}: la relectura no dice state_confirmed");
        }
    }

    /// <summary>Método privado de la misma clase que arma el objeto: se mira por dentro.</summary>
    private void AnalizarAyudante(
        string tool, InvocationExpressionSyntax llamada, MethodDeclarationSyntax ayudante, Origen origenDelLlamante)
    {
        var alcanzados = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < llamada.ArgumentList.Arguments.Count; i++)
        {
            if (origenDelLlamante.Alcanza(llamada.ArgumentList.Arguments[i].Expression))
            {
                alcanzados.Add(ayudante.ParameterList.Parameters[i].Identifier.Text);
            }
        }
        var origen = Propagar(ayudante, new Origen([], alcanzados));
        var esRelectura = origenDelLlamante.Resultados.Count == 0;
        foreach (var hoja in Retornos(ayudante).SelectMany(Hojas))
        {
            if (hoja is not AnonymousObjectCreationExpressionSyntax)
            {
                Violaciones.Add($"{tool}: {ayudante.Identifier.Text} devuelve algo no analizable");
            }
            else if (esRelectura)
            {
                AnalizarProyeccion(tool, hoja, origen);
            }
            else
            {
                AnalizarCampos(tool, hoja, (_, v) => EsObjetivo(v) || origen.Alcanza(v));
            }
        }
    }

    private void AnalizarCampos(
        string tool, ExpressionSyntax? dato, Func<string, ExpressionSyntax, bool> vale)
    {
        if (dato is not AnonymousObjectCreationExpressionSyntax objeto)
        {
            AcusarSalvoExencion(tool, "data", dato);
            return;
        }
        foreach (var campo in objeto.Initializers)
        {
            var nombre = Nombre(campo);
            // "note" es prosa para el agente, no un dato.
            if (nombre != "note" && !vale(nombre, campo.Expression))
            {
                AcusarSalvoExencion(tool, nombre, campo.Expression);
            }
        }
    }

    private void AcusarSalvoExencion(string tool, string campo, ExpressionSyntax? valor)
    {
        var clave = $"{tool}.{campo}";
        if (exenciones.ContainsKey(clave))
        {
            ExencionesUsadas.Add(clave);
            return;
        }
        Violaciones.Add($"{clave} = '{(valor is null ? "?" : Corto(valor))}' no sale de donde dice la evidencia");
    }

    // ------------------------------------------------------------------ De dónde sale un valor

    /// <summary>
    /// <c>Resultados</c>: variables con el Result de un comando (cuenta su <c>.Value</c>, no su
    /// <c>IsSuccess</c>). <c>Valores</c>: variables que ya son el dato.
    /// </summary>
    private sealed record Origen(HashSet<string> Resultados, HashSet<string> Valores)
    {
        public bool Alcanza(ExpressionSyntax expresion) => expresion.DescendantNodesAndSelf().Any(n => n switch
        {
            MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax r } m =>
                m.Name.Identifier.Text == "Value" && Resultados.Contains(r.Identifier.Text),
            IdentifierNameSyntax id => Valores.Contains(id.Identifier.Text) && !EsNombreDeMiembro(id),
            _ => false,
        });

        private static bool EsNombreDeMiembro(IdentifierNameSyntax id)
            => (id.Parent is MemberAccessExpressionSyntax m && m.Name == id) || id.Parent is NameEqualsSyntax or NameColonSyntax;
    }

    private static Origen DatosDelComando(MethodDeclarationSyntax metodo)
    {
        var resultados = metodo.DescendantNodes().OfType<VariableDeclaratorSyntax>()
            .Where(v => v.Initializer?.Value.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()
                .Any(i => EsEnvio(i) && !EsEnvioDeConsulta(i)) == true)
            .Select(v => v.Identifier.Text);
        return Propagar(metodo, new Origen(new(resultados, StringComparer.Ordinal), new(StringComparer.Ordinal)));
    }

    private static Origen Propagar(MethodDeclarationSyntax metodo, Origen origen)
    {
        int antes;
        do
        {
            antes = origen.Valores.Count;
            foreach (var v in metodo.DescendantNodes().OfType<VariableDeclaratorSyntax>())
            {
                if (v.Initializer is { } i && !origen.Resultados.Contains(v.Identifier.Text) && origen.Alcanza(i.Value))
                {
                    origen.Valores.Add(v.Identifier.Text);
                }
            }
            foreach (var i in metodo.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (i.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "Add", Expression: IdentifierNameSyntax lista }
                    && i.ArgumentList.Arguments.Any(a => origen.Alcanza(a.Expression)))
                {
                    origen.Valores.Add(lista.Identifier.Text);
                }
            }
        }
        while (origen.Valores.Count != antes);
        return origen;
    }

    private static bool EsEnvio(InvocationExpressionSyntax i)
        => i.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "Send", Expression: IdentifierNameSyntax { Identifier.Text: "mediator" } };

    private static bool EsEnvioDeConsulta(InvocationExpressionSyntax i)
        => EsEnvio(i)
            && i.ArgumentList.Arguments[0].Expression is ObjectCreationExpressionSyntax c
            && c.Type.ToString().EndsWith("Query", StringComparison.Ordinal);

    // ------------------------------------------------------------------ Sintaxis

    /// <summary>Una variable <c>*Id</c> identifica el objeto al que se dirigió la tool; no describe su estado.</summary>
    private static bool EsObjetivo(ExpressionSyntax v)
        => v is IdentifierNameSyntax id && id.Identifier.Text.EndsWith("Id", StringComparison.Ordinal);

    private static bool EsAcuse(string nombre, ExpressionSyntax v)
        => v.IsKind(SyntaxKind.TrueLiteralExpression) && Acuses.Contains(nombre);

    private static bool EsNulo(ExpressionSyntax v)
        => v.IsKind(SyntaxKind.NullLiteralExpression)
            || (v is CastExpressionSyntax c && c.Expression.IsKind(SyntaxKind.NullLiteralExpression));

    private static string Nombre(AnonymousObjectMemberDeclaratorSyntax campo) => campo.NameEquals?.Name.Identifier.Text
        ?? (campo.Expression as MemberAccessExpressionSyntax)?.Name.Identifier.Text
        ?? campo.Expression.ToString();

    private static MethodDeclarationSyntax? AyudanteDe(ExpressionSyntax e, MethodDeclarationSyntax metodo)
        => e is InvocationExpressionSyntax { Expression: IdentifierNameSyntax nombre }
            ? (metodo.Parent as TypeDeclarationSyntax)?.Members.OfType<MethodDeclarationSyntax>()
                .SingleOrDefault(m => m.Identifier.Text == nombre.Identifier.Text)
            : null;

    private static IEnumerable<ExpressionSyntax> Retornos(MethodDeclarationSyntax metodo)
        => metodo.ExpressionBody is { } flecha
            ? [flecha.Expression]
            : metodo.Body!
                .DescendantNodes(n => n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
                .OfType<ReturnStatementSyntax>()
                .Select(r => r.Expression!);

    /// <summary>Quita await/ConfigureAwait/paréntesis y abre las ramas de una expresión condicional.</summary>
    private static IEnumerable<ExpressionSyntax> Hojas(ExpressionSyntax e) => e switch
    {
        ParenthesizedExpressionSyntax p => Hojas(p.Expression),
        AwaitExpressionSyntax a => Hojas(a.Expression),
        ConditionalExpressionSyntax c => Hojas(c.WhenTrue).Concat(Hojas(c.WhenFalse)),
        InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.Text: "ConfigureAwait" } m } => Hojas(m.Expression),
        _ => [e],
    };

    private static ExpressionSyntax? Argumento(SeparatedSyntaxList<ArgumentSyntax> argumentos, string nombre, int posicion)
        => argumentos.FirstOrDefault(a => a.NameColon?.Name.Identifier.Text == nombre)?.Expression
            ?? (posicion < argumentos.Count && argumentos[posicion].NameColon is null ? argumentos[posicion].Expression : null);

    private static AttributeSyntax? Atributo(MethodDeclarationSyntax metodo, string nombre)
        => metodo.AttributeLists.SelectMany(l => l.Attributes).FirstOrDefault(a => a.Name.ToString() == nombre);

    private static ExpressionSyntax? ArgumentoDe(AttributeSyntax atributo, string nombre)
        => atributo.ArgumentList?.Arguments.FirstOrDefault(a => a.NameEquals?.Name.Identifier.Text == nombre)?.Expression;

    private static string Corto(SyntaxNode n)
    {
        var texto = string.Join(' ', n.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return texto.Length <= 80 ? texto : texto[..80] + "…";
    }
}
