using Aethra.Api.Hubs;
using Aethra.Modules.Vms.Presentation;
using Aethra.Shared.Contracts.Containers;
using FluentAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Aethra.Api.Tests;

/// <summary><c>gh#104</c> — la respuesta que el hub recibe del satélite resuelve la llamada que la pidió.</summary>
public sealed class SatelliteInspectRpcTests
{
    [Fact]
    public async Task The_hub_callback_completes_the_pending_inspection()
    {
        var spec = new RunSpec("acme-web", "sha256:old", new Dictionary<string, string>(), [], [], null, null, null, null);
        var registry = Substitute.For<ISatelliteConnectionRegistry>();
        registry.GetConnectionId("vm_1").Returns("conn");
        var proxy = Substitute.For<ISingleClientProxy>();
        var hubContext = Substitute.For<IHubContext<SatelliteHub>>();
        hubContext.Clients.Client("conn").Returns(proxy);
        var rpc = new SignalRSatelliteRpcClient(
            hubContext, registry, new ConfigurationBuilder().Build(), NullLogger<SignalRSatelliteRpcClient>.Instance);
        using var hub = new SatelliteHub(null!, null!, null!, registry, rpc, NullLogger<SatelliteHub>.Instance);
        proxy.SendCoreAsync("InspectContainer", Arg.Any<object?[]>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var request = (InspectContainerRequest)call.Arg<object?[]>()[0]!;
            request.ContainerNameOrId.Should().Be("acme-web");
            return hub.InspectContainerResponse(new InspectContainerResponse(request.CorrelationId, spec));
        });

        (await rpc.SendInspectContainerAsync("vm_1", "acme-web", CancellationToken.None)).Should().BeSameAs(spec);
    }
}
