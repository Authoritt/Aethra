using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Aethra.Modules.Cloudflare.Infrastructure.Cloudflare;
using Aethra.Modules.Deployments.Infrastructure.Build;
using Aethra.Modules.Projects.Infrastructure;
using Aethra.Modules.Proxy.Infrastructure.Yarp;
using Aethra.Modules.Services.Domain;
using Aethra.Modules.Services.Infrastructure.Provisioning;
using Aethra.Shared.Contracts.Containers;
using FluentAssertions;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Testcontainers.PostgreSql;
using Xunit;
using Yarp.ReverseProxy.Configuration;

namespace Aethra.Api.Tests;

/// <summary>
/// #15: la guía de migración desde Coolify describía rutas y campos que la API ya no tenía. Aquí se
/// ejecutan sus propios comandos, en orden, contra el <c>Program</c> real y un PostgreSQL. El
/// satélite, Cloudflare, el clonado de Git y el aprovisionado de la base son dobles.
/// </summary>
[Collection(nameof(CoolifyMigrationGuideTests))]
public sealed partial class CoolifyMigrationGuideTests
{
    private const string AdminPassword = "guia-de-migracion-1";

    [Fact]
    public async Task Los_comandos_de_la_guia_migran_un_proyecto_de_principio_a_fin()
    {
        await using var postgres = new PostgreSqlBuilder().WithImage("postgres:18").Build();
        await postgres.StartAsync();
        await using var factory = new GuideApiFactory(postgres.GetConnectionString());
        using var http = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("http://localhost:5080"),
            // Las cookies las lleva la guía (-c y -b): si las guardara el cliente, un comando sin
            // autenticar pasaría por llevar la sesión anterior.
            HandleCookies = false,
            AllowAutoRedirect = false,
        });
        var guide = ReadGuide();
        var shell = new GuideShell(http, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["AETHRA_PASSWORD"] = AdminPassword,
            ["CF_API_TOKEN"] = "token-de-prueba",
        });

        try
        {
            foreach (var block in GuideShell.BashBlocks(guide))
            {
                await shell.RunAsync(block);
            }
        }
        catch (InvalidOperationException ex) when (factory.ServerErrors.LastOrDefault() is { } serverError)
        {
            // El cuerpo de un 500 no dice la causa: sin esto no se distingue una guía rota de una BD caída.
            throw new InvalidOperationException(ex.Message, serverError);
        }

        // Ningún curl se quedó sin ejecutar; lo único que no se cubre es lo que la guía declara.
        shell.Executions.Should().HaveCount(CurlCommand().Count(guide)).And.HaveCountGreaterThan(20);
        shell.Skipped.Should().OnlyContain(c => c.StartsWith("docker exec", StringComparison.Ordinal));

        var deploy = shell.Executions.Single(e => e.Url.EndsWith("/deploy-native", StringComparison.Ordinal));
        using (var result = JsonDocument.Parse(deploy.Body))
        {
            result.RootElement.GetProperty("healthy").GetBoolean().Should().BeTrue(deploy.Body);
        }

        // Dos servicios del Template → dos contenedores con el nombre que promete la guía.
        var web = factory.Satellite.Containers["tienda-propio-production-web"];
        var api = factory.Satellite.Containers["tienda-propio-production-api"];
        foreach (var spec in new[] { web, api })
        {
            spec.Env.Should().Contain("NODE_ENV", "production")
                .And.Contain("SESSION_SECRET", "cambia-este-valor")
                .And.Contain("POSTGRES_DB", "tienda")
                .And.Contain("POSTGRES_USER", "tienda_user")
                .And.ContainKeys("POSTGRES_HOST", "POSTGRES_PORT", "POSTGRES_PASSWORD");
            spec.Env["DATABASE_URL"].Should().StartWith("Host=");
        }
        api.Volumes.Should().ContainSingle(v =>
            v.NameOrHostPath == "tienda-propio-production-uploads" && v.ContainerPath == "/app/uploads");
        factory.Satellite.Builds.Should().HaveCount(2).And.OnlyContain(b =>
            b.BuildArgs["PUBLIC_API_URL"] == "https://tienda.miproyecto.com/api"
            && !b.BuildArgs.ContainsKey("SESSION_SECRET"));

        // La base se crea en un contenedor aparte, y su nombre sale en la respuesta que cita la guía.
        var service = shell.Executions.Single(e => e.Method == "GET" && ServiceDetail().IsMatch(e.Url));
        using (var detail = JsonDocument.Parse(service.Body))
        {
            factory.Satellite.Containers.Should()
                .ContainKey(detail.RootElement.GetProperty("containerName").GetString()!);
        }

        // Los dos hostnames llegan al contenedor web a través del proxy, no a la propia Aethra.
        shell.Executions.Where(e => e.Host is not null).Select(e => (e.Host, e.Body)).Should().Equal(
            ("tienda-propio-production.apps.miproyecto.com", "app:tienda-propio-production-web GET /"),
            ("tienda.miproyecto.com", "app:tienda-propio-production-web GET /"));

        // «El despliegue también crea un monitor para la raíz de cada dominio.»
        await shell.RunAsync("""curl -fsS -b aethra-cookies.txt "$AETHRA/api/monitors" """);
        shell.Executions[^1].Body.Should().Contain("\"https://tienda-propio-production.apps.miproyecto.com");

        // El DNS solo cambia en el paso que lo dice, y sin crear registros nuevos.
        await factory.Cloudflare.ReceivedWithAnyArgs(1).UpdateDnsRecordAsync(default!, default!, default!, default!, default);
        await factory.Cloudflare.Received(1).UpdateDnsRecordAsync(
            Arg.Any<string>(), "registro-tienda", Arg.Any<string>(),
            Arg.Is<UpdateDnsRecordRequest>(r => r.Type == "A" && r.Content == "203.0.113.10"),
            Arg.Any<CancellationToken>());
        await factory.Cloudflare.DidNotReceiveWithAnyArgs().CreateDnsRecordAsync(default!, default!, default!, default);

        // «No uses /health»: con el dominio de la aplicación responde Aethra.
        using var health = new HttpRequestMessage(HttpMethod.Get, "/health");
        health.Headers.Host = "tienda.miproyecto.com";
        using var healthResponse = await http.SendAsync(health);
        (await healthResponse.Content.ReadAsStringAsync()).Should().NotStartWith("app:").And.Contain("aethra-api");
    }

    [Fact]
    public void Las_pantallas_que_cita_la_guia_existen_en_el_panel()
    {
        var pages = Path.Combine(RepoRoot(), "apps", "web", "app", "(authenticated)");
        var cited = PanelPath().Matches(ReadGuide()).Select(m => m.Groups[1].Value).Distinct().ToList();

        cited.Should().Contain("/settings/integrations/new", "si no encuentra ninguna, la prueba no comprueba nada");
        cited.Should().OnlyContain(path => File.Exists(Path.Combine(pages, path.TrimStart('/'), "page.tsx")));
    }

    private static string ReadGuide()
        => File.ReadAllText(Path.Combine(RepoRoot(), "docs", "migration-from-coolify.md"));

    private static string RepoRoot([CallerFilePath] string thisFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));

    [GeneratedRegex(@"\bcurl -")]
    private static partial Regex CurlCommand();

    [GeneratedRegex(@"/api/services/[^/]+$")]
    private static partial Regex ServiceDetail();

    [GeneratedRegex(@"`(/(?:settings|vms|cloudflare)(?:/[a-z-]+)*)`")]
    private static partial Regex PanelPath();

    private sealed class GuideApiFactory(string connectionString) : AethraApiFactory
    {
        public FakeSatellite Satellite { get; } = new();
        public ConcurrentQueue<Exception> ServerErrors { get; } = new();
        public ICloudflareApiClient Cloudflare { get; } = CreateCloudflare();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            // UseSetting gana a las variables de entorno que fija la factoría base (sin BD).
            builder.UseSetting("ConnectionStrings:Aethra", connectionString);
            builder.UseSetting("Aethra:ApplyMigrationsOnStart", "true");
            builder.UseSetting("Identity:AdminEmail", "admin@aethra.local");
            builder.UseSetting("Identity:AdminPasswordSeed", AdminPassword);

            // La base quita TODOS los hosted services. El dominio propio llega al proxy por la outbox
            // de Projects, así que ese despachador se guarda antes y se repone después.
            ServiceDescriptor? projectsOutbox = null;
            builder.ConfigureTestServices(services => projectsOutbox = services.Single(d =>
                d.ServiceType == typeof(IHostedService)
                && d.ImplementationType is { IsGenericType: true } type
                && type.Name.StartsWith("ModuleOutboxDispatcherHost", StringComparison.Ordinal)
                && type.GenericTypeArguments[0] == typeof(ProjectsDbContext)));

            base.ConfigureWebHost(builder);

            builder.ConfigureTestServices(services =>
            {
                services.Add(projectsOutbox!);
                services.AddSingleton<IExceptionHandler>(new ServerErrorRecorder(ServerErrors));
                // Rutas desde la BD, como en producción; el destino sigue siendo el stub de la base.
                services.RemoveAll<IProxyConfigProvider>();
                services.AddSingleton<IProxyConfigProvider>(
                    sp => sp.GetRequiredService<DatabaseProxyConfigProvider>());

                services.RemoveAll<ISatelliteRpcClient>();
                services.AddSingleton<ISatelliteRpcClient>(Satellite);
                services.RemoveAll<ICloudflareApiClient>();
                services.AddSingleton(Cloudflare);
                services.RemoveAll<IBuildContextBuilder>();
                services.AddSingleton<IBuildContextBuilder, FakeGitCheckout>();
                services.RemoveAll<IServiceProvisioner>();
                services.AddSingleton<IServiceProvisioner, FakePostgresProvisioner>();
            });
        }

        private static ICloudflareApiClient CreateCloudflare()
        {
            var client = Substitute.For<ICloudflareApiClient>();
            client.GetZoneAsync(default!, default!, default).ReturnsForAnyArgs(
                c => new CloudflareZoneInfo(c.ArgAt<string>(0), "miproyecto.com", "active", "cuenta"));
            client.ListDnsRecordsAsync(default!, default!, default).ReturnsForAnyArgs(
                [new CloudflareDnsRecordInfo("registro-tienda", "A", "tienda.miproyecto.com", "198.51.100.7", 1, true, null)]);
            return client;
        }
    }

    private sealed class ServerErrorRecorder(ConcurrentQueue<Exception> errors) : IExceptionHandler
    {
        public ValueTask<bool> TryHandleAsync(
            HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
        {
            errors.Enqueue(exception);
            return ValueTask.FromResult(false);
        }
    }

    /// <summary>Satélite en memoria: lo que se arranca aparece en la lista y lo que se quita desaparece.</summary>
    private sealed class FakeSatellite : ISatelliteRpcClient
    {
        public ConcurrentDictionary<string, RunSpec> Containers { get; } = new(StringComparer.Ordinal);
        public ConcurrentQueue<BuildSpec> Builds { get; } = new();

        public Task<BuildResult> SendBuildAsync(string vmId, BuildSpec spec, RegistryAuth? pushTo, CancellationToken ct)
        {
            Builds.Enqueue(spec);
            return Task.FromResult(new BuildResult(true, $"sha256:{Builds.Count}", null, []));
        }

        public Task<RunResult> SendRunAsync(string vmId, RunSpec spec, RegistryAuth? pullFrom, CancellationToken ct)
        {
            Containers[spec.ContainerName] = spec;
            return Task.FromResult(new RunResult(true, spec.ContainerName, null));
        }

        public Task SendRemoveAsync(string vmId, string containerNameOrId, bool force, CancellationToken ct)
        {
            Containers.TryRemove(containerNameOrId, out _);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ContainerInfo>> SendListContainersAsync(string vmId, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<ContainerInfo>>(Containers.Values
                .Select(s => new ContainerInfo(
                    s.ContainerName, s.ContainerName, s.ImageRef, "Up 5 seconds (healthy)",
                    s.Ports.Select(p => p.ContainerPort).ToList()))
                .ToList());

        public Task<ExecResult> SendExecAsync(
            string vmId, string containerNameOrId, string command, int timeoutSeconds, CancellationToken ct)
            => Task.FromResult(new ExecResult(0, string.Empty, string.Empty, false));

        // Lo que la guía no usa falla en vez de fingir que ha ido bien.
        public Task SendStopAsync(string vmId, string containerNameOrId, CancellationToken ct)
            => throw new NotSupportedException();
        public Task SendRestartAsync(string vmId, string containerNameOrId, CancellationToken ct)
            => throw new NotSupportedException();
        public IAsyncEnumerable<LogChunk> StreamLogsAsync(
            string vmId, string containerNameOrId, int tailLines, CancellationToken ct)
            => throw new NotSupportedException();
        public Task<StoreFileResponse> SendStoreFileAsync(
            string vmId, string relativePath, byte[] content, CancellationToken ct)
            => throw new NotSupportedException();
        public Task<byte[]> SendReadFileAsync(string vmId, string relativePath, CancellationToken ct)
            => throw new NotSupportedException();
        public Task SendDeleteFileAsync(string vmId, string relativePath, CancellationToken ct)
            => throw new NotSupportedException();
    }

    private sealed class FakeGitCheckout : IBuildContextBuilder
    {
        public Task<BuildContextResult> BuildAsync(
            string gitRepoUrl, string branch, string? gitSha, string baseDirectory, string? accessToken, CancellationToken ct)
            => Task.FromResult(new BuildContextResult([1], new string('a', 40), []));
    }

    private sealed class FakePostgresProvisioner : IServiceProvisioner
    {
        public ServiceType SupportedType => ServiceType.Postgres;

        public Task<ProvisionOutcome> ProvisionAsync(
            ManagedService service, ServiceBinding binding, BindingCredentials newCreds, CancellationToken cancellationToken)
        {
            // La misma validación que el aprovisionador real: rechaza un resourceName con guiones.
            _ = PostgresIdentifier.Quote(binding.ResourceName);
            _ = PostgresIdentifier.Quote(newCreds.Username);
            return Task.FromResult(new ProvisionOutcome(true, null, null));
        }

        public Task<RevokeOutcome> RevokeAsync(
            ManagedService service, ServiceBinding binding, BindingCredentials credentials, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<RotateOutcome> RotateAsync(
            ManagedService service, ServiceBinding binding, BindingCredentials newCreds, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<TestOutcome> TestConnectionAsync(ManagedService service, CancellationToken cancellationToken)
            => Task.FromResult(new TestOutcome(true, null));
    }
}

/// <summary>
/// Fuera del paralelismo: con el resto de la suite ocupando la CPU, el cliente de Docker agota su
/// espera (muy corta) al conectar con el motor de contenedores.
/// </summary>
[CollectionDefinition(nameof(CoolifyMigrationGuideTests), DisableParallelization = true)]
public sealed class CoolifyMigrationGuideCollection;
