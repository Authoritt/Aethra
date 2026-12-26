using System.Data.Common;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aethra.Modules.Cloudflare.UseCases.Zones.Queries;
using Aethra.Modules.Identity.Domain;
using Aethra.Modules.Identity.Infrastructure;
using Aethra.Modules.Identity.Infrastructure.Persistence;
using Aethra.Modules.Identity.UseCases.Queries;
using Aethra.Modules.Mcp;
using Aethra.Modules.Mcp.Security;
using Aethra.Modules.Monitoring.UseCases.Queries;
using Aethra.Modules.Notifications.UseCases.Queries;
using Aethra.Modules.Services.UseCases.Queries;
using Aethra.Modules.Vms.UseCases.Vms.Queries;
using Aethra.Shared.Kernel.Errors;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using NSubstitute;
using Xunit;

namespace Aethra.Api.Tests;

/// <summary>
/// #1 — el scope lo aplica el pipeline MCP, no cada tool. Todo va por <c>POST /mcp</c> contra el
/// <c>Program</c> real, con una API key de verdad autenticada por el handler de verdad.
/// </summary>
public sealed class McpScopeEnforcementTests(McpScopeFactory factory) : IClassFixture<McpScopeFactory>
{
    // Ninguna de las tools de prueba lleva guarda en el cuerpo: si se ejecuta, es que el pipeline la dejó pasar.
    [Theory]
    [InlineData("probe_single", "projects:read", true)]
    [InlineData("probe_single", "*", true)]
    [InlineData("probe_single", "projects:write", false)]
    [InlineData("probe_any", "vms:read", true)]
    [InlineData("probe_any", "vms:write", true)]
    [InlineData("probe_any", "projects:read", false)]
    [InlineData("probe_all", "vms:read projects:read", true)]
    [InlineData("probe_all", "vms:read", false)]
    [InlineData("probe_all", "projects:read", false)]
    public async Task Body_runs_only_when_the_key_satisfies_every_requirement(string tool, string scopes, bool runs)
    {
        var before = ProbeTools.Total;
        using var session = await factory.OpenSessionAsync(scopes.Split(' '));

        var response = await session.CallAsync(tool);

        (ProbeTools.Total - before).Should().Be(runs ? 1 : 0);
        response.GetProperty("ok").GetBoolean().Should().Be(runs);
        if (!runs)
        {
            response.GetProperty("error").GetProperty("code").GetString().Should().Be("insufficient_scope");
        }
    }

