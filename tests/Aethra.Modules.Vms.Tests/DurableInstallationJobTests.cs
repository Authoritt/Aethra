using System.Collections.Concurrent;
using Aethra.Modules.Vms.Domain;
using Aethra.Modules.Vms.Infrastructure;
using Aethra.Modules.Vms.Infrastructure.Provisioning;
using Aethra.Modules.Vms.Infrastructure.Security;
using Aethra.Modules.Vms.UseCases.Vms.Commands;
using Aethra.Shared.Contracts.Vms;
using Aethra.Shared.Kernel.Primitives;
using Aethra.Shared.Kernel.Results;
using Aethra.Shared.Kernel.Time;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Aethra.Modules.Vms.Tests;

/// <summary>
/// GH-68: una VM no puede quedar en <c>Installing</c> sin un trabajo durable que la respalde. Contra
/// PostgreSQL real, porque lo que se prueba (atomicidad, índice único parcial, toma concurrente y
/// arrendamiento) lo garantiza la base y no el proveedor en memoria.
/// </summary>
public sealed class DurableInstallationJobTests(VmsPostgreSqlFixture postgres) : IClassFixture<VmsPostgreSqlFixture>
{
    private const string Fingerprint = "SHA256:47DEQpj8HBSa+/TImW+5JCeuQeRkm5NMpJWZG3hSuFU";

