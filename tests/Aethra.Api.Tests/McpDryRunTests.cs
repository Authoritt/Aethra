using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Aethra.Modules.Monitoring.UseCases.Commands;
using Aethra.Modules.Vms.UseCases.Vms.Commands;
using Aethra.Modules.Vms.UseCases.Vms.Queries;
using Aethra.Shared.Contracts.Projects;
using Aethra.Shared.Infrastructure.Cqrs;
using Aethra.Shared.Kernel.Errors;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Aethra.Api.Tests;

/// <summary>
/// #7 — pedir una simulación nunca ejecuta. Las pruebas recorren las tools que publica el servidor,
/// así que una tool nueva entra sola: sin <c>dryRun</c> ni excepción declarada, esto falla.
/// </summary>
public sealed partial class McpDryRunTests(McpDryRunFactory factory) : IClassFixture<McpDryRunFactory>
{
    private const string Secret = "SECRET-DO-NOT-ECHO";

    [Fact]
    public async Task Every_mutating_tool_offers_dryRun_or_says_why_not()
    {
        using var session = await factory.OpenSessionAsync("*");
        var broken = new List<string>();
        var mutating = await MutatingToolsAsync(session);
        mutating.Count.Should().BeGreaterThan(70);

        foreach (var tool in mutating)
        {
            var exempt = tool.GetProperty("description").GetString()!.Contains("[Sin dryRun: ", StringComparison.Ordinal);
            if (exempt == HasDryRun(tool))
            {
                broken.Add($"{Name(tool)} (dryRun={HasDryRun(tool)}, excepción={exempt})");
            }
        }

        broken.Should().BeEmpty(string.Join("\n", broken));
    }

    [Fact]
    public async Task Dry_run_returns_a_plan_without_side_effects_or_secrets()
    {
        using var session = await factory.OpenSessionAsync("*");
        var broken = new List<string>();

        foreach (var tool in (await MutatingToolsAsync(session)).Where(HasDryRun))
        {
            factory.Effects.Clear();

            var response = await session.CallAsync(Name(tool), Arguments(tool));

            // Exigir el plan evita aprobar en vacío: un argumento inválido tampoco tendría efectos.
            var planned = response.ValueKind == JsonValueKind.Object
                && (response.TryGetProperty("dry_run", out var dry)
                    ? dry.GetBoolean()
                    : response.GetProperty("error").GetProperty("code").GetString() == "not_implemented");
            if (!planned || !factory.Effects.IsEmpty || response.GetRawText().Contains(Secret, StringComparison.Ordinal))
            {
                broken.Add($"{Name(tool)}: efectos [{string.Join(", ", factory.Effects)}] {response.GetRawText()}");
            }
        }

        broken.Should().BeEmpty(string.Join("\n", broken));
    }

    [Theory]
    [InlineData("aethra_delete_monitor", "dry_run", "dry_run_misspelled")]
    [InlineData("aethra_probe_vm_host_key", "dryRun", "dry_run_not_supported")]
    public async Task A_dry_run_the_tool_would_ignore_is_rejected(string tool, string parameter, string code)
    {
        using var session = await factory.OpenSessionAsync("*");
        factory.Effects.Clear();

        var response = await session.CallAsync(tool, new Dictionary<string, object?>
        {
            ["monitorId"] = "x", ["vmId"] = "x", ["host"] = null, ["port"] = null, [parameter] = true,
        });

        response.GetProperty("error").GetProperty("code").GetString().Should().Be(code);
        factory.Effects.Should().BeEmpty();
    }

    [Fact]
    public async Task Existing_callers_that_omit_dryRun_still_execute()
    {
        using var session = await factory.OpenSessionAsync("*");
        factory.Effects.Clear();

        await session.CallAsync("aethra_delete_monitor", new { monitorId = "x" });

        factory.Effects.Should().Equal(nameof(DeleteMonitorCommand));
    }

    [Fact]
    public async Task Dry_run_on_a_missing_target_reports_the_same_error_as_running_it()
    {
        using var session = await factory.OpenSessionAsync("*");
        factory.FailQueries = true;
        try
        {
            var response = await session.CallAsync("aethra_delete_monitor", new { monitorId = "x", dryRun = true });
            response.GetProperty("error").GetProperty("code").GetString().Should().Be(RecordingMediator.QueryError.Code);
        }
        finally
        {
            factory.FailQueries = false;
        }
    }

    private static async Task<List<JsonElement>> MutatingToolsAsync(McpSession session)
        => [.. (await session.DescribeToolsAsync()).Where(t =>
            Name(t).StartsWith("aethra_", StringComparison.Ordinal)
            && !(t.TryGetProperty("annotations", out var a)
                && a.TryGetProperty("readOnlyHint", out var ro) && ro.ValueKind == JsonValueKind.True))];

    private static string Name(JsonElement tool) => tool.GetProperty("name").GetString()!;

    private static bool HasDryRun(JsonElement tool)
        => tool.GetProperty("inputSchema").GetProperty("properties").TryGetProperty("dryRun", out _);

    private static Dictionary<string, object?> Arguments(JsonElement tool)
        => tool.GetProperty("inputSchema").GetProperty("properties").EnumerateObject()
            .ToDictionary(p => p.Name, p => Value(p.Name, p.Value));

