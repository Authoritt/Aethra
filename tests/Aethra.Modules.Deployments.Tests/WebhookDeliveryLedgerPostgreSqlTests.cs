using System.Text;
using Aethra.Modules.Deployments.Infrastructure;
using Aethra.Modules.Deployments.Infrastructure.Webhooks;
using Aethra.Modules.Deployments.Webhooks;
using Aethra.Shared.Kernel.Time;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Testcontainers.PostgreSql;
using Xunit;

namespace Aethra.Modules.Deployments.Tests;

/// <summary>PostgreSQL real con las migraciones del módulo: aquí decide la clave primaria, no el código.</summary>
public sealed class WebhookPostgreSqlFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder().WithImage("postgres:18").Build();

    public async Task InitializeAsync()
    {
        // Docker.DotNet da 100 ms para conectar al named pipe de Docker/Podman en Windows; con la máquina
        // cargada expira. Es transitorio: se reintenta.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await _container.StartAsync();
                break;
            }
            catch (TimeoutException) when (attempt < 10)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt));
            }
        }

        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();
    }

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    /// <summary>Cada contexto hace de réplica (o de proceso recién arrancado): no comparten memoria.</summary>
    public DeploymentsDbContext CreateDbContext() => new(Options());

    public DbContextOptions<DeploymentsDbContext> Options()
        => new DbContextOptionsBuilder<DeploymentsDbContext>()
            .UseNpgsql(_container.GetConnectionString(), npgsql =>
            {
                npgsql.EnableRetryOnFailure(3, TimeSpan.FromMilliseconds(50), errorCodesToAdd: null);
                npgsql.MigrationsHistoryTable("__EFMigrationsHistory", "deployments");
            })
            .Options;
}

