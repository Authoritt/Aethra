using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Aethra.Modules.Notifications.Domain;
using Aethra.Modules.Notifications.Infrastructure;
using Aethra.Modules.Notifications.Infrastructure.Dispatch;
using Aethra.Modules.Notifications.UseCases.Commands;
using Aethra.Shared.Kernel.Time;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Aethra.Modules.Notifications.Tests;

/// <summary>
/// Issue #64: el envío externo sale antes de que la base sepa el resultado. Con PostgreSQL real, porque la
/// reserva es un UPDATE condicional que el proveedor InMemory no soporta.
/// </summary>
public sealed class NotificationDispatcherPostgreSqlTests(NotificationsPostgreSqlFixture postgres)
    : IClassFixture<NotificationsPostgreSqlFixture>
{
    [Fact]
    public async Task Webhook_whose_outcome_was_lost_is_redelivered_once_with_the_same_idempotency_key()
    {
        await using var host = await TestHost.CreateAsync(postgres);
        var id = (await host.QueueAsync(NotificationChannelType.Webhook)).Single();
        host.Saves.FailAlways = true;

        await host.NewDispatcher().ProcessBatchAsync(default);

        host.Http.Requests.Should().ContainSingle();
        (await host.GetAsync(id)).Status.Should().Be(NotificationDeliveryStatus.Sending, "el intento en curso sobrevive a la caída");

        // Reinicio del proceso con la base sana: mientras dura la reserva no se reenvía.
        host.Saves.FailAlways = false;
        await host.NewDispatcher().ProcessBatchAsync(default);
        host.Http.Requests.Should().ContainSingle();

        host.Clock.Advance(NotificationDispatcher.SendLease);
        await host.NewDispatcher().ProcessBatchAsync(default);
        await host.NewDispatcher().ProcessBatchAsync(default);

        host.Http.Requests.Should().HaveCount(2);
        host.Http.Requests.Select(r => r.IdempotencyKey).Should().AllBe(id.ToString());
        var delivery = await host.GetAsync(id);
        delivery.Status.Should().Be(NotificationDeliveryStatus.Sent);
        delivery.Attempts.Should().Be(2);
    }

    [Fact]
    public async Task Channel_without_deduplication_ends_unknown_and_is_never_sent_again()
    {
        await using var host = await TestHost.CreateAsync(postgres);
        var id = (await host.QueueAsync(NotificationChannelType.Slack)).Single();
        host.Saves.FailAlways = true;
        await host.NewDispatcher().ProcessBatchAsync(default);
        host.Saves.FailAlways = false;

        host.Clock.Advance(NotificationDispatcher.SendLease);
        await host.NewDispatcher().ProcessBatchAsync(default);
        host.Clock.Advance(TimeSpan.FromDays(1));
        await host.NewDispatcher().ProcessBatchAsync(default);

        host.Http.Requests.Should().ContainSingle();
        var delivery = await host.GetAsync(id);
        delivery.Status.Should().Be(NotificationDeliveryStatus.Unknown);
        delivery.Error.Should().Contain("puede haberse entregado");
        delivery.NextAttemptAt.Should().BeNull();
    }

    [Fact]
    public async Task Failing_to_save_one_outcome_keeps_the_others_of_the_batch()
    {
        await using var host = await TestHost.CreateAsync(postgres);
        var ids = await host.QueueAsync(NotificationChannelType.Slack, count: 3);
        host.Saves.FailFor = ids[1];

        await host.NewDispatcher().ProcessBatchAsync(default);

        host.Http.Requests.Should().HaveCount(3);
        (await host.GetAsync(ids[0])).Status.Should().Be(NotificationDeliveryStatus.Sent);
        (await host.GetAsync(ids[1])).Status.Should().Be(NotificationDeliveryStatus.Sending);
        (await host.GetAsync(ids[2])).Status.Should().Be(NotificationDeliveryStatus.Sent);
    }

    [Fact]
    public async Task Transient_failure_saving_the_outcome_is_retried_without_sending_again()
    {
        await using var host = await TestHost.CreateAsync(postgres);
        var id = (await host.QueueAsync(NotificationChannelType.Slack)).Single();
        host.Saves.FailNext = 2;

        await host.NewDispatcher().ProcessBatchAsync(default);

        host.Http.Requests.Should().ContainSingle();
        var delivery = await host.GetAsync(id);
        delivery.Status.Should().Be(NotificationDeliveryStatus.Sent);
        delivery.Attempts.Should().Be(1);
        (await host.GetChannelAsync(delivery.ChannelId)).LastDeliveredAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Rejected_delivery_goes_back_to_pending_with_backoff()
    {
        await using var host = await TestHost.CreateAsync(postgres);
        var id = (await host.QueueAsync(NotificationChannelType.Webhook)).Single();
        host.Http.StatusCode = HttpStatusCode.InternalServerError;

        await host.NewDispatcher().ProcessBatchAsync(default);

        var delivery = await host.GetAsync(id);
        delivery.Status.Should().Be(NotificationDeliveryStatus.Pending);
        delivery.Attempts.Should().Be(1);
        delivery.NextAttemptAt.Should().BeAfter(host.Clock.UtcNow);
    }

    [Fact]
    public async Task Delivery_to_a_missing_channel_fails_permanently_without_sending()
    {
        await using var host = await TestHost.CreateAsync(postgres);
        var id = await host.QueueForAsync(NotificationChannelId.New());

        await host.NewDispatcher().ProcessBatchAsync(default);

        host.Http.Requests.Should().BeEmpty();
        (await host.GetAsync(id)).Status.Should().Be(NotificationDeliveryStatus.Failed);
    }

    [Fact]
    public async Task Two_replicas_polling_together_send_each_delivery_once()
    {
        await using var host = await TestHost.CreateAsync(postgres);
        await host.QueueAsync(NotificationChannelType.Slack, count: 10);

        await Task.WhenAll(
            host.NewDispatcher().ProcessBatchAsync(default),
            host.NewDispatcher().ProcessBatchAsync(default));

        host.Http.Requests.Should().HaveCount(10);
    }

    [Fact]
    public async Task Test_channel_send_is_not_picked_up_by_the_poller_at_the_same_time()
    {
        await using var host = await TestHost.CreateAsync(postgres);
        var channelId = await host.AddChannelAsync(NotificationChannelType.Slack);
        host.Http.OnFirstRequest = () => host.NewDispatcher().ProcessBatchAsync(default);

        await using var scope = host.Services.CreateAsyncScope();
        var result = await new TestChannelHandler(
                scope.ServiceProvider.GetRequiredService<NotificationsDbContext>(), host.NewDispatcher(), host.Clock)
            .Handle(new TestChannelCommand(channelId.ToString()), default);

        result.Value.Success.Should().BeTrue();
        host.Http.Requests.Should().ContainSingle();
    }

    private sealed class TestHost : IAsyncDisposable
    {
        public MutableClock Clock { get; } = new();
        public RecordingHttp Http { get; } = new();
        public SaveFailures Saves { get; } = new();
        public ServiceProvider Services { get; private set; } = null!;

        public static async Task<TestHost> CreateAsync(NotificationsPostgreSqlFixture postgres)
        {
            var host = new TestHost();
            var connection = new NpgsqlConnectionStringBuilder(postgres.ConnectionString)
            {
                Database = $"n{Guid.NewGuid():N}",
                Pooling = false,
            }.ConnectionString;
            host.Services = new ServiceCollection()
                .AddDbContext<NotificationsDbContext>(o => o.UseNpgsql(connection).AddInterceptors(host.Saves))
                .BuildServiceProvider();
            await using var scope = host.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<NotificationsDbContext>().Database.MigrateAsync();
            return host;
        }

        public NotificationDispatcher NewDispatcher()
            => new(Services.GetRequiredService<IServiceScopeFactory>(), Http, new PlainCodec(), Clock,
                NullLogger<NotificationDispatcher>.Instance)
            {
                OutcomeRetryDelays = [TimeSpan.Zero, TimeSpan.Zero],
            };

        public async Task<NotificationChannelId> AddChannelAsync(NotificationChannelType type)
        {
            var config = type == NotificationChannelType.Webhook
                ? """{"url":"https://hooks.example.com/in"}"""
                : """{"webhook_url":"https://hooks.example.com/slack"}""";
            var channel = NotificationChannel.Create($"ch-{Guid.NewGuid():N}", type,
                new PlainCodec().Encode(config), null, Clock.UtcNow);
            await using var scope = Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
            db.NotificationChannels.Add(channel);
            await db.SaveChangesAsync();
            return channel.Id;
        }

        public async Task<List<NotificationDeliveryId>> QueueAsync(NotificationChannelType type, int count = 1)
        {
            var channelId = await AddChannelAsync(type);
            var ids = new List<NotificationDeliveryId>();
            for (var i = 0; i < count; i++)
            {
                ids.Add(await QueueForAsync(channelId));
            }

            return ids;
        }

        public async Task<NotificationDeliveryId> QueueForAsync(NotificationChannelId channelId)
        {
            var delivery = NotificationDelivery.Queue(channelId, "monitor.down", "{}", Clock.UtcNow);
            await using var scope = Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
            db.NotificationDeliveries.Add(delivery);
            await db.SaveChangesAsync();
            return delivery.Id;
        }

        public async Task<NotificationDelivery> GetAsync(NotificationDeliveryId id)
        {
            await using var scope = Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<NotificationsDbContext>()
                .NotificationDeliveries.AsNoTracking().SingleAsync(d => d.Id == id);
        }

        public async Task<NotificationChannel> GetChannelAsync(NotificationChannelId id)
        {
            await using var scope = Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<NotificationsDbContext>()
                .NotificationChannels.AsNoTracking().SingleAsync(c => c.Id == id);
        }

        public ValueTask DisposeAsync() => Services.DisposeAsync();
    }

    /// <summary>Inyecta el fallo justo entre el envío externo y el commit del resultado.</summary>
    private sealed class SaveFailures : SaveChangesInterceptor
    {
        public bool FailAlways { get; set; }
        public int FailNext { get; set; }
        public NotificationDeliveryId? FailFor { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var hit = FailFor is { } id && eventData.Context!.ChangeTracker.Entries<NotificationDelivery>()
                .Any(e => e.State == EntityState.Modified && e.Entity.Id == id);
            if (FailAlways || hit || FailNext > 0)
            {
                FailNext--;
                throw new DbUpdateException("fallo inyectado");
            }

            return ValueTask.FromResult(result);
        }
    }

    private sealed class RecordingHttp : HttpMessageHandler, IHttpClientFactory
    {
        public ConcurrentQueue<(string Url, string? IdempotencyKey)> Requests { get; } = new();
        public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.OK;
        public Func<Task>? OnFirstRequest { get; set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue((request.RequestUri!.ToString(),
                request.Headers.TryGetValues("Idempotency-Key", out var values) ? values.Single() : null));
            if (OnFirstRequest is { } callback)
            {
                OnFirstRequest = null;
                await callback();
            }

            return new HttpResponseMessage(StatusCode);
        }
    }

    private sealed class PlainCodec : INotificationConfigCodec
    {
        public byte[] Encode(string plainJson) => Encoding.UTF8.GetBytes(plainJson);
        public string Decode(byte[] cipher) => Encoding.UTF8.GetString(cipher);
    }

    private sealed class MutableClock : IClock
    {
        public DateTimeOffset UtcNow { get; private set; } = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        public void Advance(TimeSpan by) => UtcNow += by;
    }
}

public sealed class NotificationsPostgreSqlFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder()
        .WithImage("postgres:18")
        .Build();

    public string ConnectionString => _container.GetConnectionString();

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
    }

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();
}