    private static object? Value(string name, JsonElement schema)
    {
        string[] types = !schema.TryGetProperty("type", out var type) ? []
            : type.ValueKind == JsonValueKind.Array ? [.. type.EnumerateArray().Select(t => t.GetString()!)]
            : [type.GetString()!];

        if (types.Contains("string") && Samples.IsSecret(name))
        {
            return Secret;
        }
        if (types.Length == 0 || types.Contains("null"))
        {
            return null;
        }
        return types[0] switch
        {
            "boolean" => name == "dryRun",
            "integer" or "number" => 1,
            "array" => new[] { Value(name, schema.GetProperty("items")) },
            "object" => schema.TryGetProperty("properties", out var properties)
                ? properties.EnumerateObject().ToDictionary(p => p.Name, p => Value(p.Name, p.Value))
                : [],
            _ => name switch { "scopeType" => "project", "mode" => "central_proxy", "permissions" => "ReadWrite", "type" => "Slack", _ => "x" },
        };
    }

    /// <summary>Objetos de muestra: textos "x", listas de un elemento y un secreto donde el nombre lo sugiere.</summary>
    internal static partial class Samples
    {
        public static bool IsSecret(string name)
            => SecretName().IsMatch(name) && !name.EndsWith("CredentialName", StringComparison.OrdinalIgnoreCase);

        [GeneratedRegex("^value$|token|password|passphrase|privatekey|secret", RegexOptions.IgnoreCase)]
        private static partial Regex SecretName();

        public static object? Of(Type type, string name = "")
        {
            if (type == typeof(string))
            {
                return IsSecret(name) ? Secret : name switch { "Type" => "CNAME", "Mode" => "central_proxy", _ => "x" };
            }
            if (Nullable.GetUnderlyingType(type) is not null || type.IsInterface && !type.IsGenericType)
            {
                return null;
            }
            if (type.IsValueType)
            {
                return Activator.CreateInstance(type);
            }
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IReadOnlyList<>))
            {
                var array = Array.CreateInstance(type.GetGenericArguments()[0], 1);
                array.SetValue(Of(type.GetGenericArguments()[0]), 0);
                return array;
            }
            if (type.IsInterface)
            {
                return null;
            }
            var constructor = type.GetConstructors().MaxBy(c => c.GetParameters().Length)!;
            return constructor.Invoke([.. constructor.GetParameters().Select(p => Of(p.ParameterType, p.Name!))]);
        }
    }
}

public sealed class McpDryRunFactory : McpScopeFactory
{
    /// <summary>Lo que cambió algo: comandos, eventos y escrituras de env vars.</summary>
    public ConcurrentQueue<string> Effects { get; } = new();

    public bool FailQueries { get; set; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("NativeDeploy:TunnelCname", "tunnel.example.test");
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IMediator>();
            services.AddSingleton<IMediator>(new RecordingMediator(this));
            services.RemoveAll<IEnvVarWriter>();
            services.AddSingleton<IEnvVarWriter>(new RecordingEnvVarWriter(this));
        });
    }

    private sealed class RecordingEnvVarWriter(McpDryRunFactory factory) : IEnvVarWriter
    {
        public Task UpsertManyAsync(
            EnvVarScope scope, string scopeId, string source, IReadOnlyList<EnvVarUpsert> vars, CancellationToken ct)
        {
            factory.Effects.Enqueue(nameof(UpsertManyAsync));
            return Task.CompletedTask;
        }

        public Task RemoveBySourceAsync(EnvVarScope scope, string scopeId, string source, CancellationToken ct)
        {
            factory.Effects.Enqueue(nameof(RemoveBySourceAsync));
            return Task.CompletedTask;
        }
    }
}

/// <summary>Contesta las consultas con objetos de muestra y anota como efecto todo lo demás.</summary>
internal sealed class RecordingMediator(McpDryRunFactory factory) : IMediator
{
    public static readonly Error QueryError = Error.NotFound("test.not_found", "no existe");

    public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
    {
        // GetInstallScriptQuery se llama consulta, pero rota el token de la VM. Al revés, la simulación
        // de AutoInstallSatelliteCommand la resuelve su handler (lo prueba SshHostKeyHandlerTests).
        var reads = request is AutoInstallSatelliteCommand { DryRun: true }
            || (request is not GetInstallScriptQuery
                && request.GetType().GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IQuery<>)));
        if (!reads)
        {
            factory.Effects.Enqueue(request.GetType().Name);
        }

        var succeed = reads && !factory.FailQueries;
        var result = typeof(TResponse).GetMethods()
            .Single(m => m.IsStatic && !m.IsGenericMethod && m.Name == (succeed ? "Success" : "Failure"));
        return Task.FromResult((TResponse)result.Invoke(null,
            [succeed ? McpDryRunTests.Samples.Of(typeof(TResponse).GetGenericArguments()[0]) : QueryError])!);
    }

    public Task Publish(object notification, CancellationToken cancellationToken = default)
    {
        factory.Effects.Enqueue(notification.GetType().Name);
        return Task.CompletedTask;
    }

    public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
        where TNotification : INotification
        => Publish((object)notification, cancellationToken);

    public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default)
        where TRequest : IRequest
        => throw new NotSupportedException();

    public Task<object?> Send(object request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public IAsyncEnumerable<TResponse> CreateStream<TResponse>(
        IStreamRequest<TResponse> request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
}