    [Fact]
    public async Task A_key_without_tool_scopes_cannot_execute_any_real_tool()
    {
        // settings:read es un scope válido que ninguna tool acepta.
        using var session = await factory.OpenSessionAsync("settings:read");
        factory.Mediator.ClearReceivedCalls();
        var tools = await session.ListToolsAsync();
        tools.Count(t => t.StartsWith("aethra_", StringComparison.Ordinal)).Should().BeGreaterThan(100);

        var notDenied = new List<string>();
        foreach (var tool in tools)
        {
            // Sin argumentos a propósito: el rechazo llega antes incluso de enlazarlos.
            var response = await session.CallAsync(tool);
            if (response.ValueKind != JsonValueKind.Object
                || !response.TryGetProperty("error", out var error)
                || error.GetProperty("code").GetString() != "insufficient_scope")
            {
                notDenied.Add(tool);
            }
        }

        notDenied.Should().BeEmpty();
        factory.Mediator.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Pipeline_denial_is_the_same_json_the_inline_guard_returns()
    {
        using var session = await factory.OpenSessionAsync("vms:read");

        var fromPipeline = await session.CallAsync("probe_single");
        var fromBody = await session.CallAsync("probe_inline_denial");

        fromPipeline.GetRawText().Should().Be(fromBody.GetRawText());
    }

    [Theory]
    [InlineData("context:read", false)]
    [InlineData("context:read users:read", true)]
    public async Task Conditional_scopes_gate_a_section_without_blocking_the_tool(string scopes, bool readsUsers)
    {
        using var session = await factory.OpenSessionAsync(scopes.Split(' '));
        factory.Mediator.ClearReceivedCalls();

        var response = await session.CallAsync("aethra_list_context");

        response.GetProperty("ok").GetBoolean().Should().BeTrue();
        await factory.Mediator.Received(readsUsers ? 1 : 0)
            .Send(Arg.Any<ListUsersQuery>(), Arg.Any<CancellationToken>());
        await factory.Mediator.DidNotReceive()
            .Send(Arg.Any<ListChannelsQuery>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("vms:read", "vm_1", true)]
    [InlineData("vms:read", null, false)]
    [InlineData("vms:write", null, true)]
    public async Task Argument_dependent_scope_is_still_decided_by_the_body(string scope, string? vmId, bool runs)
    {
        using var session = await factory.OpenSessionAsync(scope);
        factory.Mediator.ClearReceivedCalls();

        await session.CallAsync("aethra_probe_vm_host_key", new { vmId, host = vmId is null ? "10.0.0.5" : null, port = 22 });

        await factory.Mediator.Received(runs ? 1 : 0)
            .Send(Arg.Any<ProbeVmHostKeyQuery>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Every_declared_scope_can_be_granted_to_an_api_key()
    {
        var declared = typeof(McpModule).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods())
            .SelectMany(m => m.GetCustomAttributes<RequiresScopeAttribute>())
            .SelectMany(a => a.AnyOf.Concat(a.AlsoChecks))
            .ToHashSet();

        declared.Should().NotBeEmpty();
        declared.Should().BeSubsetOf(ApiKey.AllScopes);
    }

    [Theory]
    [InlineData(typeof(UndeclaredTools), "probe_undeclared")]
    [InlineData(typeof(EmptyDeclarationTools), "probe_empty")]
    public void A_tool_without_a_declared_scope_cannot_be_registered(Type toolType, string toolName)
    {
        var register = () => new ServiceCollection().AddScopeEnforcedTools([toolType]);

        register.Should().Throw<InvalidOperationException>().WithMessage($"*{toolName}*");
    }

    [Fact]
    public void The_api_does_not_start_with_a_tool_registered_around_the_enforcement()
    {
        using var bypassed = factory.WithWebHostBuilder(b => b.ConfigureTestServices(
            services => services.AddMcpServer().WithTools<UndeclaredTools>()));

        var start = () => bypassed.CreateClient();

        start.Should().Throw<OptionsValidationException>().WithMessage("*AddScopeEnforcedTools*");
    }

    [McpServerToolType]
    internal sealed class ProbeTools
    {
        private static int _total;
        public static int Total => Volatile.Read(ref _total);

        private static object Run()
        {
            Interlocked.Increment(ref _total);
            return McpResponses.Ok(new { });
        }

        [McpServerTool(Name = "probe_single")]
        [RequiresScope(McpScopes.ProjectsRead)]
        public object Single() => Run();

        [McpServerTool(Name = "probe_any")]
        [RequiresScope(McpScopes.VmsRead, McpScopes.VmsWrite)]
        public object Any() => Run();

        [McpServerTool(Name = "probe_all")]
        [RequiresScope(McpScopes.VmsRead)]
        [RequiresScope(McpScopes.ProjectsRead)]
        public object All() => Run();

        [McpServerTool(Name = "probe_inline_denial")]
        [RequiresScope(McpScopes.VmsRead)]
        public object InlineDenial() => McpResponses.InsufficientScope(McpScopes.ProjectsRead);
    }

    [McpServerToolType]
    internal sealed class UndeclaredTools
    {
        [McpServerTool(Name = "probe_undeclared")]
        public object Undeclared() => new { };
    }

    [McpServerToolType]
    internal sealed class EmptyDeclarationTools
    {
        [McpServerTool(Name = "probe_empty")]
        [RequiresScope]
        public object Empty() => new { };
    }
}

public class McpScopeFactory : AethraApiFactory
{
    private const string Secret = "aethra_test_key_for_mcp_scope_enforcement_0123456789";
    private readonly IApiKeyRepository _keys = Substitute.For<IApiKeyRepository>();

    public IMediator Mediator { get; } = Substitute.For<IMediator>();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        // Las consultas de aethra_list_context fallan: la tool las trata como secciones vacías.
        var error = Error.Failure("test.unavailable", "sin BD");
        Mediator.Send(Arg.Any<ListVmsQuery>(), Arg.Any<CancellationToken>()).Returns(error);
        Mediator.Send(Arg.Any<ListServicesQuery>(), Arg.Any<CancellationToken>()).Returns(error);
        Mediator.Send(Arg.Any<ListZonesQuery>(), Arg.Any<CancellationToken>()).Returns(error);
        Mediator.Send(Arg.Any<GetMonitorSummaryQuery>(), Arg.Any<CancellationToken>()).Returns(error);
        Mediator.Send(Arg.Any<ListUsersQuery>(), Arg.Any<CancellationToken>()).Returns(error);
        Mediator.Send(Arg.Any<ListRolesQuery>(), Arg.Any<CancellationToken>()).Returns(error);
        Mediator.Send(Arg.Any<ProbeVmHostKeyQuery>(), Arg.Any<CancellationToken>()).Returns(error);
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IMediator>();
            services.AddSingleton(Mediator);
            services.RemoveAll<IApiKeyRepository>();
            services.AddSingleton(_keys);
            // Argon2id (32 MB) en cada petición haría durar minutos a las clases que recorren todas las tools.
            services.RemoveAll<IApiKeyHasher>();
            services.AddSingleton<IApiKeyHasher, FastHasher>();
            services.AddScopeEnforcedTools([typeof(McpScopeEnforcementTests.ProbeTools)]);
            // El handler anota LastUsedAt en cada petición y tolera que falle. Sin esto, cada anotación
            // reintentaría contra un puerto cerrado y la clase tardaría minutos.
            services.ConfigureDbContext<IdentityDbContext>(o => o.AddInterceptors(new NoDatabase()));
        });
    }

