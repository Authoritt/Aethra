using Aethra.Modules.Services.Domain;
using Aethra.Modules.Services.Infrastructure.Provisioning;
using Aethra.Modules.Services.Infrastructure.Reconciliation;
using Aethra.Shared.Contracts.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Aethra.Modules.Services.Tests;

/// <summary>
/// GH-74: la credencial nueva se guarda antes de tocar el servicio. Se falle donde se falle, reintentar deja
/// el servicio, las env vars y el binding con la misma contraseña.
/// </summary>
public sealed class DurableCredentialRotationTests(ServicesPostgreSqlFixture postgres)
    : IClassFixture<ServicesPostgreSqlFixture>
{
    private const string User = "app_user";

    [RequiresContainerRuntimeFact]
    public async Task Successful_rotation_leaves_the_same_new_password_everywhere()
    {
        await using var host = await BindingTestHost.CreateAsync(postgres);
        var id = (await host.CreateBindingAsync(await host.SeedServiceAsync())).Value.Id;
        var before = host.World.Provisioner.Users[User];

        var result = await host.RotateAsync(id);

        result.Value.Status.Should().Be("ready");
        result.Value.RotationRequestedAt.Should().BeNull();
        host.World.Provisioner.Users[User].Should().NotBe(before);
        await AssertConvergedAsync(host, id);
    }

    [RequiresContainerRuntimeFact]
    public async Task Failure_after_the_remote_change_converges_to_the_same_password_after_a_restart()
    {
        await using var host = await BindingTestHost.CreateAsync(postgres);
        var id = (await host.CreateBindingAsync(await host.SeedServiceAsync())).Value.Id;
        host.World.EnvVars.Failure = new InvalidOperationException("bd caída");

        var result = await host.RotateAsync(id);

        result.IsSuccess.Should().BeTrue();
        result.Value.Status.Should().Be("rotation_failed");
        result.Value.LastErrorCode.Should().Be("binding.rotate_error");
        var applied = host.World.Provisioner.Users[User];
        Password(host, (await host.LoadAsync(id)).PendingCredentialsCipher!).Should()
            .Be(applied, "la que ya acepta el servicio tiene que estar guardada");

        host.World.EnvVars.Failure = null;
        host.World.Clock.UtcNow += TimeSpan.FromMinutes(1);
        await using var restarted = host.Restart();
        await restarted.RunWorkerAsync();

        host.World.Provisioner.Users[User].Should().Be(applied);
        await AssertConvergedAsync(restarted, id);
    }

    [RequiresContainerRuntimeFact]
    public async Task Failure_saving_the_result_converges_once_the_lease_expires()
    {
        await using var host = await BindingTestHost.CreateAsync(postgres);
        var id = (await host.CreateBindingAsync(await host.SeedServiceAsync())).Value.Id;
        // Deja guardar la petición y hace fallar justo el último guardado.
        await ExecuteAsync(host, "ALTER TABLE services.service_bindings ADD CONSTRAINT fail_final_save CHECK (last_rotated_at IS NULL)");

        await host.Invoking(h => h.RotateAsync(id)).Should().ThrowAsync<DbUpdateException>();

        var applied = host.World.Provisioner.Users[User];
        var stored = await host.LoadAsync(id);
        stored.Status.Should().Be(ServiceBindingStatus.RotationPending);
        Password(host, stored.PendingCredentialsCipher!).Should().Be(applied);

        await ExecuteAsync(host, "ALTER TABLE services.service_bindings DROP CONSTRAINT fail_final_save");
        host.World.Clock.UtcNow += BindingOperationRunner.Lease;
        await host.RunWorkerAsync();

        host.World.Provisioner.Users[User].Should().Be(applied);
        await AssertConvergedAsync(host, id);
    }

    [RequiresContainerRuntimeFact]
    public async Task Repeating_the_request_resumes_the_pending_rotation_instead_of_starting_another()
    {
        await using var host = await BindingTestHost.CreateAsync(postgres);
        var id = (await host.CreateBindingAsync(await host.SeedServiceAsync())).Value.Id;
        var before = host.World.Provisioner.Users[User];
        host.World.Provisioner.OnRotate = () => Task.FromResult(new RotateOutcome(false, "redis.acl_failed", "caído"));

        (await host.RotateAsync(id)).Value.LastErrorCode.Should().Be("redis.acl_failed");
        host.World.Provisioner.Users[User].Should().Be(before);
        Password(host, (await host.LoadAsync(id)).CredentialsCipher).Should().Be(before);

        host.World.Provisioner.OnRotate = null;
        (await host.RotateAsync(id)).Value.Status.Should().Be("ready");

        host.World.Provisioner.RotatedPasswords.Should().HaveCount(2);
        host.World.Provisioner.RotatedPasswords.Distinct().Should().ContainSingle();
        await AssertConvergedAsync(host, id);
    }

    [RequiresContainerRuntimeFact]
    public async Task Concurrent_requests_apply_a_single_password()
    {
        await using var host = await BindingTestHost.CreateAsync(postgres);
        await using var replica = host.Restart();
        var id = (await host.CreateBindingAsync(await host.SeedServiceAsync())).Value.Id;
        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource<RotateOutcome>();
        host.World.Provisioner.OnRotate = () =>
        {
            started.TrySetResult();
            return release.Task;
        };

        var first = host.RotateAsync(id);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        (await replica.RotateAsync(id)).Value.Status.Should().Be("rotation_pending");
        release.SetResult(new RotateOutcome(true, null, null));

        (await first).Value.Status.Should().Be("ready");
        host.World.Provisioner.RotatedPasswords.Should().ContainSingle();
        await AssertConvergedAsync(host, id);
    }

    [RequiresContainerRuntimeFact]
    public async Task Revoking_a_failed_rotation_discards_it()
    {
        await using var host = await BindingTestHost.CreateAsync(postgres);
        var id = (await host.CreateBindingAsync(await host.SeedServiceAsync())).Value.Id;
        host.World.EnvVars.Failure = new InvalidOperationException("bd caída");
        await host.RotateAsync(id);
        host.World.EnvVars.Failure = null;

        (await host.RevokeAsync(id)).Value.Status.Should().Be("revoked");

        (await host.LoadAsync(id)).PendingCredentialsCipher.Should().BeNull();
        host.World.Provisioner.Users.Should().BeEmpty();
    }

    [RequiresContainerRuntimeFact]
    public async Task Revoking_during_a_rotation_waits_for_it_and_leaves_no_credential_behind()
    {
        await using var host = await BindingTestHost.CreateAsync(postgres);
        var id = (await host.CreateBindingAsync(await host.SeedServiceAsync())).Value.Id;
        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource<RotateOutcome>();
        host.World.Provisioner.OnRotate = () =>
        {
            started.TrySetResult();
            return release.Task;
        };
        var rotation = host.RotateAsync(id);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));

        (await host.RevokeAsync(id)).Value.Status.Should().Be("revoke_pending");
        host.World.Provisioner.RevokeCalls.Should().Be(0);
        release.SetResult(new RotateOutcome(true, null, null));
        (await rotation).Error.Code.Should().Be("binding.revocation_pending");

        host.World.Clock.UtcNow += BindingOperationRunner.Lease;
        await host.RunWorkerAsync();

        (await host.LoadAsync(id)).Status.Should().Be(ServiceBindingStatus.Revoked);
        host.World.Provisioner.Users.Should().BeEmpty();
        host.World.EnvVars.BySource.Should().BeEmpty("la rotación las volvió a escribir después de pedir la revocación");
    }

    [RequiresContainerRuntimeFact]
    public async Task Real_postgres_accepts_only_the_password_the_app_receives()
    {
        await using var host = await BindingTestHost.CreateAsync(postgres);
        var resource = $"app_{Guid.NewGuid():N}"[..16];
        var service = await host.SeedServiceAsync(ServiceType.Postgres, postgres.Port);
        var id = (await host.CreateBindingAsync(service, resource: resource)).Value.Id;
        var before = Password(host, (await host.LoadAsync(id)).CredentialsCipher);
        host.World.EnvVars.Failure = new InvalidOperationException("bd caída");
        (await host.RotateAsync(id)).Value.Status.Should().Be("rotation_failed");

        host.World.EnvVars.Failure = null;
        host.World.Clock.UtcNow += TimeSpan.FromMinutes(1);
        await host.RunWorkerAsync();

        var stored = await host.LoadAsync(id);
        stored.Status.Should().Be(ServiceBindingStatus.Ready);
        var after = Password(host, stored.CredentialsCipher);
        EnvPassword(host, id).Should().Be(after);
        (await postgres.CanLoginAsync($"{resource}_user", after, resource)).Should().BeTrue();
        (await postgres.CanLoginAsync($"{resource}_user", before, resource)).Should().BeFalse();
    }

    private static async Task AssertConvergedAsync(BindingTestHost host, string id)
    {
        var binding = await host.LoadAsync(id);
        binding.Status.Should().Be(ServiceBindingStatus.Ready);
        binding.PendingCredentialsCipher.Should().BeNull();
        binding.LastRotatedAt.Should().Be(host.World.Clock.UtcNow);
        var remote = host.World.Provisioner.Users[User];
        Password(host, binding.CredentialsCipher).Should().Be(remote);
        EnvPassword(host, id).Should().Be(remote);
    }

    private static string Password(BindingTestHost host, byte[] cipher) => host.World.Codec.Decode(cipher).Password;

    private static string EnvPassword(BindingTestHost host, string id)
        => host.World.EnvVars.BySource[$"binding:{id}"]
            .Single(v => v.Key.EndsWith("_PASSWORD", StringComparison.Ordinal)).Value;

    private static Task<int> ExecuteAsync(BindingTestHost host, string sql)
        => host.QueryAsync(db => db.Database.ExecuteSqlRawAsync(sql));
}
