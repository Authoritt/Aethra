using Aethra.Modules.Monitoring.Domain;
using Aethra.Modules.Monitoring.Infrastructure;
using Aethra.Modules.Monitoring.UseCases;
using Aethra.Modules.Monitoring.UseCases.Queries;
using Aethra.Shared.Kernel.Primitives;
using Aethra.Shared.Kernel.Time;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;
using Monitor = Aethra.Modules.Monitoring.Domain.Monitor;

namespace Aethra.Modules.Monitoring.Tests;

/// <summary>
/// Issue #18: un monitor cuyo planificador se paró seguía viéndose verde. El status guarda lo que se
/// observó; la frescura dice si todavía cuenta, con un umbral derivado del intervalo del monitor.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed class MonitorFreshnessTests(PostgreSqlFixture postgres)
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(10);

    private static Monitor NewMonitor(string slug = "uptime", int interval = 60, int timeout = 5000)
        => Monitor.Create(Slug.Create(slug).Value, slug, $"https://{slug}.example.com/health", MonitorHttpMethod.GET,
            [200], interval, timeout, null, null, null, null, Now.AddDays(-1));

    private static Monitor Observed(string slug, MonitorStatus status, TimeSpan age)
    {
        var monitor = NewMonitor(slug);
        monitor.RecordCheck(MonitorCheck.Create(monitor.Id, Now - age, status, 200, 10, null, null));
        return monitor;
    }

    [Theory]
    [InlineData(MonitorStatus.Up)]
    [InlineData(MonitorStatus.Down)]
    public void Recent_observation_is_fresh_whatever_it_saw(MonitorStatus status)
    {
        var monitor = Observed("recent", status, TimeSpan.FromSeconds(65));

        monitor.FreshnessAt(Now, Tick).Should().Be(MonitorFreshness.Fresh);
        monitor.LastStatus.Should().Be(status);
    }

    [Theory]
    [InlineData(MonitorStatus.Up)]
    [InlineData(MonitorStatus.Down)]
    public void Old_observation_is_stale_and_keeps_the_last_status(MonitorStatus status)
    {
        var monitor = Observed("old", status, TimeSpan.FromHours(3));

        monitor.FreshnessAt(Now, Tick).Should().Be(MonitorFreshness.Stale);
        monitor.LastStatus.Should().Be(status, "obsoleto no es caído: lo último que se vio no se borra");
    }

    [Fact]
    public void Never_observed_is_not_stale_however_old_the_monitor_is()
    {
        NewMonitor().FreshnessAt(Now.AddYears(1), Tick).Should().Be(MonitorFreshness.NeverObserved);
    }

    [Theory]
    [InlineData(30, 5000, 10, 75)]
    [InlineData(60, 5000, 10, 135)]
    [InlineData(3600, 60000, 10, 7270)]
    [InlineData(60, 5000, 30, 155)]
    public void Threshold_comes_from_the_schedule_of_the_monitor(int interval, int timeout, int tickSec, int expectedSec)
    {
        var monitor = NewMonitor(interval: interval, timeout: timeout);
        var tick = TimeSpan.FromSeconds(tickSec);
        monitor.RecordCheck(MonitorCheck.Create(monitor.Id, Now, MonitorStatus.Up, 200, 10, null, null));

        monitor.StaleAfter(tick).Should().Be(TimeSpan.FromSeconds(expectedSec));
        monitor.FreshnessAt(Now.AddSeconds(expectedSec - 1), tick).Should().Be(MonitorFreshness.Fresh);
        monitor.FreshnessAt(Now.AddSeconds(expectedSec), tick).Should().Be(MonitorFreshness.Stale);
    }

    [Fact]
    public void Reading_uses_the_configured_worker_tick_and_counts_down()
    {
        var clock = new FixedClock(Now);
        var slowTick = new MonitorFreshnessClock(clock, Options.Create(new MonitorWorkerOptions { TickSeconds = "30" }));
        var monitor = Observed("counting", MonitorStatus.Up, TimeSpan.FromSeconds(100));

        var reading = slowTick.Read(monitor);

        reading.Should().Be(new MonitorFreshnessReading(MonitorFreshness.Fresh, StaleAfterSec: 155, StaleInSec: 55));
        slowTick.Read(Observed("gone", MonitorStatus.Up, TimeSpan.FromDays(1))).StaleInSec.Should().Be(0);
        slowTick.Read(NewMonitor()).StaleInSec.Should().BeNull();
    }

    [Fact]
    public async Task Overview_and_list_do_not_report_a_stale_monitor_as_up()
    {
        await using var db = new MonitoringDbContext(await postgres.CreateDatabaseOptionsAsync());
        await db.Database.MigrateAsync();
        var disabled = Observed("disabled", MonitorStatus.Up, TimeSpan.FromHours(3));
        disabled.Disable(Now);
        db.Monitors.AddRange(
            Observed("fresh-up", MonitorStatus.Up, TimeSpan.FromSeconds(30)),
            Observed("fresh-down", MonitorStatus.Down, TimeSpan.FromSeconds(30)),
            Observed("stale-up", MonitorStatus.Up, TimeSpan.FromHours(3)),
            Observed("stale-down", MonitorStatus.Down, TimeSpan.FromHours(3)),
            NewMonitor("never"),
            disabled);
        await db.SaveChangesAsync();
        var freshness = new MonitorFreshnessClock(new FixedClock(Now), Options.Create(new MonitorWorkerOptions()));

        var overview = (await new GetMonitorSummaryHandler(db, freshness).Handle(new GetMonitorSummaryQuery(), default)).Value;

        overview.Should().BeEquivalentTo(new { Total = 6, Up = 1, Down = 1, Degraded = 0, Unknown = 1, Disabled = 1, Stale = 2 });

        (await SlugsAsync("Stale")).Should().Equal("stale-down", "stale-up");
        (await SlugsAsync("Up")).Should().Equal("disabled", "fresh-up");
        (await SlugsAsync("Down")).Should().Equal("fresh-down");
        (await SlugsAsync(null)).Should().HaveCount(6);

        async Task<IEnumerable<string>> SlugsAsync(string? status)
            => (await new ListMonitorsHandler(db, freshness).Handle(new ListMonitorsQuery(null, null, status, null), default))
                .Value.Select(m => m.Slug);
    }

    private sealed class FixedClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow => now;
    }
}
