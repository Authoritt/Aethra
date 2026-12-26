using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Aethra.Api.Tests;

/// <summary>
/// Intérprete mínimo de los bloques <c>```bash</c> de una guía (#15): lo justo de sh, <c>curl</c> y
/// <c>jq</c> para ejecutar sus comandos contra un <see cref="HttpClient"/>. No depende de tener bash
/// en la máquina de pruebas.
///
/// <para>
/// Lanza ante cualquier comando, opción o variable que no reconoce. Un intérprete que se saltara lo
/// que no entiende dejaría en verde justo el comando que nadie ha comprobado.
/// </para>
/// </summary>
internal sealed partial class GuideShell(HttpClient http, IDictionary<string, string> variables)
{
    private readonly Dictionary<string, string> _cookieFiles = new(StringComparer.Ordinal);

    public List<Execution> Executions { get; } = [];

    /// <summary>Comandos que la guía pide ejecutar a mano (docker) y esta prueba no cubre.</summary>
    public List<string> Skipped { get; } = [];

    public sealed record Execution(string Method, string Url, string? Host, int Status, string Body);

    public static IEnumerable<string> BashBlocks(string markdown)
        => BashBlock().Matches(markdown.ReplaceLineEndings("\n")).Select(m => m.Groups[1].Value);

    public async Task RunAsync(string block)
    {
        foreach (var statement in Split(block, '\n'))
        {
            await RunStatementAsync(statement);
        }
    }

    private async Task RunStatementAsync(string statement)
    {
        if (Capture().Match(statement) is { Success: true } capture)
        {
            variables[capture.Groups[1].Value] = (await RunPipelineAsync(capture.Groups[2].Value)).TrimEnd('\n');
            return;
        }
        if (Assignment().Match(statement) is { Success: true } assignment)
        {
            variables[assignment.Groups[1].Value] = Words(assignment.Groups[2].Value).Single();
            return;
        }
        switch (Words(statement.Split('\n')[0], expand: false)[0])
        {
            case "read":
                var name = Words(statement)[^1];
                if (!variables.ContainsKey(name))
                {
                    throw new InvalidOperationException($"La guía pide '{name}' por teclado y la prueba no lo define.");
                }
                break;
            case "umask":
                break;
            case "docker":
                Skipped.Add(statement);
                break;
            default:
                await RunPipelineAsync(statement);
                break;
        }
    }

    private async Task<string> RunPipelineAsync(string pipeline)
    {
        var output = string.Empty;
        foreach (var command in Split(pipeline, '|'))
        {
            var words = Words(command);
            output = words[0] switch
            {
                "curl" => await CurlAsync(words.Skip(1).ToList()),
                "jq" => Jq(words.Skip(1).ToList(), output),
                _ => throw new NotSupportedException($"Comando sin comprobar en la guía: {command}"),
            };
        }
        return output;
    }