/// <summary>OT-012 (H3) y #96 — entregas repetidas del webhook de git.</summary>
public sealed class WebhookDeliveryLedgerPostgreSqlTests(WebhookPostgreSqlFixture postgres)
    : IClassFixture<WebhookPostgreSqlFixture>
{
    private static readonly byte[] Body = Encoding.UTF8.GetBytes("{\"after\":\"abc\"}");
    private static readonly byte[] OtherBody = Encoding.UTF8.GetBytes("{\"after\":\"def\"}");

    private readonly ManualClock _clock = new();
    private readonly string _template = $"tpl_{Guid.NewGuid():N}";

    [Fact]
    public async Task The_same_delivery_is_recognised_by_another_replica_and_after_a_restart()
    {
        var first = await ClaimAsync("d1", Body);
        first.Status.Should().Be(WebhookDeliveryStatus.Fresh);
        (await ClaimAsync("d1", Body)).Status.Should().Be(WebhookDeliveryStatus.AlreadyReceived, "sigue en curso");

        await CompleteAsync(first.Id);

        (await ClaimAsync("d1", Body)).Status.Should().Be(WebhookDeliveryStatus.AlreadyReceived);
    }

    [Fact]
    public async Task Concurrent_requests_with_the_same_delivery_have_a_single_winner()
    {
        var claims = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() => ClaimAsync("d1", Body))));

        claims.Count(c => c.Status == WebhookDeliveryStatus.Fresh).Should().Be(1);
        claims.Count(c => c.Status == WebhookDeliveryStatus.AlreadyReceived).Should().Be(11);
    }

    [Theory]
    [InlineData("forged")]
    [InlineData(null)]
    [InlineData(" ")]
    public async Task A_known_body_under_another_delivery_id_is_a_replay(string? deliveryId)
    {
        await CompleteAsync((await ClaimAsync("d1", Body)).Id);

        (await ClaimAsync(deliveryId, Body)).Status.Should().Be(WebhookDeliveryStatus.Replay);
    }

    [Fact]
    public async Task A_known_delivery_id_with_another_body_is_a_replay_and_does_not_burn_that_body()
    {
        await CompleteAsync((await ClaimAsync("d1", Body)).Id);

        (await ClaimAsync("d1", OtherBody)).Status.Should().Be(WebhookDeliveryStatus.Replay);
        (await ClaimAsync("d2", OtherBody)).Status.Should().Be(WebhookDeliveryStatus.Fresh,
            "el intento rechazado no deja nada escrito");
    }

    [Fact]
    public async Task A_different_delivery_with_a_different_body_is_fresh()
    {
        await CompleteAsync((await ClaimAsync("d1", Body)).Id);

        (await ClaimAsync("d2", OtherBody)).Status.Should().Be(WebhookDeliveryStatus.Fresh);
    }

    [Fact]
    public async Task The_same_body_for_another_template_is_not_a_replay()
    {
        // G2 de OT-012: dos Templates del mismo repo+rama = dos webhooks con el MISMO cuerpo.
        await CompleteAsync((await ClaimAsync("d1", Body)).Id);

        (await ClaimAsync("d2", Body, _template + "b")).Status.Should().Be(WebhookDeliveryStatus.Fresh);
    }

    [Fact]
    public async Task A_released_delivery_can_be_retried()
    {
        await ReleaseAsync((await ClaimAsync("d1", Body)).Id);

        (await ClaimAsync("d1", Body)).Status.Should().Be(WebhookDeliveryStatus.Fresh);
    }

    [Fact]
    public async Task A_delivery_whose_process_died_can_be_redelivered_after_the_lease()
    {
        var dead = await ClaimAsync("d1", Body);
        _clock.UtcNow += EfWebhookDeliveryLedger.ProcessingLease + TimeSpan.FromSeconds(1);

        (await ClaimAsync("d1", Body)).Status.Should().Be(WebhookDeliveryStatus.Fresh);

        // El que se creía muerto no puede soltar la reserva del nuevo.
        await ReleaseAsync(dead.Id);
        (await ClaimAsync("d1", Body)).Status.Should().Be(WebhookDeliveryStatus.AlreadyReceived);
    }

    [Fact]
    public async Task A_completed_delivery_is_remembered_for_the_whole_retention_window()
    {
        await CompleteAsync((await ClaimAsync("d1", Body)).Id);

        _clock.UtcNow += EfWebhookDeliveryLedger.Retention - TimeSpan.FromMinutes(1);
        (await ClaimAsync("d1", Body)).Status.Should().Be(WebhookDeliveryStatus.AlreadyReceived);

        _clock.UtcNow += TimeSpan.FromMinutes(2);
        (await ClaimAsync("d1", Body)).Status.Should().Be(WebhookDeliveryStatus.Fresh);
    }

    [Fact]
    public async Task A_very_long_delivery_id_is_accepted()
    {
        var id = new string('x', 4000);
        (await ClaimAsync(id, Body)).Status.Should().Be(WebhookDeliveryStatus.Fresh);
        (await ClaimAsync(id, Body)).Status.Should().Be(WebhookDeliveryStatus.AlreadyReceived);
    }

    [Fact]
    public async Task The_retention_sweep_removes_only_expired_deliveries()
    {
        var expired = await ClaimAsync("d1", Body);
        _clock.UtcNow += EfWebhookDeliveryLedger.ProcessingLease + TimeSpan.FromSeconds(1);
        var live = await ClaimAsync("d2", OtherBody);

        await using var services = new ServiceCollection()
            .AddScoped(_ => postgres.CreateDbContext())
            .BuildServiceProvider();
        using var worker = new DeploymentsRetentionWorker(
            services.GetRequiredService<IServiceScopeFactory>(), _clock,
            Options.Create(new DeploymentsRetentionOptions { RetentionDays = 0 }),
            NullLogger<DeploymentsRetentionWorker>.Instance);
        await worker.PruneWebhookDeliveriesAsync(CancellationToken.None);

        await using var db = postgres.CreateDbContext();
        var claims = await db.WebhookDeliveries.Where(d => d.TemplateId == _template)
            .Select(d => d.ClaimId).Distinct().ToListAsync();
        claims.Should().Equal(live.Id);
        claims.Should().NotContain(expired.Id);
    }

    private async Task<WebhookDeliveryClaim> ClaimAsync(string? deliveryId, byte[] body, string? template = null)
    {
        await using var db = postgres.CreateDbContext();
        return await new EfWebhookDeliveryLedger(db, _clock)
            .ClaimAsync(template ?? _template, deliveryId, body, CancellationToken.None);
    }

    private async Task CompleteAsync(Guid claimId)
    {
        await using var db = postgres.CreateDbContext();
        await new EfWebhookDeliveryLedger(db, _clock).CompleteAsync(claimId);
    }

    private async Task ReleaseAsync(Guid claimId)
    {
        await using var db = postgres.CreateDbContext();
        await new EfWebhookDeliveryLedger(db, _clock).ReleaseAsync(claimId);
    }

    private sealed class ManualClock : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }
}
