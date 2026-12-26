using System.Text;
using Aethra.Modules.Cloudflare.Application.Dtos;
using Aethra.Modules.Cloudflare.Domain;
using Aethra.Modules.Cloudflare.Infrastructure;
using Aethra.Modules.Cloudflare.Infrastructure.Cloudflare;
using Aethra.Modules.Cloudflare.Infrastructure.Sync;
using Aethra.Modules.Cloudflare.UseCases.DnsRecords.Commands;
using Aethra.Modules.Cloudflare.UseCases.DnsRecords.Queries;
using Aethra.Modules.Cloudflare.UseCases.Zones.Commands;
using Aethra.Shared.Kernel.Results;
using Aethra.Shared.Kernel.Time;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Aethra.Modules.Cloudflare.Tests;

/// <summary>
/// Issue #62: fallos inyectados entre la llamada a Cloudflare y el guardado local. Con PostgreSQL real y las
/// migraciones del módulo, porque la garantía depende de lo que queda escrito en la base.
/// </summary>
public sealed class DnsMutationRecoveryPostgreSqlTests(CloudflarePostgreSqlFixture postgres)
    : IClassFixture<CloudflarePostgreSqlFixture>
{
    private const string Host = "app.example.com";

    [Fact]
    public async Task Create_whose_save_failed_is_adopted_after_restart_without_a_duplicate()
    {
        await using var host = await TestHost.CreateAsync(postgres);
        host.Api.AfterMutation = () => host.Saves.Fail = true;

        var result = await host.CreateAsync();

        result.Error.Code.Should().Be("cloudflare.sync_pending");
        host.Api.Records.Should().ContainSingle();
        (await host.ListAsync()).Should().ContainSingle().Which.Should().Match<DnsRecordDto>(
            r => r.SyncStatus == "pending" && r.PendingOperation == "create" && r.ExternalRecordId == null);

        host.Restart();
        await host.ReconcileAsync();
        (await host.ListAsync()).Single().SyncStatus.Should().Be("pending", "la reserva sigue vigente");

        host.Clock.Advance(DnsRecordSynchronizer.Lease);
        await host.ReconcileAsync();

        host.Api.Records.Should().ContainSingle();
        host.Api.Creates.Should().Be(1);
        (await host.ListAsync()).Should().ContainSingle().Which.Should().Match<DnsRecordDto>(
            r => r.SyncStatus == "synced" && r.ExternalRecordId == host.Api.Records.Single().Id);
    }

    [Fact]
    public async Task Update_whose_save_failed_converges_after_restart()
    {
        await using var host = await TestHost.CreateAsync(postgres);
        var id = (await host.CreateAsync()).Value.Id;
        host.Api.AfterMutation = () => host.Saves.Fail = true;

        var result = await host.UpdateAsync(id, "10.0.0.2");

        result.Error.Code.Should().Be("cloudflare.sync_pending");
        (await host.ListAsync()).Single().Should().Match<DnsRecordDto>(
            r => r.SyncStatus == "pending" && r.PendingOperation == "update");

        host.Restart();
        host.Clock.Advance(DnsRecordSynchronizer.Lease);
        await host.ReconcileAsync();

        host.Api.Records.Single().Content.Should().Be("10.0.0.2");
        (await host.ListAsync()).Single().Should().Match<DnsRecordDto>(
            r => r.SyncStatus == "synced" && r.Content == "10.0.0.2");
    }

    [Fact]
    public async Task Delete_whose_save_failed_converges_after_restart()
    {
        await using var host = await TestHost.CreateAsync(postgres);
        var id = (await host.CreateAsync()).Value.Id;
        host.Api.AfterMutation = () => host.Saves.Fail = true;

        var result = await host.DeleteAsync(id);

        result.Error.Code.Should().Be("cloudflare.sync_pending");
        host.Api.Records.Should().BeEmpty();
        (await host.ListAsync()).Single().Should().Match<DnsRecordDto>(
            r => r.SyncStatus == "pending" && r.PendingOperation == "delete");

        host.Restart();
        host.Clock.Advance(DnsRecordSynchronizer.Lease);
        await host.ReconcileAsync();

        (await host.ListAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Timed_out_create_is_shown_as_failed_and_a_retry_does_not_duplicate_it(bool applied)
    {
        await using var host = await TestHost.CreateAsync(postgres);
        host.Api.FailWith(new TaskCanceledException("timeout"), applied);

        (await host.CreateAsync()).Error.Code.Should().Be("cloudflare.sync_pending");
        var failed = (await host.ListAsync()).Single();
        failed.SyncStatus.Should().Be("failed");
        failed.LastError.Should().NotBeNullOrEmpty();

        var retried = await host.CreateAsync();

        retried.IsSuccess.Should().BeTrue();
        retried.Value.Id.Should().Be(failed.Id);
        host.Api.Records.Should().ContainSingle();
        (await host.ListAsync()).Single().SyncStatus.Should().Be("synced");
    }

    [Fact]
    public async Task Create_already_in_flight_is_not_sent_twice()
    {
        await using var host = await TestHost.CreateAsync(postgres);
        Result<DnsRecordDto>? concurrent = null;
        host.Api.BeforeMutation = async () =>
        {
            host.Api.BeforeMutation = null;
            concurrent = await host.CreateAsync();
        };

        (await host.CreateAsync()).IsSuccess.Should().BeTrue();

        concurrent!.Value.Error.Code.Should().Be("cloudflare.record_sync_pending");
        host.Api.Creates.Should().Be(1);
    }

    [Fact]
    public async Task Rejected_mutations_leave_the_previous_state_untouched()
    {
        await using var host = await TestHost.CreateAsync(postgres);
        var rejection = new CloudflareApiException(400, 9005, "invalid content");

        host.Api.FailWith(rejection, applied: false);
        (await host.CreateAsync()).Error.Code.Should().Be("cloudflare.api_error");
        (await host.ListAsync()).Should().BeEmpty();

        var before = (await host.CreateAsync()).Value;
        host.Api.FailWith(rejection, applied: false);
        (await host.UpdateAsync(before.Id, "10.0.0.2")).Error.Code.Should().Be("cloudflare.api_error");
        host.Api.FailWith(rejection, applied: false);
        (await host.DeleteAsync(before.Id)).Error.Code.Should().Be("cloudflare.api_error");

        (await host.ListAsync()).Single().Should().Match<DnsRecordDto>(
            r => r.SyncStatus == "synced" && r.Content == before.Content && r.LastError == null);
    }

    [Fact]
    public async Task Nothing_is_sent_when_the_intention_cannot_be_saved()
    {
        await using var host = await TestHost.CreateAsync(postgres);
        host.Saves.Fail = true;

        await host.Invoking(h => h.CreateAsync()).Should().ThrowAsync<Exception>();

        host.Api.Records.Should().BeEmpty();
    }

    [Fact]
    public async Task Two_replicas_do_not_reconcile_the_same_record()
    {
        await using var host = await TestHost.CreateAsync(postgres);
        host.Api.FailWith(new CloudflareApiException(503, 0, "unavailable"), applied: false);
        await host.CreateAsync();
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        host.Api.BeforeMutation = async () =>
        {
            host.Api.BeforeMutation = null;
            await host.ReconcileAsync();
        };

        await host.ReconcileAsync();

        host.Api.Creates.Should().Be(1);
        (await host.ListAsync()).Single().SyncStatus.Should().Be("synced");
    }

    [Fact]
    public async Task Only_one_of_two_simultaneous_reservations_wins()
    {
        await using var host = await TestHost.CreateAsync(postgres);
        await host.AddInterruptedAsync(DnsSyncOperation.Create, null);

        var results = await host.ReserveFromTwoReplicasAsync();

        results.Select(r => r.IsSuccess).Should().BeEquivalentTo([true, false]);
    }

    [Fact]
    public async Task Failed_reconciliation_stays_visible_and_backs_off()
    {
        await using var host = await TestHost.CreateAsync(postgres);
        host.Api.FailAlways = new CloudflareApiException(403, 10000, "Authentication error");
        await host.AddInterruptedAsync(DnsSyncOperation.Create, null);

        await host.ReconcileAsync();
        await host.ReconcileAsync();

        host.Api.Calls.Should().Be(1, "el segundo intento espera al backoff");
        (await host.ListAsync()).Single().Should().Match<DnsRecordDto>(
            r => r.SyncStatus == "failed" && r.LastError!.Contains("Authentication error"));

        host.Api.FailAlways = null;
        host.Clock.Advance(TimeSpan.FromMinutes(15));
        await host.ReconcileAsync();
        (await host.ListAsync()).Single().SyncStatus.Should().Be("synced");
    }

    [Fact]
    public async Task Deleting_an_interrupted_create_also_removes_what_reached_cloudflare()
    {
        await using var host = await TestHost.CreateAsync(postgres);
        host.Api.FailWith(new TaskCanceledException("timeout"), applied: true);
        await host.CreateAsync();

        (await host.DeleteAsync((await host.ListAsync()).Single().Id)).IsSuccess.Should().BeTrue();

        host.Api.Records.Should().BeEmpty();
        (await host.ListAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Interrupted_update_of_a_record_gone_from_cloudflare_removes_the_local_copy()
    {
        await using var host = await TestHost.CreateAsync(postgres);
        await host.AddInterruptedAsync(DnsSyncOperation.Update, "gone");

        await host.ReconcileAsync();

        (await host.ListAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Zone_sync_adopts_an_interrupted_create_and_keeps_a_pending_delete()
    {
        await using var host = await TestHost.CreateAsync(postgres);
        host.Api.FailWith(new TaskCanceledException("timeout"), applied: true);
        await host.CreateAsync();

        (await host.SyncZoneAsync()).IsSuccess.Should().BeTrue();
        var adopted = (await host.ListAsync()).Should().ContainSingle().Subject;
        adopted.SyncStatus.Should().Be("synced");

        host.Api.FailWith(new TaskCanceledException("timeout"), applied: false);
        await host.DeleteAsync(adopted.Id);
        (await host.SyncZoneAsync()).IsSuccess.Should().BeTrue();

        (await host.ListAsync()).Single().PendingOperation.Should().Be("delete");
    }

    [Theory]
    [InlineData(DnsRecordType.TXT, "v=spf1 -all", "\"v=spf1 -all\"", true)]
    [InlineData(DnsRecordType.TXT, "Token", "token", false)]
    [InlineData(DnsRecordType.CNAME, "Target.example.com.", "target.example.com", true)]
    [InlineData(DnsRecordType.AAAA, "2001:db8:0:0::1", "2001:db8::1", true)]
    [InlineData(DnsRecordType.A, "10.0.0.1", "10.0.0.2", false)]
    public void Same_record_ignores_only_cloudflare_normalization(
        DnsRecordType type, string local, string remote, bool same)
        => DnsRecordSynchronizer.IsSameRecord(
                DnsRecord.Create(CloudflareZoneId.New(), type, Host, local, 1, false, null, TestHost.Start),
                new CloudflareDnsRecordInfo("r", type.ToString(), Host, remote, 1, false, null))
            .Should().Be(same);

    private sealed class TestHost : IAsyncDisposable
    {
        public static readonly DateTimeOffset Start = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

        private readonly ServiceProvider _services;
        private string _zoneId = "";

        private TestHost(string connectionString)
        {
            _services = new ServiceCollection()
                .AddDbContext<CloudflareDbContext>(o => o
                    .UseNpgsql(connectionString)
                    .AddInterceptors(Saves))
                .AddSingleton<ICloudflareApiClient>(Api)
                .AddSingleton<ICloudflareTokenCodec, PlainCodec>()
                .AddSingleton<IClock>(Clock)
                .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>))
                .AddScoped<DnsRecordSynchronizer>()
                .BuildServiceProvider();
        }

        public FakeCloudflare Api { get; } = new();
        public SaveFailures Saves { get; } = new();
        public FakeClock Clock { get; } = new(Start);

        public static async Task<TestHost> CreateAsync(CloudflarePostgreSqlFixture postgres)
        {
            var host = new TestHost(await postgres.CreateDatabaseAsync());
            await host.WithDbAsync(async db =>
            {
                var zone = CloudflareZone.Create("cf-zone", "example.com", "acct", Encoding.UTF8.GetBytes("tok"), Start);
                db.Zones.Add(zone);
                await db.SaveChangesAsync();
                host._zoneId = zone.Id.ToString();
                return 0;
            });
            return host;
        }

        /// <summary>El proceso vuelve con la base sana; solo sobrevive lo que quedó escrito.</summary>
        public void Restart()
        {
            Saves.Fail = false;
            Api.AfterMutation = null;
        }

        public Task<Result<DnsRecordDto>> CreateAsync() => InScopeAsync(s =>
            new CreateDnsRecordHandler(Db(s), Sync(s), Codec(s), Clock)
                .Handle(new CreateDnsRecordCommand(_zoneId, "A", Host, "10.0.0.1", 300, false, null), default));

        public Task<Result<DnsRecordDto>> UpdateAsync(string id, string content) => InScopeAsync(s =>
            new UpdateDnsRecordHandler(Db(s), Sync(s), Codec(s), Clock)
                .Handle(new UpdateDnsRecordCommand(id, content, null, null, null), default));

        public Task<Result> DeleteAsync(string id) => InScopeAsync(s =>
            new DeleteDnsRecordHandler(Db(s), Sync(s), Codec(s), Clock).Handle(new DeleteDnsRecordCommand(id), default));

        public Task<Result<CloudflareZoneDetailDto>> SyncZoneAsync() => InScopeAsync(s =>
            new SyncZoneHandler(Db(s), Api, Codec(s), Clock).Handle(new SyncZoneCommand(_zoneId), default));

        public async Task<IReadOnlyList<DnsRecordDto>> ListAsync() => (await InScopeAsync(s =>
            new ListDnsRecordsHandler(Db(s)).Handle(new ListDnsRecordsQuery(_zoneId), default))).Value;

        public Task ReconcileAsync() => new DnsReconciliationWorker(
            _services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<DnsReconciliationWorker>.Instance).ReconcileOnceAsync(default);

        /// <summary>Lo que deja un proceso que murió tras reservar la operación.</summary>
        public Task<int> AddInterruptedAsync(DnsSyncOperation operation, string? externalId) => WithDbAsync(async db =>
        {
            var zone = await db.Zones.SingleAsync();
            var record = DnsRecord.Create(zone.Id, DnsRecordType.A, Host, "10.0.0.1", 300, false, null, Clock.UtcNow);
            if (externalId is not null)
            {
                record.MarkSynced(externalId, Clock.UtcNow);
            }
            record.BeginSync(operation, Clock.UtcNow);
            db.DnsRecords.Add(record);
            return await db.SaveChangesAsync();
        });

        /// <summary>Las dos réplicas leen la fila antes de que ninguna la reserve.</summary>
        public Task<Result[]> ReserveFromTwoReplicasAsync() => InScopeAsync(a => InScopeAsync(async b =>
        {
            var first = await Db(a).DnsRecords.SingleAsync();
            var second = await Db(b).DnsRecords.SingleAsync();
            return new[]
            {
                await Sync(a).ReserveAsync(first, DnsSyncOperation.Create, default),
                await Sync(b).ReserveAsync(second, DnsSyncOperation.Create, default),
            };
        }));

        public ValueTask DisposeAsync() => _services.DisposeAsync();

        private Task<T> WithDbAsync<T>(Func<CloudflareDbContext, Task<T>> action) => InScopeAsync(s => action(Db(s)));

        private async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
        {
            await using var scope = _services.CreateAsyncScope();
            return await action(scope.ServiceProvider);
        }

        private static CloudflareDbContext Db(IServiceProvider s) => s.GetRequiredService<CloudflareDbContext>();
        private static DnsRecordSynchronizer Sync(IServiceProvider s) => s.GetRequiredService<DnsRecordSynchronizer>();
        private static ICloudflareTokenCodec Codec(IServiceProvider s) => s.GetRequiredService<ICloudflareTokenCodec>();
    }

    private sealed class FakeClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow { get; private set; } = now;
        public void Advance(TimeSpan by) => UtcNow += by;
    }

    private sealed class SaveFailures : SaveChangesInterceptor
    {
        public bool Fail { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
            => Fail ? throw new DbUpdateException("base no disponible") : ValueTask.FromResult(result);
    }

    private sealed class PlainCodec : ICloudflareTokenCodec
    {
        public byte[] Encode(string token) => Encoding.UTF8.GetBytes(token);
        public string Decode(byte[] cipher) => Encoding.UTF8.GetString(cipher);
    }

    /// <summary>Cloudflare con estado: un fallo puede llegar después de haber aplicado el cambio.</summary>
    private sealed class FakeCloudflare : ICloudflareApiClient
    {
        private (Exception Error, bool Applied)? _next;

        public List<CloudflareDnsRecordInfo> Records { get; } = [];
        public int Creates { get; private set; }
        public int Calls { get; private set; }
        public Exception? FailAlways { get; set; }
        public Func<Task>? BeforeMutation { get; set; }
        public Action? AfterMutation { get; set; }

        public void FailWith(Exception error, bool applied) => _next = (error, applied);

        public Task<IReadOnlyList<CloudflareDnsRecordInfo>> ListDnsRecordsAsync(string z, string t, CancellationToken c)
        {
            Calls++;
            return FailAlways is null
                ? Task.FromResult<IReadOnlyList<CloudflareDnsRecordInfo>>([.. Records])
                : throw FailAlways;
        }

        public async Task<string> CreateDnsRecordAsync(string z, string t, CreateDnsRecordRequest r, CancellationToken c)
        {
            var id = Guid.NewGuid().ToString("N");
            await MutateAsync(() =>
            {
                Creates++;
                Records.Add(new CloudflareDnsRecordInfo(id, r.Type, r.Name, r.Content, r.Ttl, r.Proxied, r.Comment));
            });
            return id;
        }

        public Task UpdateDnsRecordAsync(string z, string e, string t, UpdateDnsRecordRequest r, CancellationToken c)
            => MutateAsync(() =>
            {
                var index = IndexOf(e);
                Records[index] = new CloudflareDnsRecordInfo(e, r.Type, r.Name, r.Content, r.Ttl, r.Proxied, r.Comment);
            });

        public Task DeleteDnsRecordAsync(string z, string e, string t, CancellationToken c)
            => MutateAsync(() => Records.RemoveAt(IndexOf(e)));

        public Task<CloudflareZoneInfo> GetZoneAsync(string z, string t, CancellationToken c)
            => Task.FromResult(new CloudflareZoneInfo(z, "example.com", "active", "acct"));

        public Task<IReadOnlyList<TunnelIngressRule>> GetTunnelIngressAsync(string a, string t, string k, CancellationToken c) => throw new NotSupportedException();
        public Task PutTunnelIngressAsync(string a, string t, string k, IReadOnlyList<TunnelIngressRule> i, CancellationToken c) => throw new NotSupportedException();
        public Task<string> GetTunnelConnectorTokenAsync(string a, string t, string k, CancellationToken c) => throw new NotSupportedException();

        private int IndexOf(string id)
        {
            var index = Records.FindIndex(r => r.Id == id);
            return index >= 0 ? index : throw new CloudflareApiException(404, 81044, "Record does not exist.");
        }

        private async Task MutateAsync(Action apply)
        {
            Calls++;
            if (FailAlways is not null)
            {
                throw FailAlways;
            }
            if (BeforeMutation is not null)
            {
                await BeforeMutation();
            }
            var failure = _next;
            _next = null;
            if (failure is null or { Applied: true })
            {
                apply();
                AfterMutation?.Invoke();
            }
            if (failure is not null)
            {
                throw failure.Value.Error;
            }
        }
    }
}

public sealed class CloudflarePostgreSqlFixture : IAsyncLifetime
{
    private const string Template = "cf_template";

    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder()
        .WithImage("postgres:18")
        .Build();

    /// <summary>Base nueva por prueba, clonada de una plantilla ya migrada.</summary>
    public async Task<string> CreateDatabaseAsync()
    {
        var database = $"cf_{Guid.NewGuid():N}";
        await ExecuteAsync($"CREATE DATABASE {database} TEMPLATE {Template}");
        return ConnectionStringFor(database);
    }

    public async Task InitializeAsync()
    {
        try
        {
            await _container.StartAsync();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                "PostgreSQL 18 test container could not start. " +
                "A running Docker-compatible container runtime is required for this test.",
                ex);
        }

        await ExecuteAsync($"CREATE DATABASE {Template}");
        await using var db = new CloudflareDbContext(new DbContextOptionsBuilder<CloudflareDbContext>()
            // Sin pool: una conexión abierta a la plantilla impediría clonarla.
            .UseNpgsql(
                new NpgsqlConnectionStringBuilder(ConnectionStringFor(Template)) { Pooling = false }.ConnectionString,
                n => n.MigrationsHistoryTable("__EFMigrationsHistory", "cloudflare"))
            .Options);
        await db.Database.MigrateAsync();
    }

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    private string ConnectionStringFor(string database)
        => new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Database = database }.ConnectionString;

    private async Task ExecuteAsync(string sql)
    {
        await using var admin = new NpgsqlConnection(_container.GetConnectionString());
        await admin.OpenAsync();
        await using var command = new NpgsqlCommand(sql, admin);
        await command.ExecuteNonQueryAsync();
    }
}
