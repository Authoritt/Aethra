using System.Collections.Concurrent;
using Aethra.Modules.Vms.Authentication;
using Aethra.Modules.Vms.Domain;
using Aethra.Modules.Vms.Infrastructure;
using Aethra.Modules.Vms.Infrastructure.Connectivity;
using Aethra.Modules.Vms.Infrastructure.Lookups;
using Aethra.Modules.Vms.Presentation;
using Aethra.Shared.Contracts.Containers;
using Aethra.Shared.Contracts.Vms;
using Aethra.Shared.Infrastructure.Outbox;
using Aethra.Shared.Kernel.Domain;
using Aethra.Shared.Kernel.Primitives;
using Aethra.Shared.Kernel.Time;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Aethra.Modules.Vms.Tests;

/// <summary>
/// Issue #19: una VM cuyo satélite moría seguía Connected para siempre. Ejercita el hub REAL por
/// SignalR: el defecto del cierre (guardar con un token que SignalR ya canceló) no existe en un doble.
/// </summary>
public sealed class SatelliteHeartbeatTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(SatelliteHeartbeatOptions.DefaultTimeoutSeconds);

    private readonly MutableClock _clock = new(Start);
    private readonly InMemoryRegistry _registry = new();
    private readonly CapturingBus _bus = new();
    private WebApplication _app = null!;
    private string _token = null!;
    private VmId _vmId;

    public async Task InitializeAsync()
    {
        var database = Guid.NewGuid().ToString("N");
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddDbContext<VmsDbContext>(o => o.UseInMemoryDatabase(database));
        builder.Services.AddSingleton<IClock>(_clock);
        builder.Services.AddSingleton<ISatelliteConnectionRegistry>(_registry);
        builder.Services.AddSingleton<IIntegrationEventBus>(_bus);
        builder.Services.AddSingleton<ISatelliteRpcCallbacks, NoRpcCallbacks>();
        builder.Services.AddScoped<ISatelliteAuthenticator, DbSatelliteAuthenticator>();
        builder.Services.AddAuthentication()
            .AddScheme<SatelliteTokenAuthOptions, SatelliteTokenAuthHandler>(SatelliteAuthSchemes.TokenHeader, _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSignalR();
        _app = builder.Build();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapSatelliteHub();

        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<VmsDbContext>();
            var (token, vm) = Vm.Register(Slug.Create("vm-1").Value, "VM One", Start);
            db.Vms.Add(vm);
            await db.SaveChangesAsync();
            (_token, _vmId) = (token, vm.Id);
        }
        await _app.StartAsync();
    }

    public async Task DisposeAsync() => await _app.DisposeAsync();

    [Fact]
    public async Task Clean_disconnect_is_persisted_and_announced()
    {
        await using var satellite = await ConnectAsync();
        (await StatusAsync()).Should().Be(VmStatus.Connected);

        await satellite.StopAsync();

        await EventuallyAsync(async () => await StatusAsync() == VmStatus.Disconnected);
        await EventuallyAsync(() => Task.FromResult(_bus.Reasons.SequenceEqual(["client_closed"])));
    }

    [Fact]
    public async Task Late_close_of_a_replaced_connection_does_not_disconnect_the_vm()
    {
        await using var old = await ConnectAsync();
        var oldConnection = _registry.GetConnectionId(_vmId.ToString());
        await using var current = await ConnectAsync();

        await old.StopAsync();
        await EventuallyAsync(() => Task.FromResult(_registry.Unregistered.Contains(oldConnection!)));
        await Task.Delay(300);

        (await StatusAsync()).Should().Be(VmStatus.Connected);
        _bus.Reasons.Should().BeEmpty();
    }

    [Fact]
    public async Task Silence_within_the_grace_period_does_not_flap_the_status()
    {
        await using var satellite = await ConnectAsync();
        _clock.Advance(Timeout);

        await SweepAsync();

        (await StatusAsync()).Should().Be(VmStatus.Connected);
        _bus.Reasons.Should().BeEmpty();
    }

    [Fact]
    public async Task Heartbeat_loss_disconnects_once_and_a_new_heartbeat_recovers()
    {
        await using var satellite = await ConnectAsync();
        _clock.Advance(Timeout + TimeSpan.FromSeconds(1));

        await SweepAsync();
        await SweepAsync();

        (await StatusAsync()).Should().Be(VmStatus.Disconnected);
        _registry.IsConnected(_vmId.ToString()).Should().BeFalse("no puede seguir ofreciéndose como destino");
        _bus.Reasons.Should().Equal(SatelliteHeartbeatWatchdog.TimeoutReason);

        await satellite.InvokeAsync("ReportMetrics", Snapshot());

        (await StatusAsync()).Should().Be(VmStatus.Connected);
        _registry.IsConnected(_vmId.ToString()).Should().BeTrue();
        _bus.Events.OfType<SatelliteConnectedEvent>().Should().HaveCount(2, "el handshake y la recuperación");

        await SweepAsync();
        (await StatusAsync()).Should().Be(VmStatus.Connected);
    }

    [Fact]
    public async Task Close_after_a_heartbeat_timeout_is_not_announced_twice()
    {
        await using var satellite = await ConnectAsync();
        var connection = _registry.GetConnectionId(_vmId.ToString());
        _clock.Advance(Timeout + TimeSpan.FromSeconds(1));
        await SweepAsync();
        _registry.Unregistered.Clear();

        await satellite.StopAsync();
        await EventuallyAsync(() => Task.FromResult(_registry.Unregistered.Contains(connection!)));
        await Task.Delay(300);

        _bus.Reasons.Should().Equal(SatelliteHeartbeatWatchdog.TimeoutReason);
    }

    [Fact]
    public async Task Preview_pool_skips_disconnected_vms_while_another_is_available()
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<VmsDbContext>();
        var lost = Vm.Register(Slug.Create("lost").Value, "Lost", Start).Vm;
        lost.RecordConnected("h", "k", "c", 2, 1000, "1.0", Start);
        lost.RecordDisconnected(SatelliteHeartbeatWatchdog.TimeoutReason, Start);
        db.Vms.Add(lost);
        await db.SaveChangesAsync();
        var pool = new EfPreviewVmPool(db);

        (await pool.ListAvailableVmIdsAsync(default)).Should().Equal(_vmId.ToString());

        db.Vms.Remove(await db.Vms.SingleAsync(v => v.Id == _vmId));
        await db.SaveChangesAsync();
        (await pool.ListAvailableVmIdsAsync(default)).Should().Equal(lost.Id.ToString());
    }

    [Fact]
    public void Silent_vms_query_translates_to_postgresql()
    {
        var options = new DbContextOptionsBuilder<VmsDbContext>().UseNpgsql("Host=unused").Options;
        using var db = new VmsDbContext(options);

        SatelliteHeartbeatWatchdog.SilentSince(db, Start).ToQueryString()
            .Should().Contain("COALESCE").And.Contain("last_seen_at").And.Contain("last_connected_at");
    }

    [Theory]
    [InlineData(null, 90)]
    [InlineData("", 90)]
    [InlineData("abc", 90)]
    [InlineData("0", 90)]
    [InlineData("5", 45)]
    [InlineData("120", 120)]
    public void Timeout_ignores_garbage_and_never_goes_below_the_minimum(string? raw, int expectedSeconds)
    {
        new SatelliteHeartbeatOptions { HeartbeatTimeoutSeconds = raw }.ResolveTimeout()
            .Should().Be(TimeSpan.FromSeconds(expectedSeconds));
    }

    private async Task<HubConnection> ConnectAsync()
    {
        var connection = new HubConnectionBuilder()
            .WithUrl($"{_app.Urls.Single()}/hubs/satellite",
                o => o.AccessTokenProvider = () => Task.FromResult<string?>(_token))
            .Build();
        await connection.StartAsync();
        await connection.InvokeAsync("Handshake", new SatelliteHandshake("host", "6.1", "cpu", 4, 1000, "1.0"));
        return connection;
    }

    private Task SweepAsync() => new SatelliteHeartbeatWatchdog(
        _app.Services.GetRequiredService<IServiceScopeFactory>(), _registry, _clock,
        Options.Create(new SatelliteHeartbeatOptions()), NullLogger<SatelliteHeartbeatWatchdog>.Instance)
        .SweepAsync(CancellationToken.None);

    private async Task<VmStatus> StatusAsync()
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<VmsDbContext>();
        return (await db.Vms.AsNoTracking().SingleAsync(v => v.Id == _vmId)).Status;
    }

    private static VmMetricSnapshot Snapshot()
        => new(Start, 1, 1, 1, 1, 1, 1, 2, 0, 0, [], new NetworkSnapshot(0, 0, 0, 0), 1);

    private static async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 100; i++)
        {
            if (await condition())
            {
                return;
            }
            await Task.Delay(100);
        }
        throw new TimeoutException("La condición no se cumplió en 10 s.");
    }

    private sealed class MutableClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow { get; private set; } = now;
        public void Advance(TimeSpan by) => UtcNow += by;
    }

    private sealed class CapturingBus : IIntegrationEventBus
    {
        public ConcurrentQueue<IIntegrationEvent> Events { get; } = new();
        public IEnumerable<string> Reasons => Events.OfType<SatelliteDisconnectedEvent>().Select(e => e.Reason);

        public Task PublishAsync(IIntegrationEvent @event, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Events.Enqueue(@event);
            return Task.CompletedTask;
        }
    }

    private sealed class InMemoryRegistry : ISatelliteConnectionRegistry
    {
        private readonly ConcurrentDictionary<string, string> _connections = new();
        public ConcurrentBag<string> Unregistered { get; } = [];

        public void Register(string vmId, string connectionId) => _connections[vmId] = connectionId;

        public void Unregister(string vmId, string connectionId)
        {
            _connections.TryRemove(KeyValuePair.Create(vmId, connectionId));
            Unregistered.Add(connectionId);
        }

        public bool IsConnected(string vmId) => _connections.ContainsKey(vmId);
        public string? GetConnectionId(string vmId) => _connections.GetValueOrDefault(vmId);
        public IReadOnlyCollection<string> ConnectedVmIds => _connections.Keys.ToArray();
    }

    private sealed class NoRpcCallbacks : ISatelliteRpcCallbacks
    {
        public void CompleteRequest(string correlationId, object response) { }
        public void FailRequest(string correlationId, Exception error) { }
        public void PushLogChunk(LogChunk chunk) { }
        public void CompleteStream(string correlationId, Exception? error = null) { }
    }
}
