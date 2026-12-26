using System.Globalization;
using System.Text.Json;
using Aethra.Shared.Contracts.Containers;
using Docker.DotNet.Models;
using PortBinding = Aethra.Shared.Contracts.Containers.PortBinding;

namespace Aethra.Satellite.Containers;

/// <summary>
/// <c>gh#104</c> — traduce la inspección de un contenedor al <see cref="RunSpec"/> que lo volvería a
/// crear igual, para que el central pueda restaurarlo tras un despliegue fallido.
///
/// <para>Cubre lo que <see cref="RunSpec"/> sabe expresar, que es todo lo que Aethra configura al crear
/// un contenedor. Lo añadido a mano (límites, capabilities, redes extra, montajes tmpfs) se pierde,
/// igual que se pierde en cualquier redespliegue.</para>
/// </summary>
public static class EffectiveRunSpec
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Redes que el runtime asigna por su cuenta: equivalen a no pedir ninguna.</summary>
    private static readonly HashSet<string> DefaultNetworks =
        new(StringComparer.Ordinal) { "default", "bridge", "podman", "pasta", "slirp4netns" };

    public static RunSpec FromDocker(ContainerInspectResponse container)
    {
        var config = container.Config;
        var host = container.HostConfig;
        return new RunSpec(
            ContainerName: container.Name.TrimStart('/'),
            ImageRef: container.Image,
            Env: ParseEnv(config.Env),
            Ports: [.. (host.PortBindings ?? new Dictionary<string, IList<global::Docker.DotNet.Models.PortBinding>>())
                .SelectMany(p => (p.Value ?? []).Select(b => ParsePort(p.Key, b.HostIP, b.HostPort)))],
            Volumes: [.. (container.Mounts ?? [])
                .Select(m => ParseMount(m.Type, m.Name, m.Source, m.Destination, m.RW))
                .OfType<VolumeBinding>()],
            Command: config.Cmd is { Count: > 0 } cmd ? [.. cmd] : null,
            Healthcheck: config.Healthcheck is { Test.Count: > 0 } hc
                ? new HealthcheckSpec(
                    [.. hc.Test],
                    Seconds(hc.Interval),
                    (int)hc.Retries,
                    NullIfZero(Seconds(hc.Timeout)),
                    NullIfZero(Seconds(FromNanoseconds(hc.StartPeriod))))
                : null,
            NetworkName: NamedNetwork(host.NetworkMode),
            RestartPolicy: host.RestartPolicy?.Name switch
            {
                RestartPolicyKind.No => "no",
                RestartPolicyKind.Always => "always",
                RestartPolicyKind.OnFailure => "on-failure",
                RestartPolicyKind.UnlessStopped => "unless-stopped",
                _ => null,
            });
    }

    /// <param name="inspectJson">Salida de <c>podman container inspect</c>: un array con un elemento.</param>
    public static RunSpec FromPodman(string inspectJson)
    {
        var container = JsonSerializer.Deserialize<List<PodmanInspect>>(inspectJson, JsonOptions) is [var only]
            ? only
            : throw new InvalidOperationException("podman inspect no devolvió exactamente un contenedor.");
        var config = container.Config;
        var host = container.HostConfig;
        return new RunSpec(
            ContainerName: container.Name.TrimStart('/'),
            ImageRef: container.Image,
            Env: ParseEnv(config.Env),
            // Podman informa aquí el puerto YA asignado aunque se pidiera uno efímero, así que la
            // restauración lo fija. Quedó libre al retirar el contenedor.
            Ports: [.. (host.PortBindings ?? [])
                .SelectMany(p => (p.Value ?? []).Select(b => ParsePort(p.Key, b.HostIp, b.HostPort)))],
            Volumes: [.. (container.Mounts ?? [])
                .Select(m => ParseMount(m.Type, m.Name, m.Source, m.Destination, m.RW))
                .OfType<VolumeBinding>()],
            Command: config.Cmd is { Count: > 0 } ? config.Cmd : null,
            Healthcheck: config.Healthcheck is { Test.Count: > 0 } hc
                ? new HealthcheckSpec(
                    hc.Test,
                    Seconds(FromNanoseconds(hc.Interval)),
                    hc.Retries,
                    NullIfZero(Seconds(FromNanoseconds(hc.Timeout))),
                    NullIfZero(Seconds(FromNanoseconds(hc.StartPeriod))))
                : null,
            // NetworkMode vale "bridge" para cualquier red de usuario: el nombre está en Networks.
            NetworkName: (container.NetworkSettings?.Networks?.Keys ?? Enumerable.Empty<string>())
                .Select(NamedNetwork).FirstOrDefault(n => n is not null)
                ?? (host.NetworkMode is "host" or "none" ? host.NetworkMode : null),
            RestartPolicy: string.IsNullOrWhiteSpace(host.RestartPolicy?.Name) ? null : host.RestartPolicy.Name);
    }

    private static Dictionary<string, string> ParseEnv(IEnumerable<string>? entries)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in entries ?? [])
        {
            // El valor puede contener '=': solo separa el primero.
            var separator = entry.IndexOf('=', StringComparison.Ordinal);
            if (separator > 0)
            {
                env[entry[..separator]] = entry[(separator + 1)..];
            }
        }
        return env;
    }

    /// <param name="key"><c>8080/tcp</c>.</param>
    private static PortBinding ParsePort(string key, string? hostIp, string? hostPort)
    {
        var slash = key.IndexOf('/', StringComparison.Ordinal);
        return new PortBinding(
            int.Parse(slash < 0 ? key : key[..slash], CultureInfo.InvariantCulture),
            int.TryParse(hostPort, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port > 0 ? port : null,
            slash < 0 ? "tcp" : key[(slash + 1)..],
            // En el runtime, sin IP significa "todas las interfaces"; en RunSpec, loopback.
            string.IsNullOrWhiteSpace(hostIp) ? "0.0.0.0" : hostIp);
    }

    private static VolumeBinding? ParseMount(string? type, string? name, string? source, string? destination, bool writable)
        => (type, destination) switch
        {
            ("volume", not null) when !string.IsNullOrWhiteSpace(name) => new VolumeBinding(name, destination, !writable),
            ("bind", not null) when !string.IsNullOrWhiteSpace(source) => new VolumeBinding(source, destination, !writable),
            _ => null,
        };

    private static string? NamedNetwork(string? network)
        => string.IsNullOrWhiteSpace(network) || DefaultNetworks.Contains(network) ? null : network;

    private static TimeSpan FromNanoseconds(long nanoseconds) => TimeSpan.FromTicks(nanoseconds / 100);

    /// <summary>Redondea hacia arriba: 500 ms no puede acabar en 0, que significa "el valor por defecto".</summary>
    private static int Seconds(TimeSpan value) => (int)Math.Ceiling(value.TotalSeconds);

    private static int? NullIfZero(int value) => value > 0 ? value : null;

    /// <summary>Esquema parcial de <c>podman container inspect</c>.</summary>
    private sealed record PodmanInspect(
        string Name, string Image, PodmanConfig Config, PodmanHostConfig HostConfig,
        List<PodmanMount>? Mounts, PodmanNetworkSettings? NetworkSettings);

    private sealed record PodmanConfig(List<string>? Env, List<string>? Cmd, PodmanHealthcheck? Healthcheck);

    private sealed record PodmanHealthcheck(
        List<string>? Test, long Interval, long Timeout, long StartPeriod, int Retries);

    private sealed record PodmanHostConfig(
        string? NetworkMode, Dictionary<string, List<PodmanPort>?>? PortBindings, PodmanRestartPolicy? RestartPolicy);

    private sealed record PodmanPort(string? HostIp, string? HostPort);

    private sealed record PodmanRestartPolicy(string? Name);

    private sealed record PodmanMount(string? Type, string? Name, string? Source, string? Destination, bool RW);

    private sealed record PodmanNetworkSettings(Dictionary<string, JsonElement>? Networks);
}