    private sealed class FastHasher : IApiKeyHasher
    {
        public byte[] Hash(string plain) => SHA256.HashData(Encoding.UTF8.GetBytes(plain));

        public bool Verify(string plain, byte[] expectedHash) => Hash(plain).SequenceEqual(expectedHash);
    }

    private sealed class NoDatabase : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection,
            ConnectionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Esta prueba no tiene BD.");
    }

    internal async Task<McpSession> OpenSessionAsync(params string[] scopes)
    {
        var client = CreateClient(new() { BaseAddress = new Uri($"http://{PanelHost}") });
        var hasher = Services.GetRequiredService<IApiKeyHasher>();
        var key = ApiKey.Create("mcp test", Secret, scopes, DateTimeOffset.UtcNow, hasher);
        _keys.FindByHashAsync(Arg.Any<byte[]>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<byte[]>().SequenceEqual(hasher.Hash(Secret)) ? key : null);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Secret);

        var session = new McpSession(client);
        await session.InitializeAsync();
        return session;
    }
}

/// <summary>JSON-RPC mínimo sobre Streamable HTTP: el cliente del SDK en este preview solo habla SSE.</summary>
internal sealed class McpSession(HttpClient client) : IDisposable
{
    private int _id;

    public async Task InitializeAsync()
        => await SendAsync("initialize", new
        {
            protocolVersion = "2025-03-26",
            capabilities = new { },
            clientInfo = new { name = "aethra-tests", version = "1" },
        });

    public async Task<IReadOnlyList<string>> ListToolsAsync()
        => [.. (await DescribeToolsAsync()).Select(t => t.GetProperty("name").GetString()!)];

    /// <summary>Las tools tal como las ve el agente: nombre, descripción, esquema y anotaciones.</summary>
    public async Task<IReadOnlyList<JsonElement>> DescribeToolsAsync()
        => [.. (await SendAsync("tools/list", new { })).GetProperty("tools").EnumerateArray()];

    /// <summary>El JSON que devolvió la tool; si no devolvió JSON (error del SDK), su texto.</summary>
    public async Task<JsonElement> CallAsync(string tool, object? arguments = null)
    {
        var result = await SendAsync("tools/call", new { name = tool, arguments = arguments ?? new { } });
        var text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
        try
        {
            return JsonDocument.Parse(text).RootElement;
        }
        catch (JsonException)
        {
            return JsonSerializer.SerializeToElement(text);
        }
    }

    private async Task<JsonElement> SendAsync(string method, object parameters)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, McpModule.McpEndpointPath)
        {
            Content = JsonContent.Create(new Dictionary<string, object>
            {
                ["jsonrpc"] = "2.0",
                ["id"] = ++_id,
                ["method"] = method,
                ["params"] = parameters,
            }),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");

        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue($"{method} respondió {(int)response.StatusCode}: {body}");
        if (response.Headers.TryGetValues("mcp-session-id", out var id) && _id == 1)
        {
            client.DefaultRequestHeaders.Add("mcp-session-id", id.Single());
        }

        var data = body.Split('\n').First(l => l.StartsWith("data:", StringComparison.Ordinal))["data:".Length..];
        var message = JsonDocument.Parse(data).RootElement;
        message.TryGetProperty("error", out var error).Should().BeFalse($"{method} devolvió {error}");
        return message.GetProperty("result");
    }

    public void Dispose() => client.Dispose();
}
