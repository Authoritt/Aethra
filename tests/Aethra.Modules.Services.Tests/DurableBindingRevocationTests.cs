using Aethra.Modules.Services.Domain;
using Aethra.Modules.Services.Infrastructure;
using Aethra.Modules.Services.Infrastructure.Provisioning;
using Aethra.Modules.Services.Infrastructure.Reconciliation;
using Aethra.Modules.Services.UseCases.Commands;
using Aethra.Shared.Contracts.Services;
using Aethra.Shared.Kernel.Results;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Aethra.Modules.Services.Tests;

/// <summary>
/// GH-71: un binding solo queda revocado cuando el servicio confirma que la credencial no existe. Mientras
/// tanto la petición es durable, visible y se reintenta sola.
/// </summary>
public sealed class DurableBindingRevocationTests(ServicesPostgreSqlFixture postgres)
    : IClassFixture<ServicesPostgreSqlFixture>
{
    private static readonly RevokeOutcome Unavailable = new(false, "redis.connect_failed", "UnableToConnect");

    [RequiresContainerRuntimeFact]
    public async Task Failed_revocation_is_retried_after_a_restart_until_the_service_confirms_it()
    {
        await using var host = await BindingTestHost.CreateAsync(postgres);
        var world = host.World;
        var id = (await host.CreateBindingAsync(await host.SeedServiceAsync())).Value.Id;
        world.Provisioner.OnRevoke = () => Task.FromResult(Unavailable);

        var requested = await host.RevokeAsync(id);

        requested.IsSuccess.Should().BeTrue();
        requested.Value.Status.Should().Be("revoke_failed");
        requested.Value.RevokedAt.Should().BeNull();
        requested.Value.LastErrorCode.Should().Be("redis.connect_failed");
        world.Provisioner.Users.Should().ContainKey("app_user", "la credencial sigue viva y hay que decirlo");
        world.EnvVars.BySource.Should().BeEmpty("la app no debe volver a recibirla en el próximo deploy");

        await using var restarted = host.Restart();
        await restarted.RunWorkerAsync();
        world.Provisioner.RevokeCalls.Should().Be(1, "aún no toca");

        world.Clock.UtcNow += TimeSpan.FromMinutes(1);
        await restarted.RunWorkerAsync();
        var second = await restarted.LoadAsync(id);
        second.OperationAttempts.Should().Be(2);
        second.NextAttemptAt.Should().Be(world.Clock.UtcNow + TimeSpan.FromMinutes(2), "la espera crece");

        world.Provisioner.OnRevoke = null;
        world.Clock.UtcNow += TimeSpan.FromMinutes(2);
        await restarted.RunWorkerAsync();

        var done = await restarted.LoadAsync(id);
        done.Status.Should().Be(ServiceBindingStatus.Revoked);
        done.LastError.Should().BeNull();
        world.Provisioner.Users.Should().BeEmpty();
    }

    [RequiresContainerRuntimeFact]
    public async Task Crash_during_the_attempt_is_resumed_once_the_lease_expires()
    {
        await using var host = await BindingTestHost.CreateAsync(postgres);
        var id = (await host.CreateBindingAsync(await host.SeedServiceAsync())).Value.Id;
        await host.SimulateCrashDuringRevokeAsync(id);

        await host.RunWorkerAsync();
        (await host.RevokeAsync(id)).Value.Status.Should().Be("revoke_pending");
        host.World.Provisioner.RevokeCalls.Should().Be(0, "otro proceso puede seguir vivo");

        host.World.Clock.UtcNow += BindingRevoker.Lease;
        await host.RunWorkerAsync();

        (await host.LoadAsync(id)).Status.Should().Be(ServiceBindingStatus.Revoked);
    }

    [RequiresContainerRuntimeFact]
    public async Task Operator_can_force_a_retry_without_waiting()
    {
        await using var host = await BindingTestHost.CreateAsync(postgres);
        var id = (await host.CreateBindingAsync(await host.SeedServiceAsync())).Value.Id;
        host.World.Provisioner.OnRevoke = () => Task.FromResult(Unavailable);
        await host.RevokeAsync(id);

        host.World.Provisioner.OnRevoke = null;
        (await host.RevokeAsync(id)).Value.Status.Should().Be("revoked");
        (await host.RevokeAsync(id)).Value.Status.Should().Be("revoked");

        host.World.Provisioner.RevokeCalls.Should().Be(2, "ya revocado no hay nada que repetir");
    }

    [RequiresContainerRuntimeFact]
    public async Task Concurrent_requests_make_a_single_attempt()
    {
        await using var host = await BindingTestHost.CreateAsync(postgres);
        await using var replica = host.Restart();
        var id = (await host.CreateBindingAsync(await host.SeedServiceAsync())).Value.Id;
        var release = new TaskCompletionSource<RevokeOutcome>();
        host.World.Provisioner.OnRevoke = () => release.Task;

        var requests = new[] { host.RevokeAsync(id), replica.RevokeAsync(id), host.RevokeAsync(id) };
        await Task.WhenAny(Task.WhenAll(requests.Select(r => r.ContinueWith(_ => { }))), Task.Delay(1500));
        release.SetResult(new RevokeOutcome(true, null, null));
        var results = await Task.WhenAll(requests);

        host.World.Provisioner.RevokeCalls.Should().Be(1);
        results.Should().OnlyContain(r => r.IsSuccess);
        (await host.LoadAsync(id)).Status.Should().Be(ServiceBindingStatus.Revoked);
    }

    [RequiresContainerRuntimeFact]
    public async Task Replica_with_a_stale_copy_does_not_repeat_the_attempt()
    {
        await using var host = await BindingTestHost.CreateAsync(postgres);
        await using var replica = host.Restart();
        var id = (await host.CreateBindingAsync(await host.SeedServiceAsync())).Value.Id;

        // La réplica lee el binding, y antes de que lo tome ya lo ha revocado otro proceso.
        var attempted = await replica.InScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<ServicesDbContext>();
            var stale = (await db.ServiceBindings.ToListAsync()).Single();
            await host.RevokeAsync(id);
            stale.RequestRevoke(host.World.Clock.UtcNow);
            var won = await sp.GetRequiredService<BindingRevoker>().AttemptAsync(stale, default);
            stale.RevokedAt.Should().NotBeNull("al perder se recarga lo que hizo el otro");
            return won;
        });

        attempted.Should().BeFalse();
        host.World.Provisioner.RevokeCalls.Should().Be(1);
    }

    [RequiresContainerRuntimeFact]
    public async Task Unexpected_error_or_unreadable_credentials_keep_the_revocation_pending()
    {
        await using var host = await BindingTestHost.CreateAsync(postgres);
        var id = (await host.CreateBindingAsync(await host.SeedServiceAsync())).Value.Id;

        host.World.Provisioner.OnRevoke = () => throw new System.Net.Sockets.SocketException(11001);
        (await host.RevokeAsync(id)).Value.LastErrorCode.Should().Be("binding.revoke_error");
        host.World.Provisioner.OnRevoke = null;
        host.World.Codec.Unreadable = true;
        (await host.RevokeAsync(id)).Value.LastErrorCode.Should().Be("binding.credentials_unreadable");
        host.World.Codec.Unreadable = false;
        host.World.EnvVars.Failure = new InvalidOperationException("bd caída");
        (await host.RevokeAsync(id)).Value.LastErrorCode.Should().Be("binding.revoke_error");

        (await host.LoadAsync(id)).RevokedAt.Should().BeNull();
        host.World.Provisioner.Users.Should().ContainKey("app_user");
    }

    [RequiresContainerRuntimeFact]
    public async Task While_pending_the_resource_cannot_be_reused_but_the_service_can_be_retired()
    {
        await using var host = await BindingTestHost.CreateAsync(postgres);
        var service = await host.SeedServiceAsync();
        var id = (await host.CreateBindingAsync(service)).Value.Id;
        host.World.Provisioner.OnRevoke = () => Task.FromResult(Unavailable);
        (await host.CreateBindingAsync(service, "ins_2")).Error.Code.Should().Be("binding.resource_in_use");
        await host.RevokeAsync(id);

        (await host.CreateBindingAsync(service)).Error.Code.Should().Be("binding.revocation_pending");
        // Si se dejara, el reintento borraría el recurso recién creado para la otra instance.
        (await host.CreateBindingAsync(service, "ins_2")).Error.Code.Should().Be("binding.resource_in_use");
        (await host.SendAsync<RotateCredentialsHandler, Result>(h => h.Handle(new(id), default)))
            .Error.Code.Should().Be("binding.revocation_pending");
        (await host.SendAsync<DeleteServiceHandler, Result>(h => h.Handle(new(service.Id.ToString()), default)))
            .IsSuccess.Should().BeTrue();

        host.World.Provisioner.OnRevoke = null;
        await host.RevokeAsync(id);
        (await host.LoadAsync(id)).Status.Should().Be(ServiceBindingStatus.Revoked);
    }

    [RequiresContainerRuntimeFact]
    public async Task Real_postgres_role_is_dropped_once_the_service_is_reachable_again()
    {
        await using var host = await BindingTestHost.CreateAsync(postgres);
        var resource = $"app_{Guid.NewGuid():N}"[..16];
        var service = await host.SeedServiceAsync(ServiceType.Postgres, postgres.Port);
        var id = (await host.CreateBindingAsync(service, resource: resource)).Value.Id;
        var creds = host.World.Codec.Decode((await host.LoadAsync(id)).CredentialsCipher);
        (await postgres.CanLoginAsync(creds.Username, creds.Password, resource)).Should().BeTrue();

        host.World.PostgresHost.Host = "contenedor-inexistente.invalid";
        (await host.RevokeAsync(id)).Value.Status.Should().Be("revoke_failed");
        (await postgres.CanLoginAsync(creds.Username, creds.Password, resource)).Should().BeTrue();

        host.World.PostgresHost.Host = "127.0.0.1";
        host.World.Clock.UtcNow += TimeSpan.FromMinutes(1);
        await host.RunWorkerAsync();

        (await host.LoadAsync(id)).Status.Should().Be(ServiceBindingStatus.Revoked);
        (await postgres.CanLoginAsync(creds.Username, creds.Password, resource)).Should().BeFalse();
    }

    [RequiresContainerRuntimeFact]
    public async Task Credential_already_absent_from_real_postgres_counts_as_revoked()
    {
        await using var host = await BindingTestHost.CreateAsync(postgres);
        var resource = $"app_{Guid.NewGuid():N}"[..16];
        var service = await host.SeedServiceAsync(ServiceType.Postgres, postgres.Port);
        var id = (await host.CreateBindingAsync(service, resource: resource)).Value.Id;
        await postgres.ScalarAsync($"DROP DATABASE \"{resource}\"");
        await postgres.ScalarAsync($"DROP ROLE \"{resource}_user\"");

        (await host.RevokeAsync(id)).Value.Status.Should().Be("revoked");
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(6, 32)]
    [InlineData(7, 60)]
    [InlineData(5000, 60)]
    public void Retry_delay_grows_up_to_one_hour(int attempts, int minutes)
        => ServiceBinding.RetryDelay(attempts).Should().Be(TimeSpan.FromMinutes(minutes));
}
