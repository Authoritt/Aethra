using System.Runtime.CompilerServices;
using Aethra.Modules.Vms.Domain;
using Aethra.Modules.Vms.Infrastructure;
using Aethra.Modules.Vms.Infrastructure.Provisioning;
using Aethra.Modules.Vms.Infrastructure.Security;
using Aethra.Modules.Vms.UseCases.Vms.Commands;
using Aethra.Modules.Vms.UseCases.Vms.Queries;
using Aethra.Shared.Contracts.Vms;
using Aethra.Shared.Kernel.Primitives;
using Aethra.Shared.Kernel.Time;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Aethra.Modules.Vms.Tests;

public sealed class SshHostKeyHandlerTests
{
    private const string PinnedFp = "SHA256:47DEQpj8HBSa+/TImW+5JCeuQeRkm5NMpJWZG3hSuFU";
    private const string NewRotatedFp = "SHA256:uD34F12345678901234567890123456789012345678";
    private const string DifferentFp = "SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    private static readonly HostKeyRotationOrigin InstallOrigin =
        HostKeyRotationOrigin.FromIds(null, "usr_1", HostKeyRotationOrigin.InstallSurface);

    private readonly FakeClock _clock = new(DateTimeOffset.UtcNow);
    private readonly FakeJobQueue _queue = new();
    private readonly FakeCodec _codec = new();
    private readonly IConfiguration _config = new ConfigurationBuilder().Build();