    [Fact]
    public async Task Request_survives_a_restart_right_after_the_commit()
    {
        await using var host = await TestHost.CreateAsync(postgres);
        var vm = await host.SeedVmAsync();

        // El proceso que acepta la petición muere nada más confirmar: nunca tuvo dispatcher.
        (await host.AutoInstallAsync(vm.Id)).IsSuccess.Should().BeTrue();
        (await host.LoadAsync(vm.Id)).InstallStatus.Should().Be(InstallStatus.Installing);

        await using var restarted = host.Restart();
        (await restarted.RunNextAsync()).Should().BeTrue();

        var after = await restarted.LoadAsync(vm.Id);
        after.InstallStatus.Should().Be(InstallStatus.Installed);
        after.InstallLog.Should().Contain("install_completed");
        var call = restarted.Provisioner.Calls.Should().ContainSingle().Subject;
        call.Credentials.Value.Should().Be("pass123");
        call.Options.ExpectedHostKeyFingerprint.Should().Be(Fingerprint);
        after.Satellite.Token.Verify(call.Options.TokenPlaintext).Should()
            .BeTrue("la VM tiene que aceptar el token que se instaló en ella");
        (await restarted.RunNextAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Failure_to_store_the_job_leaves_the_vm_and_its_token_untouched()
    {
        await using var host = await TestHost.CreateAsync(postgres);
        var vm = await host.SeedVmAsync();
        await host.ExecuteAsync("ALTER TABLE vms.installation_jobs ADD CONSTRAINT boom CHECK (false)");

        var act = () => host.AutoInstallAsync(vm.Id);

        await act.Should().ThrowAsync<DbUpdateException>();
        var after = await host.LoadAsync(vm.Id);
        after.InstallStatus.Should().Be(InstallStatus.NotInstalled);
        after.SshCredentialsCipher.Should().BeNull();
        after.Satellite.Token.Hash.Should().Be(vm.Satellite.Token.Hash);
    }

    [Fact]
    public async Task Requesting_an_install_does_not_invalidate_the_current_token()
    {
        await using var host = await TestHost.CreateAsync(postgres);
        var vm = await host.SeedVmAsync();

        await host.AutoInstallAsync(vm.Id);

        (await host.LoadAsync(vm.Id)).Satellite.Token.Hash.Should().Be(vm.Satellite.Token.Hash);
    }

    [Fact]
    public async Task Repeating_the_request_does_not_schedule_a_second_install()
    {
        await using var host = await TestHost.CreateAsync(postgres);
        var vm = await host.SeedVmAsync();
        await host.AutoInstallAsync(vm.Id);

        var again = await host.AutoInstallAsync(vm.Id);
        var reinstall = await host.ReinstallAsync(vm.Id);

        again.Error.Code.Should().Be("vm.install_in_progress");
        // Sin huella fijada todavía, reinstall se rechaza antes; lo que importa es que no encola.
        reinstall.IsFailure.Should().BeTrue();
        (await host.JobsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task Concurrent_requests_schedule_exactly_one_install()
    {
        await using var host = await TestHost.CreateAsync(postgres);
        var vm = await host.SeedVmAsync();

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => host.AutoInstallAsync(vm.Id)));

        results.Count(r => r.IsSuccess).Should().Be(1);
        results.Where(r => r.IsFailure).Should().OnlyContain(r => r.Error.Code == "vm.install_in_progress");
        (await host.JobsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task A_finished_install_can_be_followed_by_another()
    {
        await using var host = await TestHost.CreateAsync(postgres);
        var vm = await host.SeedVmAsync();
        host.Provisioner.Behavior = (_, _) => Task.FromResult(new InstallResult(false, "runtime_missing", "x", ""));
        await host.AutoInstallAsync(vm.Id);
        await host.RunNextAsync();
        (await host.LoadAsync(vm.Id)).InstallStatus.Should().Be(InstallStatus.Failed);

        host.Provisioner.Behavior = Succeed;
        (await host.AutoInstallAsync(vm.Id)).IsSuccess.Should().BeTrue();
        await host.RunNextAsync();

        (await host.LoadAsync(vm.Id)).InstallStatus.Should().Be(InstallStatus.Installed);
        // La huella verificada queda fijada, así que reinstall ya no necesita que se la den.
        (await host.ReinstallAsync(vm.Id)).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task Crash_while_installing_is_resumed_once_the_lease_expires()
    {
        await using var host = await TestHost.CreateAsync(postgres);
        var vm = await host.SeedVmAsync();
        await host.AutoInstallAsync(vm.Id);
        await host.SimulateCrashDuringInstallAsync(vm.Id);

        (await host.RunNextAsync()).Should().BeFalse("otro proceso puede seguir vivo hasta que caduque");

        host.Clock.UtcNow += InstallationDispatcher.Lease + TimeSpan.FromSeconds(1);
        (await host.RunNextAsync()).Should().BeTrue();

        var after = await host.LoadAsync(vm.Id);
        after.InstallStatus.Should().Be(InstallStatus.Installed);
        after.InstallLog.Should().Contain("install_resumed attempt=2");
        (await host.JobsAsync()).Single().Status.Should().Be(InstallationJobStatus.Succeeded);
    }

    [Fact]
    public async Task Install_that_never_finishes_ends_as_failed_instead_of_installing_forever()
    {
        await using var host = await TestHost.CreateAsync(postgres);
        var vm = await host.SeedVmAsync();
        await host.AutoInstallAsync(vm.Id);
        for (var i = 0; i < InstallationJob.MaxAttempts; i++)
        {
            await host.SimulateCrashDuringInstallAsync(vm.Id);
            host.Clock.UtcNow += InstallationDispatcher.Lease + TimeSpan.FromSeconds(1);
        }

        (await host.RunNextAsync()).Should().BeTrue();

        host.Provisioner.Calls.Should().BeEmpty();
        var after = await host.LoadAsync(vm.Id);
        after.InstallStatus.Should().Be(InstallStatus.Failed);
        after.InstallLog.Should().Contain("install_interrupted");
    }

    [Fact]
    public async Task Graceful_shutdown_releases_the_job_so_it_resumes_without_waiting()
    {
        await using var host = await TestHost.CreateAsync(postgres);
        var vm = await host.SeedVmAsync();
        await host.AutoInstallAsync(vm.Id);
        using var shutdown = new CancellationTokenSource();
        host.Provisioner.Behavior = async (_, ct) =>
        {
            await shutdown.CancelAsync();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("inalcanzable");
        };

        var act = () => host.RunNextAsync(shutdown.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();

        await using var restarted = host.Restart();
        (await restarted.RunNextAsync()).Should().BeTrue();
        (await restarted.LoadAsync(vm.Id)).InstallStatus.Should().Be(InstallStatus.Installed);
    }

    [Fact]
    public async Task Two_replicas_never_run_the_same_job()
    {
        await using var first = await TestHost.CreateAsync(postgres);
        await using var second = first.Restart();
        for (var i = 0; i < 10; i++)
        {
            await first.AutoInstallAsync((await first.SeedVmAsync()).Id);
        }

        async Task Drain(TestHost host)
        {
            while (await host.RunNextAsync()) { }
        }
        await Task.WhenAll(Drain(first), Drain(second));

        var installed = first.Provisioner.Calls.Concat(second.Provisioner.Calls).Select(c => c.VmId).ToList();
        installed.Should().HaveCount(10).And.OnlyHaveUniqueItems();
        (await first.JobsAsync()).Should().OnlyContain(j => j.Status == InstallationJobStatus.Succeeded);
    }

    [Fact]
    public async Task Worker_that_lost_its_lease_cannot_overwrite_the_result()
    {
        await using var host = await TestHost.CreateAsync(postgres);
        var vm = await host.SeedVmAsync();
        await host.AutoInstallAsync(vm.Id);
        host.Provisioner.Behavior = async (_, _) =>
        {
            // Mientras este intento sigue colgado, otra réplica retoma el trabajo.
            await host.ExecuteAsync("UPDATE vms.installation_jobs SET attempts = attempts + 1");
            return new InstallResult(false, "stale_worker", "resultado viejo", "");
        };

        (await host.RunNextAsync()).Should().BeTrue();

        var after = await host.LoadAsync(vm.Id);
        after.InstallStatus.Should().Be(InstallStatus.Installing);
        after.InstallLog.Should().NotContain("stale_worker");
        (await host.JobsAsync()).Single().Status.Should().Be(InstallationJobStatus.Running);
    }

    [Fact]
    public async Task Deleting_the_vm_discards_its_pending_job()
    {
        await using var host = await TestHost.CreateAsync(postgres);
        var vm = await host.SeedVmAsync();
        await host.AutoInstallAsync(vm.Id);

        await host.ExecuteAsync("DELETE FROM vms.vms");

        (await host.JobsAsync()).Should().BeEmpty();
        (await host.RunNextAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Migration_marks_installs_lost_with_the_old_queue_as_failed()
    {
        await using var host = await TestHost.CreateAsync(postgres, "VmSshHostKeyFingerprint");
        var stuck = await host.SeedVmAsync(vm => vm.BeginInstall(DateTimeOffset.UtcNow));
        var healthy = await host.SeedVmAsync(vm => vm.MarkInstalled(DateTimeOffset.UtcNow));

        await host.MigrateAsync(null);

        var after = await host.LoadAsync(stuck.Id);
        after.InstallStatus.Should().Be(InstallStatus.Failed);
        after.InstallLog.Split('\n').Should().HaveCount(2).And.Contain(l => l.Contains("install_interrupted"));
        (await host.LoadAsync(healthy.Id)).InstallStatus.Should().Be(InstallStatus.Installed);
        (await host.AutoInstallAsync(stuck.Id)).IsSuccess.Should().BeTrue();
    }

    private static Task<InstallResult> Succeed(ProvisionCall call, CancellationToken ct)
        => Task.FromResult(new InstallResult(true, null, null, "", call.Options.ExpectedHostKeyFingerprint));

    private sealed record ProvisionCall(string VmId, SshCredentials Credentials, InstallOptions Options);

    /// <summary>Un proceso del central: contenedor propio, sobre una base que puede compartir con otros.</summary>
    private sealed class TestHost : IAsyncDisposable
    {
        private readonly string _connectionString;
        private readonly ServiceProvider _provider;
        private readonly InstallationDispatcher _dispatcher;

        private TestHost(string connectionString, MutableClock clock)
        {
            _connectionString = connectionString;
            Clock = clock;
            var services = new ServiceCollection();
            services.AddDbContext<VmsDbContext>(o => o.UseNpgsql(connectionString, n =>
            {
                n.EnableRetryOnFailure(3, TimeSpan.FromSeconds(2), null);
                n.MigrationsHistoryTable("__EFMigrationsHistory", "vms");
            }));
            services.AddSingleton<IClock>(clock);
            services.AddSingleton<ISshCredentialsCodec, PlainCodec>();
            services.AddSingleton<IInstallProgressNotifier, SilentNotifier>();
            services.AddSingleton<ISshProvisioner>(Provisioner);
            _provider = services.BuildServiceProvider();
            _dispatcher = new InstallationDispatcher(_provider.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<InstallationDispatcher>.Instance);
        }

        public MutableClock Clock { get; }
        public FakeProvisioner Provisioner { get; } = new();

        public static async Task<TestHost> CreateAsync(VmsPostgreSqlFixture postgres, string? migration = null)
        {
            var host = new TestHost(await postgres.CreateDatabaseAsync(), new MutableClock());
            await host.MigrateAsync(migration);
            return host;
        }

        public TestHost Restart() => new(_connectionString, Clock);

        public async Task MigrateAsync(string? migration)
        {
            using var scope = _provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<VmsDbContext>();
            await db.GetService<IMigrator>().MigrateAsync(migration);
        }

        public async Task<Vm> SeedVmAsync(Action<Vm>? configure = null)
        {
            using var scope = _provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<VmsDbContext>();
            var slug = $"vm-{Guid.NewGuid():N}"[..20];
            var (_, vm) = Vm.Register(Slug.Create(slug).Value, slug, Clock.UtcNow, publicIp: "192.0.2.10");
            configure?.Invoke(vm);
            db.Vms.Add(vm);
            await db.SaveChangesAsync();
            return vm;
        }

        public async Task<Result<AutoInstallSatelliteResult>> AutoInstallAsync(VmId id)
        {
            using var scope = _provider.CreateScope();
            var sp = scope.ServiceProvider;
            var handler = new AutoInstallSatelliteHandler(sp.GetRequiredService<VmsDbContext>(), Clock,
                sp.GetRequiredService<ISshCredentialsCodec>(), new ConfigurationBuilder().Build());
            return await handler.Handle(new AutoInstallSatelliteCommand(id.ToString(),
                new SshCredentialsInput("192.0.2.10", 22, "root", "password", "pass123"),
                InstallContainerRuntime: false, ContainerRuntime: "docker",
                ExpectedHostKeyFingerprint: Fingerprint), CancellationToken.None);
        }

        public async Task<Result<AutoInstallSatelliteResult>> ReinstallAsync(VmId id)
        {
            using var scope = _provider.CreateScope();
            var handler = new ReinstallSatelliteHandler(scope.ServiceProvider.GetRequiredService<VmsDbContext>(),
                Clock, new ConfigurationBuilder().Build());
            return await handler.Handle(new ReinstallSatelliteCommand(id.ToString()), CancellationToken.None);
        }

        public Task<bool> RunNextAsync(CancellationToken ct = default) => _dispatcher.RunNextAsync(ct);

        /// <summary>Deja la fila como la deja un proceso muerto a mitad: tomada y sin cerrar.</summary>
        public async Task SimulateCrashDuringInstallAsync(VmId id)
        {
            using var scope = _provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<VmsDbContext>();
            var job = await db.InstallationJobs.SingleAsync(j => j.VmId == id);
            job.Claim(Clock.UtcNow, InstallationDispatcher.Lease);
            await db.SaveChangesAsync();
        }

        public async Task<Vm> LoadAsync(VmId id)
        {
            using var scope = _provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<VmsDbContext>();
            return await db.Vms.AsNoTracking().SingleAsync(v => v.Id == id);
        }

        public async Task<List<InstallationJob>> JobsAsync()
        {
            using var scope = _provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<VmsDbContext>();
            return await db.InstallationJobs.AsNoTracking().ToListAsync();
        }

        public async Task ExecuteAsync(string sql)
        {
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, conn);
            await cmd.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync()
        {
            _dispatcher.Dispose();
            await _provider.DisposeAsync();
        }
    }

    private sealed class FakeProvisioner : ISshProvisioner
    {
        public ConcurrentQueue<ProvisionCall> Calls { get; } = new();
        public Func<ProvisionCall, CancellationToken, Task<InstallResult>> Behavior { get; set; } = Succeed;

        public Task<InstallResult> InstallSatelliteAsync(string vmId, SshCredentials credentials,
            InstallOptions options, IProgress<string> progress, CancellationToken cancellationToken)
        {
            var call = new ProvisionCall(vmId, credentials, options);
            Calls.Enqueue(call);
            return Behavior(call, cancellationToken);
        }
    }

    private sealed class MutableClock : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
    }

    private sealed class PlainCodec : ISshCredentialsCodec
    {
        public byte[] Encode(SshCredentials creds) => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(creds);
        public SshCredentials Decode(byte[] cipher)
            => System.Text.Json.JsonSerializer.Deserialize<SshCredentials>(cipher)!;
    }

    private sealed class SilentNotifier : IInstallProgressNotifier
    {
        public Task PublishLogAsync(string vmId, string line, string level = "info",
            CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PublishStatusAsync(string vmId, string status, string? errorCode = null,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}

public sealed class VmsPostgreSqlFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder().WithImage("postgres:18").Build();

    public Task InitializeAsync() => _container.StartAsync();

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    public async Task<string> CreateDatabaseAsync()
    {
        var name = $"vms_{Guid.NewGuid():N}";
        await using var conn = new NpgsqlConnection(_container.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", conn);
        await cmd.ExecuteNonQueryAsync();
        return new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Database = name }.ConnectionString;
    }
}
