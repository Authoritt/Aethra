using System.Text.Json;
using Aethra.Modules.Vms.Domain;
using Aethra.Modules.Vms.Infrastructure;
using Aethra.Modules.Vms.Infrastructure.Provisioning;
using Aethra.Modules.Vms.Infrastructure.Security;
using Aethra.Modules.Vms.UseCases.Vms.Commands;
using Aethra.Modules.Vms.UseCases.Vms.Queries;
using Aethra.Shared.Kernel.Errors;
using Aethra.Shared.Kernel.Primitives;
using Aethra.Shared.Kernel.Time;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Aethra.Modules.Vms.Tests;

/// <summary>
/// Issue #35: ninguna de las tres vías que escriben la URL del central en una VM remota puede caer en
/// localhost por falta de configuración, y el rechazo llega antes de tocar el token o la cola.
/// </summary>
public sealed class CentralPublicUrlTests
{
    private const string PinnedFp = "SHA256:47DEQpj8HBSa+/TImW+5JCeuQeRkm5NMpJWZG3hSuFU";

    public enum Flow
    {
        AutoInstall,
        DryRun,
        Reinstall,
        Script,
    }

    [Theory]
    [InlineData(Flow.AutoInstall)]
    [InlineData(Flow.DryRun)]
    [InlineData(Flow.Reinstall)]
    [InlineData(Flow.Script)]
    public async Task Without_a_central_url_the_flow_is_refused_and_the_vm_is_left_untouched(Flow flow)
    {
        await using var db = NewDb();
        var vm = SeedVm(db);
        var (tokenBefore, statusBefore) = (vm.Satellite.Token, vm.InstallStatus);
        var queue = new RecordingQueue();

        var (error, _) = await RunAsync(flow, db, vm, queue, Config());

        error!.Code.Should().Be("vm.central_url_not_configured");
        error.Message.Should().Contain("Aethra:CentralPublicUrl").And.Contain("Aethra__CentralPublicUrl");
        queue.Jobs.Should().BeEmpty();
        vm.Satellite.Token.Should().Be(tokenBefore, "el satélite que ya corre no puede perder su token por un error de configuración");
        vm.InstallStatus.Should().Be(statusBefore);
        db.ChangeTracker.HasChanges().Should().BeFalse();
    }

    [Theory]
    [InlineData(Flow.AutoInstall)]
    [InlineData(Flow.DryRun)]
    [InlineData(Flow.Reinstall)]
    [InlineData(Flow.Script)]
    public async Task With_a_reachable_url_the_flow_uses_it(Flow flow)
    {
        await using var db = NewDb();
        var vm = SeedVm(db);

        var (error, url) = await RunAsync(flow, db, vm, new RecordingQueue(), Config("https://aethra.example.com/"));

        error.Should().BeNull();
        url.Should().Contain("https://aethra.example.com").And.NotContain("localhost").And.NotContain(".com//");
    }

    [Theory]
    [InlineData("http://localhost:5000")]
    [InlineData("http://LOCALHOST")]
    [InlineData("http://localhost.:5000")]
    [InlineData("http://api.localhost")]
    [InlineData("http://127.0.0.1:5080")]
    [InlineData("http://127.8.9.1")]
    [InlineData("http://[::1]:5080")]
    [InlineData("http://[::ffff:127.0.0.1]")]
    [InlineData("http://0.0.0.0:5080")]
    [InlineData("http://[::]:5080")]
    public void A_url_that_means_the_vm_itself_needs_the_explicit_opt_in(string url)
    {
        CentralPublicUrl.Resolve(Config(url)).Error.Code.Should().Be("vm.central_url_loopback");
        CentralPublicUrl.Resolve(Config(url, allowLoopback: "false")).Error.Code.Should().Be("vm.central_url_loopback");
        CentralPublicUrl.Resolve(Config(url, allowLoopback: "true")).IsSuccess.Should().BeTrue();
    }

    [Theory]
    [InlineData("aethra.example.com")]
    [InlineData("/aethra")]
    [InlineData("ftp://aethra.example.com")]
    [InlineData("https://user:s3cret@aethra.example.com")]
    [InlineData("https://aethra.example.com/?a=1")]
    [InlineData("https://aethra.example.com/#x")]
    public void A_malformed_url_is_refused_without_echoing_it(string url)
    {
        var result = CentralPublicUrl.Resolve(Config(url));

        result.Error.Code.Should().Be("vm.central_url_invalid");
        result.Error.Message.Should().Contain("Aethra:CentralPublicUrl").And.NotContain("s3cret");
    }

