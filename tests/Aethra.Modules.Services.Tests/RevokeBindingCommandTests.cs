using Aethra.Modules.Services.Domain;
using Aethra.Modules.Services.Infrastructure;
using Aethra.Modules.Services.Infrastructure.Binding;
using Aethra.Modules.Services.Infrastructure.Provisioning;
using Aethra.Modules.Services.Infrastructure.Reconciliation;
using Aethra.Modules.Services.UseCases.Commands;
using Aethra.Shared.Contracts.Projects;
using Aethra.Shared.Contracts.Services;
using Aethra.Shared.Kernel.Time;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Aethra.Modules.Services.Tests;

public sealed class RevokeBindingCommandTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 18, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Revoke_attempts_remote_revoke_even_when_persisted_state_says_container_missing()
    {
        await using var db = NewDb();
        var service = ManagedService.Adopt("redis", "Redis", ServiceType.Redis, "7", "vm_1", "redis",
            "redis:7-alpine", 6379, "aethra-net", [1], Now);
        service.MarkRuntimeContainerMissing(Now.AddMinutes(1));

        var binding = ServiceBinding.Create(service.Id, "inst_1", "app", [2],
            BindingPermissions.ReadWrite, null, null, Now);
        binding.MarkProvisioned(Now);

        db.ManagedServices.Add(service);
        db.ServiceBindings.Add(binding);
        await db.SaveChangesAsync();

        var provisioner = new RecordingProvisioner(ServiceType.Redis, RevokeOutcome: new(true, null, null));
        var envWriter = new RecordingEnvVarWriter();
        var handler = NewHandler(db, provisioner, envWriter);

        var result = await handler.Handle(new RevokeBindingCommand(binding.Id.ToString()), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        provisioner.RevokeCalls.Should().Be(1);
        envWriter.RemovedSources.Should().ContainSingle($"binding:{binding.Id}");
        (await db.ServiceBindings.SingleAsync()).RevokedAt.Should().Be(Now.AddMinutes(2));
    }

    /// <summary>
    /// GH-71: ningún fallo del servicio, tampoco "no pude conectar", da la credencial por retirada.
    /// </summary>
    [Theory]
    [InlineData("redis.connect_failed", "UnableToConnect")]
    [InlineData("postgres.revoke_failed", "could not connect")]
    [InlineData("rabbit.http_error", "connection refused")]
    [InlineData("redis.acl_failed", "NOPERM this user has no permissions")]
    public async Task Remote_failure_never_ends_as_revoked(string code, string message)
    {
        await using var db = NewDb();
        var service = ManagedService.Adopt("redis", "Redis", ServiceType.Redis, "7", "vm_1", "redis",
            "redis:7-alpine", 6379, "aethra-net", [1], Now);
        var binding = ServiceBinding.Create(service.Id, "inst_1", "app", [2],
            BindingPermissions.ReadWrite, null, null, Now);
        binding.MarkProvisioned(Now);

        db.ManagedServices.Add(service);
        db.ServiceBindings.Add(binding);
        await db.SaveChangesAsync();

        var provisioner = new RecordingProvisioner(ServiceType.Redis, RevokeOutcome: new(false, code, message));
        var envWriter = new RecordingEnvVarWriter();

        var result = await NewHandler(db, provisioner, envWriter)
            .Handle(new RevokeBindingCommand(binding.Id.ToString()), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value.Status.Should().Be("revoke_failed");
        provisioner.RevokeCalls.Should().Be(1);
        envWriter.RemovedSources.Should().ContainSingle($"binding:{binding.Id}");
        var stored = await db.ServiceBindings.SingleAsync();
        stored.RevokedAt.Should().BeNull();
        stored.LastErrorCode.Should().Be(code);
        stored.LastError.Should().Be(message);
        stored.NextAttemptAt.Should().Be(Now.AddMinutes(3));
    }

    private static RevokeBindingHandler NewHandler(ServicesDbContext db, IServiceProvisioner provisioner,
        IEnvVarWriter envWriter)
    {
        var clock = new FixedClock(Now.AddMinutes(2));
        return new RevokeBindingHandler(db, new BindingOperationRunner(db, [provisioner], new StaticBindingCodec(),
            envWriter, new DefaultBindingEnvVarMapper(), clock, NullLogger<BindingOperationRunner>.Instance), clock);
    }

    private static ServicesDbContext NewDb()
        => new(new DbContextOptionsBuilder<ServicesDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options);

    private sealed class FixedClock(DateTimeOffset utcNow) : IClock
    {
        public DateTimeOffset UtcNow => utcNow;
    }

    private sealed class StaticBindingCodec : IBindingCredentialsCodec
    {
        public byte[] Encode(BindingCredentials credentials) => [1];
        public BindingCredentials Decode(byte[] cipher) => new("app_user", "secret");
    }

    private sealed class RecordingEnvVarWriter : IEnvVarWriter
    {
        public List<string> RemovedSources { get; } = [];

        public Task UpsertManyAsync(EnvVarScope scope, string scopeId, string source, IReadOnlyList<EnvVarUpsert> vars, CancellationToken ct)
            => Task.CompletedTask;

        public Task RemoveBySourceAsync(EnvVarScope scope, string scopeId, string source, CancellationToken ct)
        {
            RemovedSources.Add(source);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingProvisioner(ServiceType type, RevokeOutcome RevokeOutcome) : IServiceProvisioner
    {
        public int RevokeCalls { get; private set; }
        public ServiceType SupportedType => type;
        public Task<ProvisionOutcome> ProvisionAsync(ManagedService service, ServiceBinding binding, BindingCredentials newCreds, CancellationToken cancellationToken)
            => Task.FromResult(new ProvisionOutcome(true, null, null));
        public Task<RevokeOutcome> RevokeAsync(ManagedService service, ServiceBinding binding, BindingCredentials credentials, CancellationToken cancellationToken)
        {
            RevokeCalls++;
            return Task.FromResult(RevokeOutcome);
        }
        public Task<RotateOutcome> RotateAsync(ManagedService service, ServiceBinding binding, BindingCredentials newCreds, CancellationToken cancellationToken)
            => Task.FromResult(new RotateOutcome(true, null, null));
        public Task<TestOutcome> TestConnectionAsync(ManagedService service, CancellationToken cancellationToken)
            => Task.FromResult(new TestOutcome(true, "ok"));
    }
}
