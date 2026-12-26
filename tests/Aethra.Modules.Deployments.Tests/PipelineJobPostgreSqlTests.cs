using System.Collections.Concurrent;
using Aethra.Modules.Deployments.Domain.Build;
using Aethra.Modules.Deployments.Domain.Deployment;
using Aethra.Modules.Deployments.Infrastructure;
using Aethra.Modules.Deployments.Infrastructure.Build;
using Aethra.Modules.Deployments.Infrastructure.Deployment;
using Aethra.Modules.Deployments.Infrastructure.Jobs;
using Aethra.Modules.Deployments.UseCases.Build.Commands;
using Aethra.Shared.Contracts.Containers;
using Aethra.Shared.Contracts.Deployments;
using Aethra.Shared.Contracts.Projects;
using Aethra.Shared.Contracts.Settings;
using Aethra.Shared.Infrastructure.Outbox;
using Aethra.Shared.Kernel.Time;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;
using BuildEntity = Aethra.Modules.Deployments.Domain.Build.Build;
using DeploymentEntity = Aethra.Modules.Deployments.Domain.Deployment.Deployment;

namespace Aethra.Modules.Deployments.Tests;

/// <summary>
/// #76 — la cola de builds y deployments sobrevive a reinicios y se reparte entre réplicas. Usa
/// PostgreSQL real: la garantía está en <c>SKIP LOCKED</c> y en los índices únicos parciales.
/// Cada <see cref="Replica"/> es un contenedor de DI propio, como un proceso distinto del central.
/// </summary>
public sealed class PipelineJobPostgreSqlTests(PipelineDatabase database)
    : IClassFixture<PipelineDatabase>, IAsyncLifetime
{
    private const string OldImage = "aethra/app:old";
    private const string NewImage = "aethra/app:new";
    private const string OldContainer = "0ldc0ntainer0000";
    private const string NewContainer = "newc0ntainer0000";

    private static readonly InstanceForDeployView Instance = new(
        InstanceId: "ins_1", TemplateId: "tpl_1", ClientId: "cli_1", ProjectId: "prj_1", Slug: "app",
        Environment: "production", TargetVmId: "vm_1", ContainerName: "app-prod", AutoDeployOnNewBuild: true,
        CustomDomain: null, AutoHostname: null, PrimaryContainerPort: 8080);

    public Task InitializeAsync() => database.ExecuteAsync(
        "TRUNCATE deployments.pipeline_jobs, deployments.builds, deployments.deployments, deployments.outbox_messages CASCADE");

    public Task DisposeAsync() => Task.CompletedTask;

    // ---------------------------------------------------------------- encolar y sobrevivir a reinicios

    [Fact]
    public async Task Triggering_a_build_stores_the_build_and_its_job_together_and_another_process_runs_it()
    {
        string buildId;
        await using (var first = new Replica(database))
        {
            buildId = await TriggerBuildAsync(first);
        } // el proceso que lo encoló desaparece sin haberlo ejecutado

        await using var otherKind = new Replica(database, kind: PipelineJobKind.Deployment);
        (await otherKind.Worker.RunNextAsync(default)).Should().BeFalse("no es un deployment");

        await using var second = new Replica(database, kind: PipelineJobKind.Build);
        (await second.Worker.RunNextAsync(default)).Should().BeTrue();

        second.Worker.Ran.Should().Equal(buildId);
        (await JobCountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task If_the_job_cannot_be_stored_the_build_is_not_stored_either()
    {
        await using var replica = new Replica(database);
        await database.ExecuteAsync(
            "ALTER TABLE deployments.pipeline_jobs ADD CONSTRAINT reject_all CHECK (kind = 'none') NOT VALID");
        try
        {
            await replica.Invoking(TriggerBuildAsync).Should().ThrowAsync<DbUpdateException>();
        }
        finally
        {
            await database.ExecuteAsync("ALTER TABLE deployments.pipeline_jobs DROP CONSTRAINT reject_all");
        }

        (await database.ScalarAsync<long>("SELECT count(*) FROM deployments.builds")).Should().Be(0);
    }

    [Fact]
    public async Task Build_completed_fan_out_stores_one_job_per_deployment()
    {
        await using var replica = new Replica(database);
        replica.Instances.FindByTemplateAsync("tpl_1", true, Arg.Any<CancellationToken>())
            .Returns([Instance, Instance with { InstanceId = "ins_2" }]);
        var completed = new BuildCompletedIntegrationEvent("bld_x", "tpl_1", NewImage, "abc1234", DateTimeOffset.UtcNow);

        await replica.WithDbAsync(async db =>
        {
            var handler = new BuildCompletedHandler(db, replica.Instances, new SystemClock(),
                NullLogger<BuildCompletedHandler>.Instance);
            await handler.Handle(completed, default);
            await handler.Handle(completed, default); // el outbox entrega al menos una vez
        });

        (await database.ScalarAsync<long>("""
            SELECT count(*) FROM deployments.pipeline_jobs j
            JOIN deployments.deployments d ON d.id = j.target_id AND d.instance_id = j.concurrency_key
            WHERE j.kind = 'Deployment'
            """)).Should().Be(2);
        (await JobCountAsync()).Should().Be(2);
    }

    // ---------------------------------------------------------------- arrendamientos

    [Fact]
    public async Task A_job_claimed_by_a_dead_worker_is_reclaimed_only_after_its_lease_expires()
    {
        await using var dead = new Replica(database);
        await using var alive = new Replica(database);
        var id = await QueueDeploymentAsync(alive);

        (await dead.Queue.ClaimAsync(PipelineJobKind.Deployment, default)).Should().NotBeNull();
        (await alive.Worker.RunNextAsync(default)).Should().BeFalse("la toma sigue vigente");

        await ExpireLeasesAsync();
        (await alive.Worker.RunNextAsync(default)).Should().BeTrue();
        alive.Worker.Ran.Should().Equal(id);
    }

    [Fact]
    public async Task The_previous_owner_cannot_touch_a_reclaimed_job()
    {
        await using var replica = new Replica(database);
        await QueueDeploymentAsync(replica);
        var stale = await replica.Queue.ClaimAsync(PipelineJobKind.Deployment, default);
        await ExpireLeasesAsync();
        var current = await replica.Queue.ClaimAsync(PipelineJobKind.Deployment, default);

        (await replica.Queue.RenewAsync(stale!, default)).Should().BeFalse();
        (await replica.Queue.ReleaseAsync(stale!, default)).Should().BeFalse();
        (await replica.Queue.CompleteAsync(stale!, default)).Should().BeFalse();
        (await replica.Queue.RenewAsync(current!, default)).Should().BeTrue();
        current!.Attempts.Should().Be(2);
    }

    [Fact]
    public async Task A_running_job_keeps_renewing_its_lease()
    {
        await using var replica = new Replica(database, new() { RenewInterval = TimeSpan.FromMilliseconds(100) });
        await QueueDeploymentAsync(replica);
        var finish = new TaskCompletionSource();
        replica.Worker.OnRun = (_, _) => finish.Task;
        var running = replica.Worker.RunNextAsync(default);

        await replica.Worker.Started.Task.WaitAsync(Limit);
        const string expiry = "SELECT lease_expires_at FROM deployments.pipeline_jobs";
        var before = await database.ScalarAsync<DateTime>(expiry);
        await EventuallyAsync(async () => await database.ScalarAsync<DateTime>(expiry) > before);

        finish.SetResult();
        (await running.WaitAsync(Limit)).Should().BeTrue();
        (await JobCountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Losing_the_lease_cancels_the_run_and_leaves_the_job_to_its_new_owner()
    {
        await using var replica = new Replica(database, new() { RenewInterval = TimeSpan.FromMilliseconds(100) });
        await QueueDeploymentAsync(replica);
        replica.Worker.OnRun = (_, ct) => Task.Delay(Timeout.Infinite, ct);
        var running = replica.Worker.RunNextAsync(default);
        await replica.Worker.Started.Task.WaitAsync(Limit);

        await database.ExecuteAsync("UPDATE deployments.pipeline_jobs SET lease_token = gen_random_uuid()");

        (await running.WaitAsync(Limit)).Should().BeTrue();
        (await JobCountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_worker_that_cannot_reach_the_database_stops_before_its_lease_expires()
    {
        await using var replica = new Replica(database, new()
        {
            Lease = TimeSpan.FromSeconds(10),
            RenewInterval = TimeSpan.FromMilliseconds(100),
        });
        await QueueDeploymentAsync(replica);
        replica.Worker.OnRun = (_, ct) => Task.Delay(Timeout.Infinite, ct);
        var running = replica.Worker.RunNextAsync(default);
        await replica.Worker.Started.Task.WaitAsync(Limit);

        // La tabla bloqueada deja colgada la renovación, como una BD que no responde.
        await using var blocker = await database.OpenAsync();
        await using var transaction = await blocker.BeginTransactionAsync();
        await using var command = new NpgsqlCommand(
            "LOCK TABLE deployments.pipeline_jobs IN ACCESS EXCLUSIVE MODE; SELECT lease_expires_at FROM deployments.pipeline_jobs",
            blocker, transaction);
        var expires = (DateTime)(await command.ExecuteScalarAsync())!;

        await replica.Worker.Cancelled.Task.WaitAsync(Limit);

        await using var now = new NpgsqlCommand("SELECT clock_timestamp()", blocker, transaction);
        ((DateTime)(await now.ExecuteScalarAsync())!).Should().BeBefore(expires);
        await transaction.RollbackAsync();
        await running.WaitAsync(Limit);
    }

    [Fact]
    public async Task Stopping_the_process_returns_the_job_at_once_without_spending_an_attempt()
    {
        await using var replica = new Replica(database);
        var id = await QueueDeploymentAsync(replica);
        replica.Worker.OnRun = (_, ct) => Task.Delay(Timeout.Infinite, ct);
        using var stopping = new CancellationTokenSource();
        var running = replica.Worker.RunNextAsync(stopping.Token);
        await replica.Worker.Started.Task.WaitAsync(Limit);

        await stopping.CancelAsync();
        await running.Invoking(r => r.WaitAsync(Limit)).Should().ThrowAsync<OperationCanceledException>();

        var again = await replica.Queue.ClaimAsync(PipelineJobKind.Deployment, default);
        again!.TargetId.Should().Be(id);
        again.Attempts.Should().Be(1);
    }

    [Fact]
    public async Task An_unexpected_error_delays_the_retry_instead_of_dropping_the_job()
    {
        await using var replica = new Replica(database, new() { RetryDelay = TimeSpan.FromMinutes(5) });
        await QueueDeploymentAsync(replica);
        replica.Worker.OnRun = (_, _) => throw new InvalidOperationException("no se pudo guardar");

        (await replica.Worker.RunNextAsync(default)).Should().BeTrue();
        (await replica.Worker.RunNextAsync(default)).Should().BeFalse("espera antes de reintentar");
        (await JobCountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_job_that_keeps_killing_the_process_is_abandoned()
    {
        await using var replica = new Replica(database, new() { MaxAttempts = 2 });
        var id = await QueueDeploymentAsync(replica);
        for (var i = 0; i < 2; i++)
        {
            (await replica.Queue.ClaimAsync(PipelineJobKind.Deployment, default)).Should().NotBeNull();
            await ExpireLeasesAsync();
        }

        (await replica.Worker.RunNextAsync(default)).Should().BeTrue();

        replica.Worker.Ran.Should().BeEmpty();
        replica.Worker.Abandoned.Should().Equal(id);
        (await JobCountAsync()).Should().Be(0);
    }

    // ---------------------------------------------------------------- satélite

    [Fact]
    public async Task A_job_waits_for_its_satellite_and_another_replica_can_take_it()
    {
        var options = new PipelineJobOptions { SatellitePollInterval = TimeSpan.Zero };
        await using var without = new Replica(database, options);
        await using var with = new Replica(database, options);
        without.Worker.SatelliteReady = false;
        var id = await QueueDeploymentAsync(without);

        (await without.Worker.RunNextAsync(default)).Should().BeTrue();
        without.Worker.Ran.Should().BeEmpty();

        (await with.Worker.RunNextAsync(default)).Should().BeTrue();
        with.Worker.Ran.Should().Equal(id);
    }

    [Fact]
    public async Task The_wait_for_a_satellite_ends_and_lets_the_run_report_the_failure()
    {
        await using var replica = new Replica(database, new() { SatellitePollInterval = TimeSpan.Zero });
        replica.Worker.SatelliteReady = false;
        var id = await QueueDeploymentAsync(replica);
        for (var i = 0; i < 5; i++)
        {
            await replica.Worker.RunNextAsync(default);
        }
        replica.Worker.Ran.Should().BeEmpty("esperar no gasta intentos ni ejecuta nada");

        await database.ExecuteAsync("UPDATE deployments.pipeline_jobs SET waiting_since = now() - interval '2 minutes'");
        await replica.Worker.RunNextAsync(default);

        replica.Worker.Ran.Should().Equal(id);
        replica.Worker.Abandoned.Should().BeEmpty();
    }

    // ---------------------------------------------------------------- varias réplicas

    [Fact]
    public async Task Replicas_run_each_job_once_in_order_and_never_two_for_the_same_instance()
    {
        const int instances = 3, perInstance = 5;
        await using var seed = new Replica(database);
        var expected = new Dictionary<string, List<string>>();
        for (var n = 0; n < perInstance; n++)
        {
            for (var i = 0; i < instances; i++)
            {
                var key = $"ins_{i}";
                var id = await QueueDeploymentAsync(seed, key);
                (expected.TryGetValue(key, out var ids) ? ids : expected[key] = []).Add(id);
            }
        }

        var ran = new ConcurrentQueue<(string Key, string Id)>();
        var active = new ConcurrentDictionary<string, int>();
        var overlaps = 0;
        var replicas = Enumerable.Range(0, 4).Select(_ => new Replica(database)).ToList();
        foreach (var replica in replicas)
        {
            replica.Worker.OnRun = async (job, ct) =>
            {
                if (active.AddOrUpdate(job.ConcurrencyKey, 1, (_, c) => c + 1) > 1)
                {
                    Interlocked.Increment(ref overlaps);
                }
                ran.Enqueue((job.ConcurrencyKey, job.TargetId));
                await Task.Delay(20, ct);
                active.AddOrUpdate(job.ConcurrencyKey, 0, (_, c) => c - 1);
            };
        }

        using var limit = new CancellationTokenSource(Limit);
        await Task.WhenAll(replicas.Select(replica => Task.Run(async () =>
        {
            while (await JobCountAsync() > 0)
            {
                await replica.Worker.RunNextAsync(limit.Token);
            }
        })));

        overlaps.Should().Be(0);
        ran.Should().HaveCount(instances * perInstance);
        ran.GroupBy(r => r.Key).ToDictionary(g => g.Key, g => g.Select(r => r.Id).ToList())
            .Should().BeEquivalentTo(expected, o => o.WithStrictOrdering());
        foreach (var replica in replicas)
        {
            await replica.DisposeAsync();
        }
    }

    [Fact]
    public async Task The_database_itself_rejects_two_leases_for_the_same_instance()
    {
        await using var replica = new Replica(database);
        await QueueDeploymentAsync(replica);
        await QueueDeploymentAsync(replica);

        var act = () => database.ExecuteAsync(
            "UPDATE deployments.pipeline_jobs SET lease_token = gen_random_uuid(), lease_expires_at = now()");

        (await act.Should().ThrowAsync<PostgresException>())
            .Which.ConstraintName.Should().Be(PipelineJobConfiguration.OneLeasePerKeyIndex);
    }

    // ---------------------------------------------------------------- retomar un deployment a medias

    [Fact]
    public async Task Resuming_after_the_new_container_was_created_does_not_replace_it_again()
    {
        await using var replica = new Replica(database);
        var id = await InterruptedDeploymentAsync(replica, newContainer: NewContainer);
        replica.HasContainer(NewContainer, NewImage);

        await replica.RunDeploymentAsync(id);

        await replica.Satellite.DidNotReceiveWithAnyArgs().SendRemoveAsync(default!, default!, default, default);
        await replica.Satellite.DidNotReceiveWithAnyArgs().SendRunAsync(default!, default!, default, default);
        var deployment = await replica.LoadAsync(id);
        deployment.Status.Should().Be(DeploymentStatus.Completed);
        deployment.OldImageRef.Should().Be(OldImage);
        (await OutboxCountAsync(nameof(DeploymentCompletedIntegrationEvent))).Should().Be(1);
    }

    [Fact]
    public async Task Resuming_mid_replacement_starts_again_and_keeps_the_original_image_for_rollback()
    {
        await using var replica = new Replica(database);
        var id = await InterruptedDeploymentAsync(replica, newContainer: null);
        // El satélite sí llegó a crear el nuevo, pero el central murió antes de anotarlo.
        replica.HasContainer(NewContainer, NewImage);

        await replica.RunDeploymentAsync(id);

        await replica.Satellite.Received(1).SendRunAsync("vm_1", Arg.Is<RunSpec>(s => s.ImageRef == NewImage),
            Arg.Any<RegistryAuth?>(), Arg.Any<CancellationToken>());
        await replica.Satellite.Received(1).SendRemoveAsync("vm_1", "app-prod", true, Arg.Any<CancellationToken>());
        var deployment = await replica.LoadAsync(id);
        deployment.Status.Should().Be(DeploymentStatus.Completed);
        deployment.OldImageRef.Should().Be(OldImage);
        deployment.OldContainerId.Should().Be(OldContainer);
    }

    [Fact]
    public async Task A_resumed_deployment_never_looks_untouched_in_the_database()
    {
        // Si se guardara Pending y el proceso muriera otra vez, el siguiente intento capturaría el
        // contenedor nuevo como si fuera el previo y el rollback perdería la imagen buena.
        await using var replica = new Replica(database);
        var id = await InterruptedDeploymentAsync(replica, newContainer: null);
        string? statusWhilePulling = null;
        replica.Credentials.ExistsAsync(default!, default).ReturnsForAnyArgs(async _ =>
        {
            statusWhilePulling = await database.ScalarAsync<string>("SELECT status FROM deployments.deployments");
            return true;
        });

        await replica.RunDeploymentAsync(id);

        statusWhilePulling.Should().Be("Starting");
    }

    [Fact]
    public async Task Redelivering_a_finished_deployment_does_nothing()
    {
        await using var replica = new Replica(database);
        var id = await InterruptedDeploymentAsync(replica, newContainer: NewContainer);
        replica.HasContainer(NewContainer, NewImage);
        await replica.RunDeploymentAsync(id);
        replica.Satellite.ClearReceivedCalls();

        await replica.RunDeploymentAsync(id);

        replica.Satellite.ReceivedCalls().Should().BeEmpty();
        (await OutboxCountAsync(nameof(DeploymentCompletedIntegrationEvent))).Should().Be(1);
    }

    [Fact]
    public async Task Abandoning_a_deployment_that_removed_the_old_container_restores_it()
    {
        await using var replica = new Replica(database);
        var id = await InterruptedDeploymentAsync(replica, newContainer: null);

        await replica.WithDbAsync(db => replica.DeploymentOrchestrator(db).AbandonAsync(id, default));

        await replica.Satellite.Received(1).SendRunAsync("vm_1", Arg.Is<RunSpec>(s => s.ImageRef == OldImage),
            Arg.Any<RegistryAuth?>(), Arg.Any<CancellationToken>());
        var deployment = await replica.LoadAsync(id);
        deployment.Status.Should().Be(DeploymentStatus.RolledBack);
        deployment.ErrorCode.Should().Be("interrupted");
        (await OutboxCountAsync(nameof(DeploymentFailedIntegrationEvent))).Should().Be(1);
    }

    [Fact]
    public async Task The_starting_state_is_stored_before_any_container_is_touched()
    {
        await using var replica = new Replica(database);
        var deployment = NewDeployment();
        await replica.WithDbAsync(async db =>
        {
            db.Deployments.Add(deployment);
            await db.SaveChangesAsync();
        });
        replica.HasContainer(OldContainer, OldImage);
        string? statusWhenRemoving = null;
        replica.Satellite.SendRemoveAsync(default!, default!, default, default).ReturnsForAnyArgs(async _ =>
            statusWhenRemoving = await database.ScalarAsync<string>("SELECT status FROM deployments.deployments"));

        await replica.RunDeploymentAsync(deployment.Id);

        statusWhenRemoving.Should().Be("Starting");
    }

    [Fact]
    public async Task A_build_interrupted_midway_is_built_again_and_completes()
    {
        await using var replica = new Replica(database);
        var now = DateTimeOffset.UtcNow;
        var build = BuildEntity.Queue("tpl_1", "abc1234def", "main", BuildTrigger.Manual, null, now);
        build.Transition(BuildStatus.Cloning, now);
        build.Transition(BuildStatus.Building, now);
        await replica.WithDbAsync(async db =>
        {
            db.Builds.Add(build);
            await db.SaveChangesAsync();
        });

        await replica.WithDbAsync(db => replica.BuildOrchestrator(db).RunAsync(build.Id, default));

        (await database.ScalarAsync<string>("SELECT status || ':' || image_ref FROM deployments.builds"))
            .Should().Be("Completed:aethra/app:abc1234");
        (await OutboxCountAsync(nameof(BuildCompletedIntegrationEvent))).Should().Be(1);
    }

    [Fact]
    public async Task Abandoning_a_build_closes_it_as_interrupted()
    {
        await using var replica = new Replica(database);
        var build = BuildEntity.Queue("tpl_1", "abc1234def", "main", BuildTrigger.Manual, null, DateTimeOffset.UtcNow);
        await replica.WithDbAsync(async db =>
        {
            db.Builds.Add(build);
            await db.SaveChangesAsync();
        });

        await replica.WithDbAsync(db => replica.BuildOrchestrator(db).AbandonAsync(build.Id, default));

        (await database.ScalarAsync<string>("SELECT status || ':' || error_code FROM deployments.builds"))
            .Should().Be("Failed:interrupted");
        (await OutboxCountAsync(nameof(BuildFailedIntegrationEvent))).Should().Be(1);
    }

    // ---------------------------------------------------------------- migración

    [Fact]
    public async Task The_migration_closes_old_orphans_and_leaves_recent_and_finished_rows_alone()
    {
        await database.WithSeparateDatabaseAsync(async (options, execute, scalar) =>
        {
            await using var db = new DeploymentsDbContext(options);
            var migrator = db.GetService<IMigrator>();
            var migrations = db.Database.GetMigrations().ToList();
            var target = migrations.FindIndex(m => m.EndsWith("Gh76PipelineJobs", StringComparison.Ordinal));
            await migrator.MigrateAsync(migrations[target - 1]);
            await execute("""
                INSERT INTO deployments.builds (id, template_id, git_sha, git_ref, trigger, status, created_at) VALUES
                    ('bld_old', 't', 's', 'r', 'Manual', 'Building', now() - interval '2 days'),
                    ('bld_new', 't', 's', 'r', 'Manual', 'Queued', now()),
                    ('bld_done', 't', 's', 'r', 'Manual', 'Completed', now() - interval '2 days');
                INSERT INTO deployments.deployments (id, build_id, instance_id, trigger, status, created_at, new_image_ref) VALUES
                    ('dep_old', 'b', 'i', 'Manual', 'Pending', now() - interval '2 days', 'x');
                """);

            await migrator.MigrateAsync(migrations[target]);

            (await scalar("SELECT string_agg(id || ':' || status || ':' || coalesce(failed_at_stage, '-'), ',' ORDER BY id) FROM deployments.builds"))
                .Should().Be("bld_done:Completed:-,bld_new:Queued:-,bld_old:Failed:Building");
            (await scalar("SELECT status || ':' || error_code FROM deployments.deployments")).Should().Be("Failed:interrupted");
            (await scalar("SELECT count(*)::text FROM deployments.pipeline_jobs")).Should().Be("0");
        });
    }

    // ---------------------------------------------------------------- ayudas

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(90);

    private static DeploymentEntity NewDeployment(string instanceId = "ins_1") => DeploymentEntity.Queue(
        "bld_1", instanceId, NewImage, DeploymentTrigger.Manual, null, DateTimeOffset.UtcNow);

    private static ITemplateLookup Templates()
    {
        var templates = Substitute.For<ITemplateLookup>();
        templates.GetByIdAsync("tpl_1", Arg.Any<CancellationToken>()).Returns(new TemplateForBuildView(
            "tpl_1", "prj_1", "app", "App", "https://example.test/app.git", "main", "", "/", [], "Dockerfile", "Dockerfile"));
        return templates;
    }

    private static async Task<string> TriggerBuildAsync(Replica replica)
    {
        string id = null!;
        await replica.WithDbAsync(async db =>
        {
            var result = await new TriggerBuildHandler(db, Templates(), new SystemClock())
                .Handle(new TriggerBuildCommand("tpl_1", "abc1234", "main", BuildTrigger.Manual, null), default);
            id = result.Value.Id;
        });
        return id;
    }

    private static async Task<string> QueueDeploymentAsync(Replica replica, string instanceId = "ins_1")
    {
        var deployment = NewDeployment(instanceId);
        await replica.WithDbAsync(async db =>
        {
            db.Deployments.Add(deployment);
            db.PipelineJobs.Add(PipelineJob.For(deployment));
            await db.SaveChangesAsync();
        });
        return deployment.Id.ToString();
    }

    /// <summary>Un deployment cuyo proceso murió en Starting, con el contenedor previo ya retirado.</summary>
    private static async Task<DeploymentId> InterruptedDeploymentAsync(Replica replica, string? newContainer)
    {
        var now = DateTimeOffset.UtcNow;
        var deployment = NewDeployment();
        deployment.RecordOldContainer(OldContainer, OldImage, now);
        deployment.Transition(DeploymentStatus.Pulling, now);
        deployment.Transition(DeploymentStatus.Starting, now);
        if (newContainer is not null)
        {
            deployment.RecordNewContainer(newContainer, now);
        }
        await replica.WithDbAsync(async db =>
        {
            db.Deployments.Add(deployment);
            await db.SaveChangesAsync();
        });
        return deployment.Id;
    }

    private Task ExpireLeasesAsync() => database.ExecuteAsync(
        "UPDATE deployments.pipeline_jobs SET lease_expires_at = now() - interval '1 second'");

    private Task<long> JobCountAsync() => database.ScalarAsync<long>("SELECT count(*) FROM deployments.pipeline_jobs");

    private Task<long> OutboxCountAsync(string eventName) => database.ScalarAsync<long>(
        $"SELECT count(*) FROM deployments.outbox_messages WHERE \"Type\" LIKE '%.{eventName},%'");

    private static async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        using var limit = new CancellationTokenSource(Limit);
        while (!await condition())
        {
            await Task.Delay(50, limit.Token);
        }
    }

    /// <summary>Un proceso del central: su DI, su cola y su worker, sobre la base compartida.</summary>
    private sealed class Replica : IAsyncDisposable
    {
        private readonly ServiceProvider _services;

        public Replica(PipelineDatabase database, PipelineJobOptions? options = null,
            PipelineJobKind kind = PipelineJobKind.Deployment)
        {
            options ??= new PipelineJobOptions();
            _services = new ServiceCollection()
                .AddDbContext<DeploymentsDbContext>(o => o.UseNpgsql(database.ConnectionString))
                .BuildServiceProvider();
            var scopes = _services.GetRequiredService<IServiceScopeFactory>();
            Queue = new PipelineJobQueue(scopes, options);
            Worker = new RecordingWorker(kind, Queue, options, scopes);
            Instances.GetByIdAsync("ins_1", Arg.Any<CancellationToken>()).Returns(Instance);
            Satellite.SendListContainersAsync(default!, default).ReturnsForAnyArgs(_ => _containers);
            Satellite.SendRunAsync(default!, default!, default, default).ReturnsForAnyArgs(call =>
            {
                var spec = call.Arg<RunSpec>();
                HasContainer("created" + spec.ImageRef.GetHashCode(StringComparison.Ordinal).ToString("x8", null), spec.ImageRef);
                return new RunResult(true, _containers[0].Id, null);
            });
        }

        private IReadOnlyList<ContainerInfo> _containers = [];

        public PipelineJobQueue Queue { get; }
        public RecordingWorker Worker { get; }
        public IInstanceLookup Instances { get; } = Substitute.For<IInstanceLookup>();
        public ISatelliteRpcClient Satellite { get; } = Substitute.For<ISatelliteRpcClient>();

        public IIntegrationCredentialResolver Credentials { get; } = Substitute.For<IIntegrationCredentialResolver>();

        public void HasContainer(string id, string image)
            => _containers = [new ContainerInfo(id, "app-prod", image, "Up 3 seconds", [8080])];

        public async Task WithDbAsync(Func<DeploymentsDbContext, Task> action)
        {
            await using var scope = _services.CreateAsyncScope();
            await action(scope.ServiceProvider.GetRequiredService<DeploymentsDbContext>());
        }

        public DeploymentOrchestrator DeploymentOrchestrator(DeploymentsDbContext db)
        {
            var env = Substitute.For<IEnvironmentResolver>();
            env.ResolveRuntimeEnvAsync(default!, default).ReturnsForAnyArgs(new Dictionary<string, string>());
            return new DeploymentOrchestrator(db, Instances, env, Credentials,
                Substitute.For<IBaseDomainProvider>(), Satellite, new EfOutboxWriter<DeploymentsDbContext>(db),
                new ConfigurationBuilder().Build(), new SystemClock(), NullLogger<DeploymentOrchestrator>.Instance);
        }

        public BuildOrchestrator BuildOrchestrator(DeploymentsDbContext db)
        {
            var context = Substitute.For<IBuildContextBuilder>();
            context.BuildAsync(default!, default!, default!, default!, default, default)
                .ReturnsForAnyArgs(new BuildContextResult([1], "abc1234def", []));
            var registry = Substitute.For<ISatelliteConnectionRegistry>();
            registry.ConnectedVmIds.Returns(["vm_1"]);
            var capacity = Substitute.For<ISatelliteCapacityProvider>();
            capacity.GetSatellitesAsync(default).ReturnsForAnyArgs([]);
            Satellite.SendBuildAsync(default!, default!, default, default)
                .ReturnsForAnyArgs(new BuildResult(true, "sha256:1", null, []));
            return new BuildOrchestrator(db, Templates(), context, Satellite, registry, capacity,
                new EfOutboxWriter<DeploymentsDbContext>(db), Substitute.For<IIntegrationCredentialResolver>(),
                new SystemClock(), NullLogger<BuildOrchestrator>.Instance);
        }

        public Task RunDeploymentAsync(DeploymentId id)
            => WithDbAsync(db => DeploymentOrchestrator(db).RunAsync(id, default));

        public async Task<DeploymentEntity> LoadAsync(DeploymentId id)
        {
            DeploymentEntity? found = null;
            await WithDbAsync(async db => found = await db.Deployments.AsNoTracking().SingleAsync(d => d.Id == id));
            return found!;
        }

        public ValueTask DisposeAsync() => _services.DisposeAsync();
    }

    private sealed class RecordingWorker(PipelineJobKind kind, PipelineJobQueue queue, PipelineJobOptions options,
        IServiceScopeFactory scopes)
        : PipelineWorker(kind, queue, options, scopes, NullLogger.Instance)
    {
        public ConcurrentQueue<string> Ran { get; } = new();
        public ConcurrentQueue<string> Abandoned { get; } = new();
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool SatelliteReady { get; set; } = true;
        public Func<PipelineJob, CancellationToken, Task> OnRun { get; set; } = (_, _) => Task.CompletedTask;

        protected override Task<bool> IsSatelliteReadyAsync(IServiceProvider services, PipelineJob job, CancellationToken ct)
            => Task.FromResult(SatelliteReady);

        protected override async Task RunAsync(IServiceProvider services, PipelineJob job, CancellationToken ct)
        {
            Ran.Enqueue(job.TargetId);
            await using var registration = ct.Register(() => Cancelled.TrySetResult());
            Started.TrySetResult();
            await OnRun(job, ct);
        }

        protected override Task AbandonAsync(IServiceProvider services, PipelineJob job, CancellationToken ct)
        {
            Abandoned.Enqueue(job.TargetId);
            return Task.CompletedTask;
        }
    }
}

public sealed class PipelineDatabase : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder().WithImage("postgres:18").Build();

    public string ConnectionString { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        ConnectionString = _container.GetConnectionString();
        await using var db = new DeploymentsDbContext(OptionsFor(ConnectionString));
        await db.Database.MigrateAsync();
    }

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    public async Task<NpgsqlConnection> OpenAsync()
    {
        var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    public Task ExecuteAsync(string sql) => ExecuteAsync(ConnectionString, sql);

    public Task<T> ScalarAsync<T>(string sql) => ScalarAsync<T>(ConnectionString, sql);

    public async Task WithSeparateDatabaseAsync(
        Func<DbContextOptions<DeploymentsDbContext>, Func<string, Task>, Func<string, Task<string>>, Task> action)
    {
        var name = $"pipeline_{Guid.NewGuid():N}";
        await ExecuteAsync($"CREATE DATABASE {name}");
        var connectionString = new NpgsqlConnectionStringBuilder(ConnectionString) { Database = name, Pooling = false }
            .ConnectionString;
        await action(OptionsFor(connectionString), sql => ExecuteAsync(connectionString, sql),
            sql => ScalarAsync<string>(connectionString, sql));
    }

    private static DbContextOptions<DeploymentsDbContext> OptionsFor(string connectionString)
        => new DbContextOptionsBuilder<DeploymentsDbContext>().UseNpgsql(connectionString).Options;

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync())!;
    }
}