    private async Task<string> CurlAsync(List<string> args)
    {
        string? url = null, method = null, body = null, saveCookies = null, sendCookies = null;
        var headers = new List<(string Name, string Value)>();
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "-sS" or "-fsS": break;
                case "--max-time": i++; break;
                case "-X": method = args[++i]; break;
                case "-d": body = args[++i]; break;
                case "-c": saveCookies = args[++i]; break;
                case "-b": sendCookies = args[++i]; break;
                case "-H":
                    var header = args[++i].Split(':', 2);
                    headers.Add((header[0].Trim(), header[1].Trim()));
                    break;
                case var other when !other.StartsWith('-') && url is null: url = other; break;
                default: throw new NotSupportedException($"Opción de curl sin comprobar: {args[i]}");
            }
        }

        var host = headers.FirstOrDefault(h => h.Name.Equals("Host", StringComparison.OrdinalIgnoreCase)).Value;
        // Con Host se pide una APLICACIÓN a través del proxy. La guía avisa de que un cambio de dominio
        // tarda unos segundos en llegar a las rutas, así que se reintenta como haría quien la sigue.
        var deadline = DateTime.UtcNow + (host is null ? TimeSpan.Zero : TimeSpan.FromSeconds(30));
        while (true)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method ?? (body is null ? "GET" : "POST")), url);
            if (body is not null)
            {
                // Como curl: sin cabecera explícita, -d viaja como formulario y la API lo rechaza.
                request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-www-form-urlencoded");
            }
            foreach (var (name, value) in headers)
            {
                if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                {
                    request.Content!.Headers.ContentType = MediaTypeHeaderValue.Parse(value);
                }
                else
                {
                    request.Headers.TryAddWithoutValidation(name, value);
                }
            }
            if (sendCookies is not null)
            {
                request.Headers.TryAddWithoutValidation("Cookie", _cookieFiles[sendCookies]);
            }

            using var response = await http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode && DateTime.UtcNow < deadline)
            {
                await Task.Delay(500);
                continue;
            }
            if (saveCookies is not null && response.Headers.TryGetValues("Set-Cookie", out var cookies))
            {
                _cookieFiles[saveCookies] = string.Join("; ", cookies.Select(c => c.Split(';')[0]));
            }
            Executions.Add(new Execution(request.Method.Method, url!, host, (int)response.StatusCode, text));
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(
                    $"La guía da un comando que falla: {request.Method} {url} → {(int)response.StatusCode} {text}");
            }
            return text;
        }
    }

    /// <summary>Solo las dos formas que usa la guía: <c>.campo</c> y <c>.[] | select(.a == "b") | .campo</c>.</summary>
    private static string Jq(List<string> args, string input)
    {
        if (args is [.., "<<<", var literal])
        {
            input = literal;
            args = args[..^2];
        }
        if (args is not ["-r", var filter])
        {
            throw new NotSupportedException($"jq sin comprobar: {string.Join(' ', args)}");
        }

        using var json = JsonDocument.Parse(input);
        var element = json.RootElement;
        if (SelectFilter().Match(filter) is { Success: true } select)
        {
            element = element.EnumerateArray()
                .Single(e => e.GetProperty(select.Groups[1].Value).GetString() == select.Groups[2].Value);
            filter = select.Groups[3].Value;
        }
        if (!FieldFilter().IsMatch(filter))
        {
            throw new NotSupportedException($"Filtro de jq sin comprobar: {filter}");
        }
        // jq imprimiría "null" y la guía seguiría con un identificador inservible: aquí se detiene.
        return element.TryGetProperty(filter[1..], out var value) && value.GetString() is { Length: > 0 } found
            ? found
            : throw new InvalidOperationException($"La respuesta no trae '{filter}': {input}");
    }

    /// <summary>Parte por <paramref name="separator"/> fuera de comillas, de <c>$(…)</c> y de líneas continuadas.</summary>
    private static List<string> Split(string text, char separator)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        var depth = 0;
        char? quote = null;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\\' && quote != '\'' && i + 1 < text.Length)
            {
                // Línea continuada: se une. Cualquier otro escape se conserva para Words.
                current.Append(text[i + 1] == '\n' ? " " : text.Substring(i, 2));
                i++;
                continue;
            }
            if (quote is not null)
            {
                quote = c == quote ? null : quote;
            }
            else if (c is '\'' or '"')
            {
                quote = c;
            }
            else if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth--;
            }
            else if (c == separator && depth == 0)
            {
                parts.Add(current.ToString().Trim());
                current.Clear();
                continue;
            }
            current.Append(c);
        }
        if (quote is not null || depth != 0)
        {
            throw new FormatException($"Comillas o paréntesis sin cerrar en la guía: {text}");
        }
        parts.Add(current.ToString().Trim());
        return parts.Where(p => p.Length > 0).ToList();
    }

    /// <summary>Separa en palabras y expande variables con las reglas de comillas de sh.</summary>
    private List<string> Words(string command, bool expand = true)
    {
        var words = new List<string>();
        StringBuilder? word = null;
        char? quote = null;
        for (var i = 0; i < command.Length; i++)
        {
            var c = command[i];
            if (quote == c)
            {
                quote = null;
            }
            else if (quote is null && c is '\'' or '"' && quote is null)
            {
                quote = c;
                word ??= new StringBuilder();
            }
            else if (quote is null && char.IsWhiteSpace(c))
            {
                if (word is not null)
                {
                    words.Add(word.ToString());
                    word = null;
                }
            }
            else if (expand && c == '$' && quote != '\'')
            {
                var name = VariableName().Match(command, i + 1);
                if (!name.Success)
                {
                    throw new NotSupportedException($"Expansión sin comprobar en: {command}");
                }
                (word ??= new StringBuilder()).Append(variables.TryGetValue(name.Value, out var value)
                    ? value
                    : throw new InvalidOperationException($"La guía usa ${name.Value} sin haberla definido antes."));
                i += name.Length;
            }
            else
            {
                (word ??= new StringBuilder()).Append(c);
            }
        }
        if (word is not null)
        {
            words.Add(word.ToString());
        }
        return words;
    }

    [GeneratedRegex(@"^```bash\n(.*?)^```", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex BashBlock();

    [GeneratedRegex(@"^(\w+)=\$\((.*)\)$", RegexOptions.Singleline)]
    private static partial Regex Capture();

    [GeneratedRegex(@"^(\w+)=(.+)$", RegexOptions.Singleline)]
    private static partial Regex Assignment();

    [GeneratedRegex(@"\G[A-Z][A-Z0-9_]*")]
    private static partial Regex VariableName();

    [GeneratedRegex(@"^\.\[\] \| select\(\.(\w+) == ""([^""]+)""\) \| (\.\w+)$")]
    private static partial Regex SelectFilter();

    [GeneratedRegex(@"^\.\w+$")]
    private static partial Regex FieldFilter();
}