    private static VmsDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<VmsDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        return new VmsDbContext(options);
    }

    private static Vm SeedVm(VmsDbContext db, string name, string? pinnedFp = null, bool withSavedCreds = false)
    {
        var (token, vm) = Vm.Register(Slug.Create(name.ToLowerInvariant()).Value, name, DateTimeOffset.UtcNow,
            publicIp: "10.0.0.5");
        if (pinnedFp is not null)
        {
            vm.SetSshHostKeyFingerprint(pinnedFp, DateTimeOffset.UtcNow);
        }
        if (withSavedCreds)
        {
            vm.SetSshCredentials([1, 2, 3], DateTimeOffset.UtcNow);
        }
        db.Vms.Add(vm);
        db.SaveChanges();
        return vm;
    }

    [Fact]
    public async Task AutoInstall_without_expected_host_key_on_unpinned_vm_fails_with_validation_error()
    {
        using var db = CreateDb();
        var vm = SeedVm(db, "unpinned-vm", pinnedFp: null);

        var handler = new AutoInstallSatelliteHandler(db, _clock, _codec, _queue, _config);
        var creds = new SshCredentialsInput("10.0.0.5", 22, "root", "password", "pass123");
        var cmd = new AutoInstallSatelliteCommand(vm.Id.ToString(), creds, false, "docker");

        var result = await handler.Handle(cmd, CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.Error.Code.Should().Be("ssh.host_key_required");
        _queue.EnqueuedJobs.Should().BeEmpty();
    }

    [Fact]
    public async Task AutoInstall_with_expected_host_key_on_unpinned_vm_succeeds_and_enqueues_job()
    {
        using var db = CreateDb();
        var vm = SeedVm(db, "unpinned-vm-2", pinnedFp: null);

        var handler = new AutoInstallSatelliteHandler(db, _clock, _codec, _queue, _config);
        var creds = new SshCredentialsInput("10.0.0.5", 22, "root", "password", "pass123");
        var cmd = new AutoInstallSatelliteCommand(
            VmId: vm.Id.ToString(),
            Credentials: creds,
            InstallContainerRuntime: false,
            ContainerRuntime: "docker",
            DryRun: false,
            ExpectedHostKeyFingerprint: PinnedFp);

        var result = await handler.Handle(cmd, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value.Status.Should().Be("Installing");

        _queue.EnqueuedJobs.Should().ContainSingle();
        _queue.EnqueuedJobs[0].Options.ExpectedHostKeyFingerprint.Should().Be(PinnedFp);
    }

    [Fact]
    public async Task AutoInstall_with_mismatched_key_on_pinned_vm_without_rotate_flag_fails_with_conflict()
    {
        using var db = CreateDb();
        var vm = SeedVm(db, "pinned-vm", pinnedFp: PinnedFp);

        var handler = new AutoInstallSatelliteHandler(db, _clock, _codec, _queue, _config);
        var creds = new SshCredentialsInput("10.0.0.5", 22, "root", "password", "pass123");
        var cmd = new AutoInstallSatelliteCommand(
            VmId: vm.Id.ToString(),
            Credentials: creds,
            InstallContainerRuntime: false,
            ContainerRuntime: "docker",
            DryRun: false,
            ExpectedHostKeyFingerprint: DifferentFp);

        var result = await handler.Handle(cmd, CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.Error.Code.Should().Be("ssh.host_key_mismatch");
        (await db.SshHostKeyRotations.CountAsync()).Should().Be(0);
        _queue.EnqueuedJobs.Should().BeEmpty();
    }

    [Fact]
    public async Task AutoInstall_with_mismatched_key_on_pinned_vm_with_rotate_flag_succeeds_and_enqueues_with_new_key()
    {
        using var db = CreateDb();
        var vm = SeedVm(db, "pinned-vm-rotate", pinnedFp: PinnedFp);

        var handler = new AutoInstallSatelliteHandler(db, _clock, _codec, _queue, _config);
        var creds = new SshCredentialsInput("10.0.0.5", 22, "root", "password", "pass123");
        var cmd = new AutoInstallSatelliteCommand(
            VmId: vm.Id.ToString(),
            Credentials: creds,
            InstallContainerRuntime: false,
            ContainerRuntime: "docker",
            DryRun: false,
            ExpectedHostKeyFingerprint: NewRotatedFp,
            HostKeyRotation: InstallOrigin);

        var result = await handler.Handle(cmd, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        _queue.EnqueuedJobs.Should().ContainSingle();
        _queue.EnqueuedJobs[0].Options.ExpectedHostKeyFingerprint.Should().Be(NewRotatedFp);

        // GH-137: la rotación queda auditada y aplicada al aceptar la petición, no al terminar el install.
        db.ChangeTracker.Clear();
        (await db.Vms.SingleAsync()).SshHostKeyFingerprint.Should().Be(NewRotatedFp);
        var audit = await db.SshHostKeyRotations.SingleAsync();
        audit.VmId.Should().Be(vm.Id);
        audit.PreviousFingerprint.Should().Be(PinnedFp);
        audit.NewFingerprint.Should().Be(NewRotatedFp);
        audit.ActorType.Should().Be("user");
        audit.ActorId.Should().Be("usr_1");
        audit.Surface.Should().Be("install");
        audit.RotatedAt.Should().Be(_clock.UtcNow);
    }

    [Theory]
    [InlineData(true, NewRotatedFp)]
    [InlineData(false, PinnedFp)]
    public async Task AutoInstall_that_does_not_change_the_pin_writes_no_audit(bool dryRun, string expectedFp)
    {
        using var db = CreateDb();
        var vm = SeedVm(db, "no-rotation", pinnedFp: PinnedFp);
        var handler = new AutoInstallSatelliteHandler(db, _clock, _codec, _queue, _config);
        var cmd = new AutoInstallSatelliteCommand(vm.Id.ToString(),
            new SshCredentialsInput("10.0.0.5", 22, "root", "password", "pass123"), false, "docker",
            DryRun: dryRun, ExpectedHostKeyFingerprint: expectedFp, HostKeyRotation: InstallOrigin);

        (await handler.Handle(cmd, CancellationToken.None)).IsSuccess.Should().BeTrue();

        db.ChangeTracker.Clear();
        (await db.Vms.SingleAsync()).SshHostKeyFingerprint.Should().Be(PinnedFp);
        (await db.SshHostKeyRotations.CountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData(null, "SHA256:47DEQpj8HBSa+/TImW+5JCeuQeRkm5NMpJWZG3hSuFU")]
    [InlineData("SHA256:47DEQpj8HBSa+/TImW+5JCeuQeRkm5NMpJWZG3hSuFU", "SHA256:47DEQpj8HBSa+/TImW+5JCeuQeRkm5NMpJWZG3hSuFU")]
    [InlineData(DifferentFp, DifferentFp)]
    public async Task Finished_install_pins_the_first_key_but_never_replaces_one_already_trusted(
        string? pinnedWhenItFinishes, string expectedPin)
    {
        // El trabajo verificó PinnedFp; si entretanto el operador rotó a otra, terminar no la deshace.
        var dbName = Guid.NewGuid().ToString("N");
        var services = new ServiceCollection();
        services.AddDbContext<VmsDbContext>(o => o.UseInMemoryDatabase(dbName));
        services.AddSingleton<IClock>(_clock);
        services.AddSingleton<IInstallProgressNotifier, NullNotifier>();
        services.AddSingleton<ISshProvisioner>(new SucceedingProvisioner(PinnedFp));
        await using var sp = services.BuildServiceProvider();
        Vm vm;
        using (var scope = sp.CreateScope())
        {
            vm = SeedVm(scope.ServiceProvider.GetRequiredService<VmsDbContext>(), "install-end", pinnedWhenItFinishes);
        }
        var queue = new SingleJobQueue(new InstallationJob(vm.Id.ToString(),
            new InstallOptions("http://central", "token", "docker", false, PinnedFp),
            new SshCredentials("10.0.0.5", 22, "root", SshAuthMethod.Password, "pass123")));
        using var dispatcher = new InstallationDispatcher(queue, sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<InstallationDispatcher>.Instance);

        await dispatcher.StartAsync(CancellationToken.None);
        await dispatcher.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));

        using var check = sp.CreateScope();
        var saved = await check.ServiceProvider.GetRequiredService<VmsDbContext>().Vms.SingleAsync();
        saved.InstallStatus.Should().Be(InstallStatus.Installed);
        saved.SshHostKeyFingerprint.Should().Be(expectedPin);
    }

    [Fact]
    public async Task Reinstall_fails_if_vm_has_no_pinned_host_key()
    {
        using var db = CreateDb();
        var vm = SeedVm(db, "reinstall-unpinned", pinnedFp: null, withSavedCreds: true);

        var handler = new ReinstallSatelliteHandler(db, _clock, _codec, _queue, _config);
        var cmd = new ReinstallSatelliteCommand(vm.Id.ToString(), false, "docker");

        var result = await handler.Handle(cmd, CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.Error.Code.Should().Be("ssh.host_key_required");
        _queue.EnqueuedJobs.Should().BeEmpty();
    }

    [Fact]
    public async Task Reinstall_succeeds_and_uses_pinned_host_key()
    {
        using var db = CreateDb();
        var vm = SeedVm(db, "reinstall-pinned", pinnedFp: PinnedFp, withSavedCreds: true);

        var handler = new ReinstallSatelliteHandler(db, _clock, _codec, _queue, _config);
        var cmd = new ReinstallSatelliteCommand(vm.Id.ToString(), false, "docker");

        var result = await handler.Handle(cmd, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        _queue.EnqueuedJobs.Should().ContainSingle();
        _queue.EnqueuedJobs[0].Options.ExpectedHostKeyFingerprint.Should().Be(PinnedFp);
    }

    [Fact]
    public async Task RotateVmHostKey_updates_pinned_fingerprint_and_audit_log()
    {
        using var db = CreateDb();
        var vm = SeedVm(db, "vm-rotate", pinnedFp: PinnedFp);

        var handler = new RotateVmHostKeyHandler(db, _clock);
        var cmd = new RotateVmHostKeyCommand(vm.Id.ToString(), NewRotatedFp,
            HostKeyRotationOrigin.FromIds("apk_1", "apk_1", HostKeyRotationOrigin.McpSurface));

        var result = await handler.Handle(cmd, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value.SshHostKeyFingerprint.Should().Be(NewRotatedFp);

        var updatedVm = await db.Vms.FindAsync(vm.Id);
        updatedVm!.SshHostKeyFingerprint.Should().Be(NewRotatedFp);
        updatedVm.InstallLog.Should().Contain("host_key_rotated");

        // GH-137: repetir la misma huella no es una rotación; la auditoría sobrevive al siguiente install.
        (await handler.Handle(cmd, CancellationToken.None)).IsSuccess.Should().BeTrue();
        updatedVm.BeginInstall(_clock.UtcNow);
        await db.SaveChangesAsync();
        var audit = await new ListVmHostKeyRotationsHandler(db).Handle(
            new ListVmHostKeyRotationsQuery(vm.Id.ToString()), CancellationToken.None);
        audit.Value.Should().ContainSingle().Which.Should().Be(
            new HostKeyRotationDto(PinnedFp, NewRotatedFp, "api_key", "apk_1", "mcp", _clock.UtcNow));
    }

    [Theory]
    [InlineData("apk_1", "apk_1", "api_key", "apk_1")]
    [InlineData("", "usr_1", "user", "usr_1")]
    [InlineData(null, null, "bootstrap", null)]
    public void Rotation_origin_identifies_the_actor(string? apiKeyId, string? userId, string type, string? id)
    {
        HostKeyRotationOrigin.FromIds(apiKeyId, userId, "http").Should().Be(new HostKeyRotationOrigin(type, id, "http"));
    }

    [Fact]
    public async Task ProbeVmHostKey_returns_fingerprint_and_matches_pinned_key()
    {
        using var db = CreateDb();
        var vm = SeedVm(db, "vm-probe", pinnedFp: PinnedFp);

        var fakeProber = new FakeProber(new SshHostKeyProbeResult(true, "ssh-ed25519", PinnedFp, null, null));
        var handler = new ProbeVmHostKeyHandler(db, fakeProber, _codec);

        var query = new ProbeVmHostKeyQuery(VmId: vm.Id.ToString());
        var result = await handler.Handle(query, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value.Success.Should().BeTrue();
        result.Value.Fingerprint.Should().Be(PinnedFp);
        result.Value.MatchesPinned.Should().BeTrue();
        result.Value.PinnedFingerprint.Should().Be(PinnedFp);
    }

    [Fact]
    public async Task ProbeVmHostKey_detects_mismatch_against_pinned_key()
    {
        using var db = CreateDb();
        var vm = SeedVm(db, "vm-probe-mismatch", pinnedFp: PinnedFp);

        var fakeProber = new FakeProber(new SshHostKeyProbeResult(true, "ssh-ed25519", DifferentFp, null, null));
        var handler = new ProbeVmHostKeyHandler(db, fakeProber, _codec);

        var query = new ProbeVmHostKeyQuery(VmId: vm.Id.ToString());
        var result = await handler.Handle(query, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value.Success.Should().BeTrue();
        result.Value.Fingerprint.Should().Be(DifferentFp);
        result.Value.MatchesPinned.Should().BeFalse();
        result.Value.PinnedFingerprint.Should().Be(PinnedFp);
    }

    [Fact]
    public async Task ProbeVm_with_saved_credentials_probes_their_host_and_port_not_the_public_ip()
    {
        // La huella se fijo contra el endpoint de las credenciales (aqui un puerto no estandar):
        // sondear PublicIp:22 compararia contra otro servidor.
        using var db = CreateDb();
        var vm = SeedVm(db, "creds-vm", pinnedFp: PinnedFp, withSavedCreds: true);
        var prober = new RecordingProber(new SshHostKeyProbeResult(true, "ssh-ed25519", PinnedFp, null, null));
        var handler = new ProbeVmHostKeyHandler(db, prober, new NonStandardPortCodec());

        var result = await handler.Handle(new ProbeVmHostKeyQuery(VmId: vm.Id.ToString()), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        prober.Host.Should().Be("ssh.interno.example");
        prober.Port.Should().Be(2222);
        result.Value.Port.Should().Be(2222);
        result.Value.MatchesPinned.Should().BeTrue();
        result.Value.Warning.Should().Be(ProbeVmHostKeyHandler.TofuWarningNotice);
    }

    [Fact]
    public async Task ProbeVm_without_saved_credentials_probes_the_public_ip_on_port_22()
    {
        using var db = CreateDb();
        var vm = SeedVm(db, "no-creds-vm", pinnedFp: PinnedFp, withSavedCreds: false);
        var prober = new RecordingProber(new SshHostKeyProbeResult(true, "ssh-ed25519", PinnedFp, null, null));
        var handler = new ProbeVmHostKeyHandler(db, prober, new NonStandardPortCodec());

        var result = await handler.Handle(new ProbeVmHostKeyQuery(VmId: vm.Id.ToString()), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        prober.Host.Should().Be("10.0.0.5");
        prober.Port.Should().Be(22);
    }

    // =========================================================================
    // FAKES
    // =========================================================================

    private sealed class FakeClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow => now;
    }

    private sealed class FakeJobQueue : IInstallationJobQueue
    {
        public List<InstallationJob> EnqueuedJobs { get; } = [];

        public ValueTask EnqueueAsync(InstallationJob job, CancellationToken cancellationToken)
        {
            EnqueuedJobs.Add(job);
            return ValueTask.CompletedTask;
        }

        public IAsyncEnumerable<InstallationJob> ReadAllAsync(CancellationToken cancellationToken)
            => throw new NotImplementedException();
    }

    private sealed class SingleJobQueue(InstallationJob job) : IInstallationJobQueue
    {
        public ValueTask EnqueueAsync(InstallationJob j, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<InstallationJob> ReadAllAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield return job;
        }
    }

    private sealed class SucceedingProvisioner(string verifiedFingerprint) : ISshProvisioner
    {
        public Task<InstallResult> InstallSatelliteAsync(string vmId, SshCredentials creds, InstallOptions opts,
            IProgress<string> progress, CancellationToken ct)
            => Task.FromResult(new InstallResult(true, null, null, string.Empty, verifiedFingerprint));
    }

    private sealed class NullNotifier : IInstallProgressNotifier
    {
        public Task PublishLogAsync(string vmId, string line, string level, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public Task PublishStatusAsync(string vmId, string status, string? errorCode, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private sealed class FakeCodec : ISshCredentialsCodec
    {
        public byte[] Encode(SshCredentials creds) => [1, 2, 3];
        public SshCredentials Decode(byte[] cipher) => new("10.0.0.5", 22, "root", SshAuthMethod.Password, "pass123");
    }

    private sealed class NonStandardPortCodec : ISshCredentialsCodec
    {
        public byte[] Encode(SshCredentials creds) => [1, 2, 3];
        public SshCredentials Decode(byte[] cipher) => new("ssh.interno.example", 2222, "root", SshAuthMethod.Password, "pass123");
    }

    private sealed class RecordingProber(SshHostKeyProbeResult result) : ISshHostKeyProber
    {
        public string? Host { get; private set; }
        public int? Port { get; private set; }

        public Task<SshHostKeyProbeResult> ProbeAsync(string host, int port, CancellationToken ct)
        {
            Host = host;
            Port = port;
            return Task.FromResult(result);
        }
    }

    private sealed class FakeProber(SshHostKeyProbeResult result) : ISshHostKeyProber
    {
        public Task<SshHostKeyProbeResult> ProbeAsync(string host, int port, CancellationToken ct)
            => Task.FromResult(result);
    }
}
