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
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Aethra.Modules.Deployments.Tests;

/// <summary>
/// <c>gh#103</c>/<c>gh#104</c> en el orquestador de builds: el despliegue falla al mover la ruta, con el
/// contenedor nuevo ya en pie y ocupando el nombre.
/// </summary>
public sealed class DeploymentOrchestratorRollbackTests
{
    private const string Name = "app-acme-prod";

    private static readonly RunSpec PreviousSpec = new(
        Name, "sha256:old", new Dictionary<string, string> { ["OLD"] = "1" },
        [new PortBinding(3000, null, "tcp", "127.0.0.1")], [new VolumeBinding("data", "/data", false)],
        null, null, "old-net", "always");

    [Fact]
    public async Task The_previous_revision_comes_back_by_image_id_with_its_own_configuration()
    {
        await using var h = new Harness("sha256:old");

        var deployment = await h.RunAsync();

        deployment.Status.Should().Be(DeploymentStatus.RolledBack);
        h.Running.Should().BeEquivalentTo(PreviousSpec);
    }

    [Fact]
    public async Task Without_an_image_id_the_same_tag_is_not_relaunched_as_if_it_were_a_rollback()
    {
        await using var h = new Harness(oldImageId: null);

        var deployment = await h.RunAsync();

        deployment.Status.Should().Be(DeploymentStatus.Failed);
        deployment.Logs.Should().Contain(l => l.Text.Contains("Rollback imposible"));
        h.Runs.Should().Be(1);
        h.Running!.ImageRef.Should().Be("app:1", "retirar lo único que hay en pie sin poder restaurar sería una caída");
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly DeploymentsDbContext _db = new(new DbContextOptionsBuilder<DeploymentsDbContext>()
            .UseInMemoryDatabase($"orchestrator-rollback-{Guid.NewGuid():N}").Options);
        private readonly DeploymentOrchestrator _sut;

        public RunSpec? Running { get; private set; } = PreviousSpec;
        public int Runs { get; private set; }

        public Harness(string? oldImageId)
        {
            var instances = Substitute.For<IInstanceLookup>();
            instances.GetByIdAsync("ins_1", Arg.Any<CancellationToken>()).Returns(new InstanceForDeployView(
                "ins_1", "tpl_1", "cli_1", "prj_1", "acme-prod", "prod", "vm_1", Name, true, null, null, 8080));
            var env = Substitute.For<IEnvironmentResolver>();
            env.ResolveRuntimeEnvAsync(Arg.Any<EnvironmentScopeChain>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<string, string> { ["NEW"] = "1" });
            var satellite = Substitute.For<ISatelliteRpcClient>();
            satellite.SendListContainersAsync("vm_1", Arg.Any<CancellationToken>())
                .Returns(_ => [new ContainerInfo("old-container", Name, "app:1", "Up 1 minute", [], oldImageId)]);
            satellite.SendInspectContainerAsync("vm_1", "old-container", Arg.Any<CancellationToken>()).Returns(PreviousSpec);
            satellite.SendRemoveAsync("vm_1", Name, true, Arg.Any<CancellationToken>())
                .Returns(_ => { Running = null; return Task.CompletedTask; });
            satellite.SendRunAsync("vm_1", Arg.Any<RunSpec>(), null, Arg.Any<CancellationToken>()).Returns(call =>
            {
                Runs++;
                if (Running is not null)
                {
                    return new RunResult(false, null, "name already in use");
                }
                Running = call.Arg<RunSpec>();
                return new RunResult(true, "container", null);
            });
            var outbox = Substitute.For<IOutboxWriter<DeploymentsDbContext>>();
            outbox.EnqueueAsync(Arg.Any<DeploymentCompletedIntegrationEvent>(), Arg.Any<CancellationToken>())
                .ThrowsAsync(new InvalidOperationException("outbox caído"));
            var clock = Substitute.For<IClock>();
            clock.UtcNow.Returns(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));

            _sut = new DeploymentOrchestrator(
                _db, instances, env, Substitute.For<IIntegrationCredentialResolver>(),
                Substitute.For<IBaseDomainProvider>(), satellite, outbox,
                new ConfigurationBuilder().Build(), clock, NullLogger<DeploymentOrchestrator>.Instance);
        }

        public async Task<Deployment> RunAsync()
        {
            var deployment = Deployment.Queue(
                "bld_1", "ins_1", "app:1", DeploymentTrigger.Manual, "test", DateTimeOffset.UnixEpoch);
            _db.Deployments.Add(deployment);
            await _db.SaveChangesAsync();
            await _sut.RunAsync(deployment.Id, CancellationToken.None);
            return deployment;
        }

        public ValueTask DisposeAsync() => _db.DisposeAsync();
    }
}
