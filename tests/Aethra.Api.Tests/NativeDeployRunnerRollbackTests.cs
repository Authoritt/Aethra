using Aethra.Api.Bootstrap;
using Aethra.Modules.Cloudflare.Application.Dtos;
using Aethra.Modules.Cloudflare.UseCases.Tunnels.Queries;
using Aethra.Modules.Deployments.Domain.Deployment;
using Aethra.Modules.Deployments.Infrastructure;
using Aethra.Modules.Deployments.Infrastructure.Build;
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
/// <c>gh#103</c>/<c>gh#104</c> — qué revisión queda en pie cuando el contenedor nuevo no arranca. El
/// satélite falso resuelve los tags como un runtime de verdad: el tag <c>web:1</c> ya apunta a la
/// imagen NUEVA cuando toca restaurar.
/// </summary>
public sealed class NativeDeployRunnerRollbackTests
{
    private const string OldImageId = "sha256:old";
    private const string NewImageId = "sha256:new";
    private const string Secret = "previous-secret-value";

    private static readonly RunSpec PreviousSpec = new(
        "acme-web", OldImageId,
        new Dictionary<string, string> { ["DB_PASSWORD"] = Secret },
        [new PortBinding(3000, 2525, "tcp", "0.0.0.0")],
        [new VolumeBinding("old-data", "/data", ReadOnly: true)],
        null, null, "old-net", "always");

    [Fact]
    public async Task A_rebuild_that_reuses_the_tag_is_rolled_back_to_the_old_image_with_its_old_configuration()
    {
        await using var h = new Harness(OldImageId);

        var result = await h.DeployAsync();

        result.Success.Should().BeFalse();
        h.Running.Should().BeEquivalentTo(PreviousSpec);
        var deployment = await h.Db.Deployments.Include(d => d.Logs).SingleAsync();
        deployment.Status.Should().Be(DeploymentStatus.RolledBack);
        deployment.Logs.Select(l => l.Text).Concat(result.Warnings).Append(result.Error)
            .Should().NotContain(t => t!.Contains(Secret), "el env del contenedor previo nunca se registra");
    }

    [Fact]
    public async Task The_configuration_is_read_before_the_container_is_removed()
    {
        await using var h = new Harness(OldImageId);

        await h.DeployAsync();

        h.Calls.Should().ContainInOrder("inspect", "remove", "run");
    }

    [Fact]
    public async Task An_unreadable_configuration_is_reported_and_the_old_image_still_comes_back()
    {
        await using var h = new Harness(OldImageId) { InspectFails = true };

        var result = await h.DeployAsync();

        h.Running!.ImageRef.Should().Be(OldImageId);
        h.Running.Env.Should().ContainKey("NEW");
        result.Warnings.Should().Contain(w => w.Contains("no se pudo leer la configuración actual de acme-web"))
            .And.Contain(w => w.Contains("con la configuración del despliegue NUEVO"));
    }

    /// <summary>
    /// Un satélite sin actualizar no informa el ID ni atiende la inspección: no se le pregunta (serían
    /// 60 s de timeout por servicio) y no se finge un rollback que relanzaría la imagen rota.
    /// </summary>
    [Fact]
    public async Task An_older_satellite_is_not_inspected_and_the_impossible_rollback_is_reported()
    {
        await using var h = new Harness(oldImageId: null);

        var result = await h.DeployAsync();

        h.Calls.Should().NotContain("inspect");
        result.Warnings.Should().Contain(w => w.Contains("NO se puede restaurar"));
        (await h.Db.Deployments.SingleAsync()).Status.Should().Be(DeploymentStatus.Failed);
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly NativeDeployRunner _sut;

        public DeploymentsDbContext Db { get; } = new(new DbContextOptionsBuilder<DeploymentsDbContext>()
            .UseInMemoryDatabase($"rollback-{Guid.NewGuid():N}").Options);
        public List<string> Calls { get; } = [];
        public RunSpec? Running { get; private set; } = PreviousSpec;
        public bool InspectFails { get; init; }

        public Harness(string? oldImageId)
        {
            var instances = Substitute.For<IInstanceLookup>();
            instances.GetByIdAsync("ins_1", Arg.Any<CancellationToken>()).Returns(new InstanceForDeployView(
                "ins_1", "tpl_1", "cli_1", "prj_1", "acme", "prod", "vm_1", "app-acme-prod", true,
                "acme.example.com", null, 8080));
            var templates = Substitute.For<ITemplateLookup>();
            templates.GetByIdAsync("tpl_1", Arg.Any<CancellationToken>()).Returns(new TemplateForBuildView(
                "tpl_1", "prj_1", "app", "App", "https://example.com/app.git", "main", "s", "", [], "Dockerfile", "Dockerfile",
                Services: [new TemplateServiceView("web", "web:1", 8080, ["/"], [])]));
            var env = Substitute.For<IEnvironmentResolver>();
            env.ResolveRuntimeEnvAsync(Arg.Any<EnvironmentScopeChain>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<string, string> { ["NEW"] = "1" });
            env.ResolveBuildTimeEnvAsync(Arg.Any<EnvironmentScopeChain>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<string, string>());
            var mediator = Substitute.For<IMediator>();
            mediator.Send(Arg.Any<GetCentralProxyTunnelQuery>(), Arg.Any<CancellationToken>())
                .Returns(Result<CloudflareTunnelDto?>.Success(null));
            mediator.Send(Arg.Any<GetTunnelForVmQuery>(), Arg.Any<CancellationToken>())
                .Returns(Result<CloudflareTunnelDto?>.Success(null));

            var satellite = Substitute.For<ISatelliteRpcClient>();
            satellite.SendListContainersAsync("vm_1", Arg.Any<CancellationToken>()).Returns(_ => Running is null
                ? []
                : [new ContainerInfo("old-container", "acme-web", "web:1", "Up 1 minute", [], oldImageId)]);
            satellite.SendInspectContainerAsync("vm_1", "old-container", Arg.Any<CancellationToken>()).Returns(_ =>
            {
                Calls.Add("inspect");
                return InspectFails ? throw new TimeoutException("sin respuesta") : PreviousSpec;
            });
            satellite.SendRemoveAsync("vm_1", "acme-web", true, Arg.Any<CancellationToken>()).Returns(_ =>
            {
                Calls.Add("remove");
                Running = null;
                return Task.CompletedTask;
            });
            satellite.SendRunAsync("vm_1", Arg.Any<RunSpec>(), null, Arg.Any<CancellationToken>()).Returns(call =>
            {
                Calls.Add("run");
                var spec = call.Arg<RunSpec>();
                var imageId = spec.ImageRef == "web:1" ? NewImageId : spec.ImageRef;
                if (imageId == NewImageId)
                {
                    return new RunResult(false, null, "la revisión nueva no arranca");
                }
                Running = spec;
                return new RunResult(true, "restored", null);
            });
            var clock = Substitute.For<IClock>();
            clock.UtcNow.Returns(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));

            _sut = new NativeDeployRunner(
                instances, templates, env, satellite, Substitute.For<IBuildContextBuilder>(),
                Substitute.For<IIntegrationCredentialResolver>(), mediator, Db, clock,
                new ConfigurationBuilder().Build(), NullLogger<NativeDeployRunner>.Instance);
        }

        public Task<NativeDeployResult> DeployAsync() => _sut.DeployAsync("ins_1", null, CancellationToken.None);

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }
}
