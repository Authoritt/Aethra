using Aethra.Modules.Metrics.Domain;
using Aethra.Modules.Metrics.Infrastructure;
using Aethra.Modules.Metrics.UseCases.Queries;
using Aethra.Shared.Contracts.Vms;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Aethra.Modules.Metrics.Tests;

/// <summary>
/// Issue #30: un snapshot ilegible no puede llegar al llamante con la misma forma que una VM que de
/// verdad no tiene contenedores.
/// </summary>
public sealed class GetVmContainersHandlerTests
{
    private const string VmId = "vm_1";
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Valid_empty_snapshot_returns_zero_containers_with_status_ok()
    {
        var (dto, logger) = await QueryAsync("[]");

        dto.SnapshotStatus.Should().Be(VmContainersSnapshotStatus.Ok);
        dto.Containers.Should().NotBeNull().And.BeEmpty();
        dto.Timestamp.Should().Be(Now);
        logger.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task Valid_populated_snapshot_returns_its_containers_running_first()
    {
        await using var db = NewDb();
        db.ContainerSnapshots.Add(ContainerSnapshotRecord.FromSnapshot(VmId, new ContainerListSnapshot(Now,
        [
            new ContainerInfo("id1", "a-stopped", "img:1", "Exited", "exited", Now, []),
            new ContainerInfo("id2", "b-running", "img:1", "Up", "running", Now, [8080]),
        ])));
        await db.SaveChangesAsync();

        var dto = await QueryAsync(db, new RecordingLogger());

        dto.SnapshotStatus.Should().Be(VmContainersSnapshotStatus.Ok);
        dto.Containers!.Select(c => c.Name).Should().Equal("b-running", "a-stopped");
    }

    [Theory]
    [InlineData("[{\"id\":\"id1\"")]          // truncado
    [InlineData("not json")]
    [InlineData("{\"containers\":[]}")]       // JSON válido con otra forma: lo único que jsonb deja guardar
    [InlineData("null")]
    [InlineData("[null]")]
    public async Task Corrupt_snapshot_is_reported_as_unknown_and_logged_with_the_vm(string json)
    {
        var (dto, logger) = await QueryAsync(json);

        dto.SnapshotStatus.Should().Be(VmContainersSnapshotStatus.Corrupt);
        dto.Containers.Should().BeNull("una lista vacía afirmaría que la VM no corre nada");
        dto.Timestamp.Should().Be(Now);
        logger.Warnings.Should().ContainSingle().Which.Should().Contain(VmId);
    }

    [Fact]
    public async Task Vm_without_any_snapshot_is_no_data()
    {
        await using var db = NewDb();

        var dto = await QueryAsync(db, new RecordingLogger());

        dto.SnapshotStatus.Should().Be(VmContainersSnapshotStatus.NoData);
        dto.Timestamp.Should().BeNull();
    }

    private static async Task<(VmContainersDto Dto, RecordingLogger Logger)> QueryAsync(string containersJson)
    {
        await using var db = NewDb();
        var record = ContainerSnapshotRecord.FromSnapshot(VmId, new ContainerListSnapshot(Now, []));
        db.ContainerSnapshots.Add(record);
        db.Entry(record).Property(r => r.ContainersJson).CurrentValue = containersJson;
        await db.SaveChangesAsync();

        var logger = new RecordingLogger();
        return (await QueryAsync(db, logger), logger);
    }

    private static async Task<VmContainersDto> QueryAsync(MetricsDbContext db, RecordingLogger logger)
    {
        var result = await new GetVmContainersHandler(db, logger)
            .Handle(new GetVmContainersQuery(VmId), CancellationToken.None);
        result.IsSuccess.Should().BeTrue();
        return result.Value;
    }

    private static MetricsDbContext NewDb()
        => new(new DbContextOptionsBuilder<MetricsDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);

    private sealed class RecordingLogger : ILogger<GetVmContainersHandler>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }
}