    [Theory]
    [InlineData("https://aethra.example.com", "https://aethra.example.com")]
    [InlineData("  https://aethra.example.com/  ", "https://aethra.example.com")]
    [InlineData("http://10.0.0.4:5080", "http://10.0.0.4:5080")]
    [InlineData("https://example.com/aethra/", "https://example.com/aethra")]
    public void A_reachable_url_is_normalized(string url, string expected)
        => CentralPublicUrl.Resolve(Config(url)).Value.Should().Be(expected);

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    public void Shipped_settings_never_provide_a_fallback_whatever_the_environment_name(string environment)
    {
        // Hay producción corriendo como Development: solo el perfil local puede habilitar localhost.
        var api = Path.Combine(RepoRoot(), "apps", "api");
        var config = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(api, "appsettings.json"))
            .AddJsonFile(Path.Combine(api, $"appsettings.{environment}.json"), optional: true)
            .Build();

        CentralPublicUrl.Resolve(config).Error.Code.Should().Be("vm.central_url_not_configured");
    }

    [Theory]
    [InlineData("http")]
    [InlineData("https")]
    public void Local_launch_profiles_opt_in_to_localhost(string profile)
    {
        var path = Path.Combine(RepoRoot(), "apps", "api", "Properties", "launchSettings.json");
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        var environment = json.RootElement.GetProperty("profiles").GetProperty(profile)
            .GetProperty("environmentVariables").EnumerateObject()
            .Select(p => new KeyValuePair<string, string?>(p.Name.Replace("__", ":"), p.Value.GetString()));
        var config = new ConfigurationBuilder().AddInMemoryCollection(environment).Build();

        CentralPublicUrl.Resolve(config).Value.Should().Be("http://localhost:5080");
    }

    private static async Task<(Error? Error, string? Url)> RunAsync(
        Flow flow, VmsDbContext db, Vm vm, RecordingQueue queue, IConfiguration config)
    {
        var clock = new FixedClock();
        var codec = new StubCodec();
        var id = vm.Id.ToString();
        switch (flow)
        {
            case Flow.AutoInstall:
            case Flow.DryRun:
                var auto = await new AutoInstallSatelliteHandler(db, clock, codec, queue, config).Handle(
                    new AutoInstallSatelliteCommand(id, null, false, "docker", DryRun: flow == Flow.DryRun),
                    CancellationToken.None);
                return auto.IsFailure
                    ? (auto.Error, null)
                    : (null, flow == Flow.DryRun ? auto.Value.Script + auto.Value.Plan : queue.Jobs.Single().Options.CentralUrl);
            case Flow.Reinstall:
                var re = await new ReinstallSatelliteHandler(db, clock, codec, queue, config).Handle(
                    new ReinstallSatelliteCommand(id), CancellationToken.None);
                return re.IsFailure ? (re.Error, null) : (null, queue.Jobs.Single().Options.CentralUrl);
            default:
                var script = await new GetInstallScriptHandler(db, clock, config).Handle(
                    new GetInstallScriptQuery(id), CancellationToken.None);
                return script.IsFailure ? (script.Error, null) : (null, script.Value.Script);
        }
    }

    private static Vm SeedVm(VmsDbContext db)
    {
        var now = DateTimeOffset.UtcNow;
        var (_, vm) = Vm.Register(Slug.Create("vm-35").Value, "vm-35", now, publicIp: "10.0.0.5");
        vm.SetSshHostKeyFingerprint(PinnedFp, now);
        vm.SetSshCredentials([1, 2, 3], now);
        db.Vms.Add(vm);
        db.SaveChanges();
        return vm;
    }

    private static VmsDbContext NewDb()
        => new(new DbContextOptionsBuilder<VmsDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);

    private static IConfiguration Config(string? url = null, string? allowLoopback = null)
        => new ConfigurationBuilder().AddInMemoryCollection(
        [
            new(CentralPublicUrl.UrlKey, url),
            new(CentralPublicUrl.AllowLoopbackKey, allowLoopback),
        ]).Build();

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Aethra.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("No se encontró Aethra.slnx.");
    }

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = DateTimeOffset.UtcNow;
    }

    private sealed class StubCodec : ISshCredentialsCodec
    {
        public byte[] Encode(SshCredentials creds) => [1, 2, 3];
        public SshCredentials Decode(byte[] cipher) => new("10.0.0.5", 22, "root", SshAuthMethod.Password, "pass123");
    }

    private sealed class RecordingQueue : IInstallationJobQueue
    {
        public List<InstallationJob> Jobs { get; } = [];

        public ValueTask EnqueueAsync(InstallationJob job, CancellationToken cancellationToken)
        {
            Jobs.Add(job);
            return ValueTask.CompletedTask;
        }

        public IAsyncEnumerable<InstallationJob> ReadAllAsync(CancellationToken cancellationToken)
            => throw new NotImplementedException();
    }
}
