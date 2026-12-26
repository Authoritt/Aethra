using Aethra.Satellite.Containers;
using Aethra.Shared.Contracts.Containers;
using Docker.DotNet.Models;
using FluentAssertions;
using Xunit;
using DockerPort = Docker.DotNet.Models.PortBinding;
using PortBinding = Aethra.Shared.Contracts.Containers.PortBinding;

namespace Aethra.Satellite.Tests;

/// <summary><c>gh#104</c> — la inspección se traduce al <see cref="RunSpec"/> que recrearía el contenedor.</summary>
public sealed class EffectiveRunSpecTests
{
    /// <summary>Recorte de una salida real de <c>podman container inspect</c> (6.1.2).</summary>
    private const string PodmanJson = """
        [{
          "Id": "e6a31a26", "Name": "acme-web",
          "Image": "8438e8b5ab615d591194c9d3d821b136841b6708c10827e867c06f2ca2e4d383",
          "ImageName": "docker.io/library/node:22-alpine",
          "Mounts": [
            { "Type": "volume", "Name": "acme-data", "Source": "/var/lib/containers/storage/volumes/acme-data/_data",
              "Destination": "/data", "Driver": "local", "Mode": "", "Options": ["nosuid"], "RW": false, "Propagation": "rprivate" },
            { "Type": "bind", "Source": "/srv/certs", "Destination": "/certs", "RW": true },
            { "Type": "tmpfs", "Source": "tmpfs", "Destination": "/run", "RW": true }
          ],
          "NetworkSettings": { "Networks": { "aethra-net": { "NetworkID": "aethra-net", "MacAddress": "" } } },
          "Config": {
            "Env": ["A=1", "MULTI=x=y", "EMPTY=", "PATH=/usr/bin"],
            "Cmd": ["node", "-e", "x y"],
            "Healthcheck": { "Test": ["CMD", "echo", "a b"], "StartPeriod": 5000000000, "Interval": 10000000000, "Timeout": 30000000000, "Retries": 3 }
          },
          "HostConfig": {
            "NetworkMode": "bridge",
            "PortBindings": {
              "25/tcp": [{ "HostIp": "0.0.0.0", "HostPort": "18925" }],
              "8080/tcp": [{ "HostIp": "127.0.0.1", "HostPort": "35449" }],
              "9000/udp": null
            },
            "RestartPolicy": { "Name": "unless-stopped", "MaximumRetryCount": 0 }
          }
        }]
        """;

    [Fact]
    public void Podman_inspection_is_read_in_full()
        => EffectiveRunSpec.FromPodman(PodmanJson).Should().BeEquivalentTo(new RunSpec(
            "acme-web", "8438e8b5ab615d591194c9d3d821b136841b6708c10827e867c06f2ca2e4d383",
            new Dictionary<string, string> { ["A"] = "1", ["MULTI"] = "x=y", ["EMPTY"] = "", ["PATH"] = "/usr/bin" },
            [new PortBinding(25, 18925, "tcp", "0.0.0.0"), new PortBinding(8080, 35449, "tcp", "127.0.0.1")],
            [new VolumeBinding("acme-data", "/data", true), new VolumeBinding("/srv/certs", "/certs", false)],
            ["node", "-e", "x y"],
            new HealthcheckSpec(["CMD", "echo", "a b"], 10, 3, 30, 5),
            "aethra-net", "unless-stopped"));

    [Theory]
    [InlineData("pasta")]
    [InlineData("podman")]
    public void A_podman_default_network_is_not_requested_by_name(string network)
        => EffectiveRunSpec.FromPodman(PodmanJson.Replace("aethra-net", network)).NetworkName.Should().BeNull();

    [Fact]
    public void Docker_inspection_is_read_in_full()
        => EffectiveRunSpec.FromDocker(DockerContainer()).Should().BeEquivalentTo(new RunSpec(
            "acme-web", "sha256:old",
            new Dictionary<string, string> { ["A"] = "x=y" },
            // Puerto efímero → null (Docker vuelve a asignar uno). Sin IP → todas las interfaces.
            [new PortBinding(8080, null, "tcp", "127.0.0.1"), new PortBinding(25, 25, "tcp", "0.0.0.0")],
            [new VolumeBinding("acme-data", "/data", false)],
            ["serve"],
            new HealthcheckSpec(["CMD-SHELL", "curl -f localhost"], 1, 3, null, 5),
            "aethra-net", "unless-stopped"));

    [Fact]
    public void A_docker_container_with_nothing_configured_keeps_the_image_defaults()
    {
        var container = DockerContainer();
        container.Config = new Config();
        container.HostConfig = new HostConfig { NetworkMode = "default" };
        container.Mounts = null;

        EffectiveRunSpec.FromDocker(container).Should().BeEquivalentTo(new RunSpec(
            "acme-web", "sha256:old", new Dictionary<string, string>(), [], [], null, null, null, null));
    }

    private static ContainerInspectResponse DockerContainer() => new()
    {
        Name = "/acme-web",
        Image = "sha256:old",
        Config = new Config
        {
            Env = ["A=x=y"],
            Cmd = ["serve"],
            Healthcheck = new HealthConfig
            {
                Test = ["CMD-SHELL", "curl -f localhost"],
                Interval = TimeSpan.FromMilliseconds(500),
                Retries = 3,
                StartPeriod = 5_000_000_000,
            },
        },
        HostConfig = new HostConfig
        {
            NetworkMode = "aethra-net",
            RestartPolicy = new RestartPolicy { Name = RestartPolicyKind.UnlessStopped },
            PortBindings = new Dictionary<string, IList<DockerPort>>
            {
                ["8080/tcp"] = [new DockerPort { HostIP = "127.0.0.1", HostPort = "" }],
                ["25/tcp"] = [new DockerPort { HostIP = "", HostPort = "25" }],
            },
        },
        Mounts = [new MountPoint { Type = "volume", Name = "acme-data", Source = "/var/lib/docker/x", Destination = "/data", RW = true }],
    };
}
