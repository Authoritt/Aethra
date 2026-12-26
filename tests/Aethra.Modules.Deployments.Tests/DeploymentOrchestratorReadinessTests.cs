using Aethra.Modules.Deployments.Domain.Deployment;
using Aethra.Modules.Deployments.Infrastructure;
using Aethra.Modules.Deployments.Infrastructure.Deployment;
using Aethra.Shared.Contracts.Containers;
using Aethra.Shared.Contracts.Deployments;
using Aethra.Shared.Contracts.Projects;
using Aethra.Shared.Contracts.Settings;
using Aethra.Shared.Infrastructure.Outbox;
using Aethra.Shared.Kernel.Time;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Aethra.Modules.Deployments.Tests;

/// <summary>
/// <c>gh#51</c> — el contenedor ARRANCA bien y la aplicación no está lista: el orquestador no puede
/// emitir el evento que mueve la ruta.
/// </summary>
public sealed class DeploymentOrchestratorReadinessTests
{
    private const string Name = "app-acme-prod";

    [Theory]
    [InlineData("Up 1 minute (unhealthy)")]
    [InlineData("Up 1 minute (health: starting)")]
    public async Task A_started_container_that_fails_its_check_is_rolled_back_and_never_routed(string status)
    {
        await using var h = new Harness(_ => status);

        var deployment = await h.RunAsync();

        deployment.Status.Should().Be(DeploymentStatus.RolledBack);
        deployment.ErrorCode.Should().Be("healthcheck_failed");
        deployment.ErrorMessage.Should().Contain(Name).And.Contain(status);
        await h.Outbox.DidNotReceive().EnqueueAsync(
            Arg.Any<DeploymentCompletedIntegrationEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_configured_check_reaches_the_runtime_and_the_route_moves_once_it_passes()
    {
        // Pasa a sano a los 66 s: el mínimo (60 s) no basta, la ventana del healthcheck sí.
        await using var h = new Harness(t => t < 66 ? "Up 1 second (health: starting)" : "Up 1 minute (healthy)");

        var deployment = await h.RunAsync();

        deployment.Status.Should().Be(DeploymentStatus.Completed);
        h.Specs.Should().ContainSingle().Which.Healthcheck!.Test
            .Should().Equal("CMD", "curl", "-f", "http://localhost:8080/health");
        await h.Outbox.Received(1).EnqueueAsync(
            Arg.Any<DeploymentCompletedIntegrationEvent>(), Arg.Any<CancellationToken>());
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly DeploymentsDbContext _db = new(new DbContextOptionsBuilder<DeploymentsDbContext>()
            .UseInMemoryDatabase($"orchestrator-{Guid.NewGuid():N}").Options);
        private readonly DeploymentOrchestrator _sut;
        private TimeSpan _elapsed;

        public IOutboxWriter<DeploymentsDbContext> Outbox { get; } = Substitute.For<IOutboxWriter<DeploymentsDbContext>>();
        public List<RunSpec> Specs { get; } = [];

        public Harness(Func<double, string> statusAt)
        {
            var instances = Substitute.For<IInstanceLookup>();
            instances.GetByIdAsync("ins_1", Arg.Any<CancellationToken>()).Returns(new InstanceForDeployView(
                "ins_1", "tpl_1", "cli_1", "prj_1", "acme-prod", "prod", "vm_1", Name, true, null, null, 8080,
                Healthcheck: new HealthcheckSpec(["CMD", "curl", "-f", "http://localhost:8080/health"], 10, 3, 5, 60)));
            var env = Substitute.For<IEnvironmentResolver>();
            env.ResolveRuntimeEnvAsync(Arg.Any<EnvironmentScopeChain>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<string, string>());
            var satellite = Substitute.For<ISatelliteRpcClient>();
            satellite.SendRunAsync("vm_1", Arg.Do<RunSpec>(Specs.Add), null, Arg.Any<CancellationToken>())
                .Returns(new RunResult(true, "new-id", null));
            satellite.SendListContainersAsync("vm_1", Arg.Any<CancellationToken>())
                .Returns(_ => [new ContainerInfo("old-id", Name, "app:old", statusAt(_elapsed.TotalSeconds), [])]);
            var clock = Substitute.For<IClock>();
            clock.UtcNow.Returns(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));

            _sut = new DeploymentOrchestrator(
                _db, instances, env, Substitute.For<IIntegrationCredentialResolver>(),
                Substitute.For<IBaseDomainProvider>(), satellite, Outbox,
                new ConfigurationBuilder().Build(), clock, NullLogger<DeploymentOrchestrator>.Instance)
            {
                Delay = (d, _) => { _elapsed += d; return Task.CompletedTask; },
            };
        }

        public async Task<Deployment> RunAsync()
        {
            var deployment = Deployment.Queue(
                "bld_1", "ins_1", "app:new", DeploymentTrigger.Manual, "test", DateTimeOffset.UnixEpoch);
            _db.Deployments.Add(deployment);
            await _db.SaveChangesAsync();
            await _sut.RunAsync(deployment.Id, CancellationToken.None);
            return deployment;
        }

        public ValueTask DisposeAsync() => _db.DisposeAsync();
    }
}
