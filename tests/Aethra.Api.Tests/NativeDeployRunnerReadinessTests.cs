using Aethra.Api.Bootstrap;
using Aethra.Modules.Cloudflare.Application.Dtos;
using Aethra.Modules.Cloudflare.UseCases.Tunnels.Queries;
using Aethra.Modules.Deployments.Domain.Deployment;
using Aethra.Modules.Deployments.Infrastructure;
using Aethra.Modules.Deployments.Infrastructure.Build;
using Aethra.Modules.Proxy.UseCases.Routes.Commands;
using Aethra.Shared.Contracts.Containers;
using Aethra.Shared.Contracts.Projects;
using Aethra.Shared.Contracts.Settings;
using Aethra.Shared.Kernel.Results;
using Aethra.Shared.Kernel.Time;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Aethra.Api.Tests;

/// <summary>
/// <c>gh#51</c> — el deploy nativo de punta a punta contra un satélite falso: el contenedor arranca,
/// pero la aplicación no pasa el healthcheck configurado en la instancia.
/// </summary>
public sealed class NativeDeployRunnerReadinessTests
{
    [Fact]
    public async Task A_started_app_that_fails_its_configured_check_is_rolled_back_and_gets_no_route()
    {
        await using var h = new Harness(primaryPort: 8080);
        h.StatusOf = (image, _) => image == "web:new" ? "Up 1 minute (unhealthy)" : "Up 1 minute (healthy)";

        var result = await h.DeployAsync();

        result.Success.Should().BeFalse();
        result.Healthy.Should().BeFalse();
        result.Error.Should().Contain("acme-web").And.Contain("unhealthy");
        var deployment = await h.Db.Deployments.Include(d => d.Logs).SingleAsync();
        deployment.Status.Should().Be(DeploymentStatus.RolledBack);
        deployment.ErrorCode.Should().Be("healthcheck_failed");
        deployment.Logs.Should().Contain(l => l.Text.Contains("ejecuta el healthcheck configurado"));
        h.Containers["acme-web"].Should().Be("web:old");
        await h.Mediator.DidNotReceive().Send(Arg.Any<CreateRouteCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Only_the_service_on_the_primary_port_runs_the_configured_check()
    {
        await using var h = new Harness(primaryPort: 8080);
        h.StatusOf = (_, _) => "Up 1 minute (unhealthy)";

        await h.DeployAsync();

        h.Specs.First(s => s.ContainerName == "acme-web").Healthcheck!.Test.Should().Equal("CMD-SHELL", "curl -f http://localhost:8080/health");
        h.Specs.First(s => s.ContainerName == "acme-worker").Healthcheck.Should().BeNull();
    }

    [Fact]
    public async Task An_unassignable_check_is_reported_in_the_result_and_in_the_deployment_log()
    {
        await using var h = new Harness(primaryPort: null);
        h.StatusOf = (_, _) => "Exited (1) 2 seconds ago";

        var result = await h.DeployAsync();

        result.Warnings.Should().Contain(w => w.Contains("NO se aplica"));
        (await h.Db.Deployments.Include(d => d.Logs).SingleAsync()).Logs
            .Should().Contain(l => l.Text.Contains("NO se aplica"));
    }

    [Fact]
    public async Task A_restored_revision_that_is_still_warming_up_is_not_declared_down()
    {
        await using var h = new Harness(primaryPort: 8080);
        // La nueva falla; la restaurada tarda 40 s en pasar su check (más que el mínimo de 10 s).
        h.StatusOf = (image, age) => image == "web:new" ? "Up 1 minute (unhealthy)"
            : age < 40 ? "Up 5 seconds (health: starting)" : "Up 1 minute (healthy)";

        var result = await h.DeployAsync();

        result.Warnings.Should().Contain(w => w.Contains("verificada sana"));
        (await h.Db.Deployments.SingleAsync()).Status.Should().Be(DeploymentStatus.RolledBack);
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly NativeDeployRunner _sut;
        private readonly Dictionary<string, double> _startedAt = [];
        private double _elapsed;

        public DeploymentsDbContext Db { get; } = new(new DbContextOptionsBuilder<DeploymentsDbContext>()
            .UseInMemoryDatabase($"runner-{Guid.NewGuid():N}").Options);
        public IMediator Mediator { get; } = Substitute.For<IMediator>();
        public List<RunSpec> Specs { get; } = [];
        public Dictionary<string, string> Containers { get; } = new() { ["acme-web"] = "web:old", ["acme-worker"] = "worker:old" };

        /// <summary>(imagen, segundos desde que arrancó) → estado que reporta el runtime.</summary>
        public Func<string, double, string> StatusOf { get; set; } = (_, _) => "Up 1 minute";

        public Harness(int? primaryPort)
        {
            var instances = Substitute.For<IInstanceLookup>();
            instances.GetByIdAsync("ins_1", Arg.Any<CancellationToken>()).Returns(new InstanceForDeployView(
                "ins_1", "tpl_1", "cli_1", "prj_1", "acme", "prod", "vm_1", "app-acme-prod", true,
                "acme.example.com", null, primaryPort,
                Healthcheck: new HealthcheckSpec(["CMD-SHELL", "curl -f http://localhost:8080/health"], 10, 3, 5, 30)));
            var templates = Substitute.For<ITemplateLookup>();
            templates.GetByIdAsync("tpl_1", Arg.Any<CancellationToken>()).Returns(new TemplateForBuildView(
                "tpl_1", "prj_1", "app", "App", "https://example.com/app.git", "main", "s", "", [], "Dockerfile", "Dockerfile",
                Services:
                [
                    new TemplateServiceView("web", "web:new", 8080, ["/"], []),
                    new TemplateServiceView("worker", "worker:new", 9000, [], []),
                ]));
            var env = Substitute.For<IEnvironmentResolver>();
            env.ResolveRuntimeEnvAsync(Arg.Any<EnvironmentScopeChain>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<string, string>());
            env.ResolveBuildTimeEnvAsync(Arg.Any<EnvironmentScopeChain>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<string, string>());
            Mediator.Send(Arg.Any<GetCentralProxyTunnelQuery>(), Arg.Any<CancellationToken>())
                .Returns(Result<CloudflareTunnelDto?>.Success(null));
            Mediator.Send(Arg.Any<GetTunnelForVmQuery>(), Arg.Any<CancellationToken>())
                .Returns(Result<CloudflareTunnelDto?>.Success(null));

            var satellite = Substitute.For<ISatelliteRpcClient>();
            satellite.SendRunAsync("vm_1", Arg.Any<RunSpec>(), null, Arg.Any<CancellationToken>()).Returns(call =>
            {
                var spec = call.Arg<RunSpec>();
                Specs.Add(spec);
                Containers[spec.ContainerName] = spec.ImageRef;
                _startedAt[spec.ContainerName] = _elapsed;
                return new RunResult(true, $"id-{spec.ImageRef}", null);
            });
            satellite.SendRemoveAsync("vm_1", Arg.Any<string>(), true, Arg.Any<CancellationToken>())
                .Returns(call => { Containers.Remove(call.ArgAt<string>(1)); return Task.CompletedTask; });
            satellite.SendListContainersAsync("vm_1", Arg.Any<CancellationToken>()).Returns(_ =>
                [.. Containers.Select(c => new ContainerInfo($"id-{c.Value}", c.Key, c.Value,
                    StatusOf(c.Value, _elapsed - _startedAt.GetValueOrDefault(c.Key)), []))]);
            var clock = Substitute.For<IClock>();
            clock.UtcNow.Returns(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));

            _sut = new NativeDeployRunner(
                instances, templates, env, satellite, Substitute.For<IBuildContextBuilder>(),
                Substitute.For<IIntegrationCredentialResolver>(), Mediator, Db, clock,
                new ConfigurationBuilder().Build(), NullLogger<NativeDeployRunner>.Instance)
            {
                Delay = (d, _) => { _elapsed += d.TotalSeconds; return Task.CompletedTask; },
            };
        }

        public Task<NativeDeployResult> DeployAsync() => _sut.DeployAsync("ins_1", null, CancellationToken.None);

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }
}
