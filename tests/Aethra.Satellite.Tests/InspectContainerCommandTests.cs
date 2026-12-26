using Aethra.Satellite.Containers;
using Aethra.Satellite.Storage;
using Aethra.Satellite.Workers;
using Aethra.Shared.Contracts.Containers;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Aethra.Satellite.Tests;

/// <summary>
/// <c>gh#104</c> — el comando <c>InspectContainer</c> sobre un SignalR de verdad: los nombres de los
/// métodos y el viaje del <see cref="RunSpec"/> por JSON no los comprueba el compilador.
/// </summary>
public sealed class InspectContainerCommandTests
{
    private static readonly RunSpec Spec = new(
        "acme-web", "sha256:old", new Dictionary<string, string> { ["A"] = "x=y" },
        [new PortBinding(8080, null, "tcp", "127.0.0.1")], [new VolumeBinding("data", "/data", true)],
        ["serve"], new HealthcheckSpec(["CMD", "true"], 10, 3, null, 5), "aethra-net", "unless-stopped");

    [Fact]
    public async Task The_effective_configuration_reaches_the_central_intact()
    {
        var runtime = Substitute.For<IContainerRuntime>();
        runtime.InspectContainerAsync("acme-web", Arg.Any<CancellationToken>()).Returns(Spec);

        var reply = await AskAsync(runtime);

        reply.Should().BeOfType<InspectContainerResponse>().Which.Should().BeEquivalentTo(
            new InspectContainerResponse("corr-1", Spec));
    }

    [Fact]
    public async Task A_runtime_failure_is_answered_instead_of_letting_the_central_time_out()
    {
        var runtime = Substitute.For<IContainerRuntime>();
        runtime.InspectContainerAsync("acme-web", Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("no such container"));

        (await AskAsync(runtime)).Should().BeOfType<string>().Which.Should().Contain("no such container");
    }

    private static async Task<object> AskAsync(IContainerRuntime runtime)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSignalR();
        builder.Services.AddSingleton<Inbox>();
        await using var app = builder.Build();
        app.MapHub<CentralHub>("/hub");
        await app.StartAsync();

        await using var connection = new HubConnectionBuilder().WithUrl(app.Urls.Single() + "/hub").Build();
        new SatelliteCommandHandler(
            runtime, Substitute.For<ISatelliteFileStore>(), NullLogger<SatelliteCommandHandler>.Instance,
            Options.Create(new SatelliteOptions())).Register(connection);
        await connection.StartAsync();

        await app.Services.GetRequiredService<IHubContext<CentralHub>>().Clients.All
            .SendAsync("InspectContainer", new InspectContainerRequest("corr-1", "acme-web"));
        return await app.Services.GetRequiredService<Inbox>().Reply.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private sealed class Inbox
    {
        public TaskCompletionSource<object> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class CentralHub(Inbox inbox) : Hub
    {
        public void InspectContainerResponse(InspectContainerResponse response) => inbox.Reply.TrySetResult(response);

        public void RpcFailed(string correlationId, string errorMessage) => inbox.Reply.TrySetResult(errorMessage);
    }
}
