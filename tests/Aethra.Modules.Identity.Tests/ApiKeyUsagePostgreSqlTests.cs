using System.Diagnostics;
using Aethra.Modules.Identity.Domain;
using Aethra.Modules.Identity.Infrastructure;
using Aethra.Modules.Identity.Infrastructure.Authentication;
using Aethra.Shared.Kernel.Time;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Xunit;

namespace Aethra.Modules.Identity.Tests;

/// <summary>
/// #90 — autenticar con API key no escribe en la BD: <c>last_used_at</c> se persiste por lotes.
/// Handler, módulo y PostgreSQL reales; un trigger cuenta cada UPDATE sobre <c>api_keys</c>.
/// </summary>
public sealed class ApiKeyUsagePostgreSqlTests(PostgreSql18Fixture postgres) : IClassFixture<PostgreSql18Fixture>
{
    private static readonly DateTimeOffset Start = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Sustained_traffic_writes_once_per_key_and_flush_not_once_per_request()
    {
        await using var env = await TestEnvironment.CreateAsync(postgres);
        var first = await env.AddKeyAsync("first");
        var second = await env.AddKeyAsync("second");

        const int requestsPerKey = 50;
        for (var i = 0; i < requestsPerKey; i++)
        {
            env.Clock.UtcNow = Start.AddSeconds(i);
            (await env.AuthenticateAsync(first.Secret)).Should().BeTrue();
            (await env.AuthenticateAsync(second.Secret)).Should().BeTrue();
        }
        // Margen para que una escritura suelta por petición (el defecto original) llegue a la BD.
        await Task.Delay(500);
        (await env.CountWritesAsync()).Should().Be(0, "autenticar no debe escribir en la BD");

        await env.Worker.FlushAsync(CancellationToken.None);

        (await env.CountWritesAsync()).Should().Be(2, "100 peticiones de 2 keys son 2 escrituras por volcado");
        var expected = Start.AddSeconds(requestsPerKey - 1);
        (await env.LastUsedAtAsync(first.Id)).Should().Be(expected);
        (await env.LastUsedAtAsync(second.Id)).Should().Be(expected);

        await env.Worker.FlushAsync(CancellationToken.None);
        (await env.CountWritesAsync()).Should().Be(2, "sin usos nuevos no hay nada que escribir");
    }

    [Fact]
    public async Task Running_worker_advances_last_used_at_within_the_configured_interval()
    {
        await using var env = await TestEnvironment.CreateAsync(postgres, flushSeconds: 1);
        var key = await env.AddKeyAsync("live");
        await env.Worker.StartAsync(CancellationToken.None);

        (await env.AuthenticateAsync(key.Secret)).Should().BeTrue();

        var watch = Stopwatch.StartNew();
        while (await env.LastUsedAtAsync(key.Id) is null && watch.Elapsed < TimeSpan.FromSeconds(60))
        {
            await Task.Delay(100);
        }
        (await env.LastUsedAtAsync(key.Id)).Should().Be(Start);
        await env.Worker.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Slow_database_keeps_pending_work_bounded_and_does_not_delay_authentication()
    {
        await using var env = await TestEnvironment.CreateAsync(postgres);
        var key = await env.AddKeyAsync("slow");
        (await env.AuthenticateAsync(key.Secret)).Should().BeTrue();

        // SHARE deja leer (autenticar) y bloquea los UPDATE.
        await using var blocker = new NpgsqlConnection(env.ConnectionString);
        await blocker.OpenAsync();
        await using var tx = await blocker.BeginTransactionAsync();
        await ExecuteAsync(blocker, "LOCK TABLE identity.api_keys IN SHARE MODE", tx);

        var flush = env.Worker.FlushAsync(CancellationToken.None);
        for (var i = 1; i <= 10; i++)
        {
            env.Clock.UtcNow = Start.AddSeconds(i);
            (await env.AuthenticateAsync(key.Secret)).Should().BeTrue();
        }
        flush.IsCompleted.Should().BeFalse("el volcado sigue esperando a la BD");
        env.Recorder.PendingCount.Should().Be(1, "10 usos de una key se funden en una marca");

        await tx.RollbackAsync();
        await flush;
        await env.Worker.FlushAsync(CancellationToken.None);
        (await env.LastUsedAtAsync(key.Id)).Should().Be(Start.AddSeconds(10));
        (await env.CountWritesAsync()).Should().Be(2);
    }

    [Fact]
    public async Task Failed_flush_is_retried_without_losing_the_latest_use()
    {
        await using var env = await TestEnvironment.CreateAsync(postgres);
        var key = await env.AddKeyAsync("retry");
        (await env.AuthenticateAsync(key.Secret)).Should().BeTrue();

        await env.ExecuteAsync("ALTER TABLE identity.api_keys RENAME COLUMN last_used_at TO last_used_at_off");
        await env.Worker.FlushAsync(CancellationToken.None);
        env.Recorder.PendingCount.Should().Be(1);
        env.Recorder.Record(key.Id, Start.AddSeconds(-30));
        await env.ExecuteAsync("ALTER TABLE identity.api_keys RENAME COLUMN last_used_at_off TO last_used_at");

        await env.Worker.FlushAsync(CancellationToken.None);

        env.Recorder.PendingCount.Should().Be(0);
        (await env.LastUsedAtAsync(key.Id)).Should().Be(Start);
    }

    [Fact]
    public async Task Flush_never_moves_last_used_at_backwards()
    {
        await using var env = await TestEnvironment.CreateAsync(postgres);
        var key = await env.AddKeyAsync("replicas");
        env.Recorder.Record(key.Id, Start.AddMinutes(5));
        await env.Worker.FlushAsync(CancellationToken.None);

        // Otra réplica, con un uso anterior aún por volcar.
        env.Recorder.Record(key.Id, Start);
        await env.Worker.FlushAsync(CancellationToken.None);

        (await env.LastUsedAtAsync(key.Id)).Should().Be(Start.AddMinutes(5));
    }

    [Fact]
    public async Task Shutdown_drains_pending_uses_and_later_uses_start_no_work()
    {
        await using var env = await TestEnvironment.CreateAsync(postgres, flushSeconds: 3600);
        env.Worker.ShutdownFlushTimeout = TimeSpan.FromMinutes(1);
        var key = await env.AddKeyAsync("shutdown");
        await env.Worker.StartAsync(CancellationToken.None);
        (await env.AuthenticateAsync(key.Secret)).Should().BeTrue();

        await env.Worker.StopAsync(CancellationToken.None);

        (await env.LastUsedAtAsync(key.Id)).Should().Be(Start);
        (await env.CountWritesAsync()).Should().Be(1);

        (await env.AuthenticateAsync(key.Secret)).Should().BeTrue();
        await Task.Delay(500);
        (await env.CountWritesAsync()).Should().Be(1, "tras la parada no se lanzan escrituras");
    }

    [Fact]
    public async Task Shutdown_does_not_hang_when_the_database_is_blocked()
    {
        await using var env = await TestEnvironment.CreateAsync(postgres, flushSeconds: 3600);
        env.Worker.ShutdownFlushTimeout = TimeSpan.FromSeconds(1);
        var key = await env.AddKeyAsync("blocked");
        await env.Worker.StartAsync(CancellationToken.None);
        env.Recorder.Record(key.Id, Start);

        await using var blocker = new NpgsqlConnection(env.ConnectionString);
        await blocker.OpenAsync();
        await using var tx = await blocker.BeginTransactionAsync();
        await ExecuteAsync(blocker, "LOCK TABLE identity.api_keys IN SHARE MODE", tx);

        var stop = env.Worker.StopAsync(CancellationToken.None);
        var finished = await Task.WhenAny(stop, Task.Delay(TimeSpan.FromSeconds(25)));

        finished.Should().BeSameAs(stop);
        await stop;
        env.Recorder.PendingCount.Should().Be(1);
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, NpgsqlTransaction? tx = null)
    {
        await using var command = new NpgsqlCommand(sql, connection, tx);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class TestEnvironment : IAsyncDisposable
    {
        private readonly ServiceProvider _services;

        private TestEnvironment(ServiceProvider services, string connectionString, MutableClock clock)
        {
            _services = services;
            ConnectionString = connectionString;
            Clock = clock;
            Recorder = services.GetRequiredService<ApiKeyUsageRecorder>();
            Worker = services.GetServices<IHostedService>().OfType<ApiKeyUsageFlushWorker>().Single();
        }

        public string ConnectionString { get; }
        public MutableClock Clock { get; }
        public ApiKeyUsageRecorder Recorder { get; }
        public ApiKeyUsageFlushWorker Worker { get; }

        public static async Task<TestEnvironment> CreateAsync(PostgreSql18Fixture postgres, int flushSeconds = 60)
        {
            // El contenedor es exclusivo de esta clase y sus pruebas van en serie: comparten base y se
            // vacían las tablas, en vez de crear y migrar una base por prueba.
            var connectionString = postgres.ConnectionString;
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Aethra"] = connectionString,
                    ["Identity:ApiKeyLastUsedFlushSeconds"] = flushSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
                })
                .Build();
            var clock = new MutableClock { UtcNow = Start };
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDataProtection();
            services.AddSingleton<IClock>(clock);
            services.AddSingleton(TimeProvider.System);
            services.AddIdentityModule(configuration);
            services.AddAuthentication("ApiKey").AddAethraApiKeyAuth("ApiKey");
            var env = new TestEnvironment(services.BuildServiceProvider(), connectionString, clock);

            await using (var scope = env._services.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<IdentityDbContext>().Database.MigrateAsync();
            }
            await env.ExecuteAsync("""
                CREATE TABLE IF NOT EXISTS public.api_key_writes (id bigserial PRIMARY KEY);
                CREATE OR REPLACE FUNCTION public.count_api_key_write() RETURNS trigger LANGUAGE plpgsql AS
                $$ BEGIN INSERT INTO public.api_key_writes DEFAULT VALUES; RETURN NULL; END $$;
                CREATE OR REPLACE TRIGGER count_writes AFTER UPDATE ON identity.api_keys
                FOR EACH ROW EXECUTE FUNCTION public.count_api_key_write();
                TRUNCATE identity.api_keys, public.api_key_writes;
                """);
            return env;
        }

        public async Task<(ApiKeyId Id, string Secret)> AddKeyAsync(string name)
        {
            var secret = ApiKeyGenerator.Generate();
            await using var scope = _services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var key = ApiKey.Create(name, secret, ["vms:read"], Start,
                scope.ServiceProvider.GetRequiredService<IApiKeyHasher>());
            db.ApiKeys.Add(key);
            await db.SaveChangesAsync();
            return (key.Id, secret);
        }

        public async Task<bool> AuthenticateAsync(string secret)
        {
            await using var scope = _services.CreateAsyncScope();
            var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            http.Request.Headers.Authorization = $"Bearer {secret}";
            return (await http.AuthenticateAsync("ApiKey")).Succeeded;
        }

        public async Task<DateTimeOffset?> LastUsedAtAsync(ApiKeyId id)
        {
            await using var scope = _services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            return (await db.ApiKeys.AsNoTracking().SingleAsync(k => k.Id == id)).LastUsedAt;
        }

        public async Task<long> CountWritesAsync()
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT count(*) FROM public.api_key_writes", connection);
            return (long)(await command.ExecuteScalarAsync())!;
        }

        public async Task ExecuteAsync(string sql)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await ApiKeyUsagePostgreSqlTests.ExecuteAsync(connection, sql);
        }

        public ValueTask DisposeAsync() => _services.DisposeAsync();
    }

    private sealed class MutableClock : IClock
    {
        public DateTimeOffset UtcNow { get; set; }
    }
}
