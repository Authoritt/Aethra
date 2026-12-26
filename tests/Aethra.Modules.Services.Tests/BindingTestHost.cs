using System.Collections.Concurrent;
using System.Text.Json;
using Aethra.Modules.Services.Domain;
using Aethra.Modules.Services.Infrastructure;
using Aethra.Modules.Services.Infrastructure.Binding;
using Aethra.Modules.Services.Infrastructure.Provisioning;
using Aethra.Modules.Services.Infrastructure.Reconciliation;
using Aethra.Modules.Services.UseCases.Commands;
using Aethra.Modules.Services.UseCases.Dtos;
using Aethra.Shared.Contracts.Projects;
using Aethra.Shared.Contracts.Services;
using Aethra.Shared.Kernel.Results;
using Aethra.Shared.Kernel.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Aethra.Modules.Services.Tests;

/// <summary>
/// Un proceso del central (contenedor de DI propio) sobre una base de datos que puede compartir con
/// otros: <see cref="Restart"/> simula un reinicio o una segunda réplica.
/// </summary>
internal sealed class BindingTestHost : IAsyncDisposable
{
    public static readonly AdminCredentials Admin = new("postgres", "postgres");
    private readonly string _connectionString;
    private readonly ServiceProvider _provider;
    private readonly BindingOperationsWorker _worker;

    private BindingTestHost(string connectionString, BindingTestWorld world)
    {
        _connectionString = connectionString;
        World = world;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ServicesDbContext>(o => o.UseNpgsql(connectionString, n =>
        {
            n.EnableRetryOnFailure(3, TimeSpan.FromSeconds(2), null);
            n.MigrationsHistoryTable("__EFMigrationsHistory", "services");
        }));
        services.AddSingleton<IClock>(world.Clock);
        services.AddSingleton<IInstanceLookup, AnyInstance>();
        services.AddSingleton<IEnvVarWriter>(world.EnvVars);
        services.AddSingleton<IBindingEnvVarMapper, DefaultBindingEnvVarMapper>();
        services.AddSingleton<IBindingCredentialsCodec>(world.Codec);
        services.AddSingleton<IServiceProvisioner>(world.Provisioner);
        services.AddSingleton<IServiceProvisioner>(new PostgresProvisioner(world.PostgresHost,
            new FixedAdminCodec(Admin), NullLogger<PostgresProvisioner>.Instance));
        services.AddScoped<BindingOperationRunner>();
        services.AddScoped<RevokeBindingHandler>();
        services.AddScoped<RotateCredentialsHandler>();
        services.AddScoped<CreateBindingHandler>();
        services.AddScoped<DeleteServiceHandler>();
        _provider = services.BuildServiceProvider();
        _worker = new BindingOperationsWorker(_provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<BindingOperationsWorker>.Instance);
    }

    public BindingTestWorld World { get; }

    public static async Task<BindingTestHost> CreateAsync(ServicesPostgreSqlFixture postgres)
    {
        var host = new BindingTestHost(await postgres.CreateDatabaseAsync(), new BindingTestWorld());
        await host.QueryAsync(async db =>
        {
            await db.Database.MigrateAsync();
            return 0;
        });
        return host;
    }

    public BindingTestHost Restart() => new(_connectionString, World);

    public async Task<ManagedService> SeedServiceAsync(ServiceType type = ServiceType.Redis, int port = 6379)
    {
        var slug = $"svc-{Guid.NewGuid():N}"[..20];
        var service = ManagedService.Adopt(slug, slug, type, "18", "vm_1", slug, "image", port, "aethra-net", [1],
            World.Clock.UtcNow);
        await QueryAsync(async db =>
        {
            db.ManagedServices.Add(service);
            return await db.SaveChangesAsync();
        });
        return service;
    }

    public Task<Result<ServiceBindingDto>> CreateBindingAsync(ManagedService service, string instanceId = "ins_1",
        string? resource = "app")
        => SendAsync<CreateBindingHandler, Result<ServiceBindingDto>>(h => h.Handle(new CreateBindingCommand(
            service.Id.ToString(), instanceId, resource, BindingPermissions.ReadWrite, null, null), default));

    public Task<Result<ServiceBindingDto>> RotateAsync(string bindingId)
        => SendAsync<RotateCredentialsHandler, Result<ServiceBindingDto>>(h => h.Handle(new(bindingId), default));

    public Task<Result<ServiceBindingDto>> RevokeAsync(string bindingId)
        => SendAsync<RevokeBindingHandler, Result<ServiceBindingDto>>(h => h.Handle(new(bindingId), default));

    public Task<TResult> SendAsync<THandler, TResult>(Func<THandler, Task<TResult>> send) where THandler : notnull
        => InScopeAsync(sp => send(sp.GetRequiredService<THandler>()));

    public Task RunWorkerAsync() => _worker.RunDueAsync(CancellationToken.None);

    public Task<ServiceBinding> LoadAsync(string bindingId)
        => QueryAsync(async db => (await db.ServiceBindings.AsNoTracking().ToListAsync())
            .Single(b => b.Id.ToString() == bindingId));

    /// <summary>Deja la fila como un proceso muerto a mitad de intento.</summary>
    public Task SimulateCrashDuringRevokeAsync(string bindingId)
        => QueryAsync(async db =>
        {
            var binding = (await db.ServiceBindings.ToListAsync()).Single(b => b.Id.ToString() == bindingId);
            binding.RequestRevoke(World.Clock.UtcNow);
            binding.BeginAttempt(World.Clock.UtcNow, BindingOperationRunner.Lease);
            return await db.SaveChangesAsync();
        });

    public Task<T> QueryAsync<T>(Func<ServicesDbContext, Task<T>> query)
        => InScopeAsync(sp => query(sp.GetRequiredService<ServicesDbContext>()));

    public async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = _provider.CreateAsyncScope();
        return await action(scope.ServiceProvider);
    }

    public async ValueTask DisposeAsync()
    {
        _worker.Dispose();
        await _provider.DisposeAsync();
    }

    private sealed class AnyInstance : IInstanceLookup
    {
        public Task<InstanceForDeployView?> GetByIdAsync(string instanceId, CancellationToken ct)
            => Task.FromResult<InstanceForDeployView?>(new(instanceId, "tpl_1", "cli_1", "prj_1",
                instanceId, "prod", "vm_1", instanceId, false, null, null, null));
        public Task<IReadOnlyList<InstanceForDeployView>> FindByTemplateAsync(string templateId, bool autoDeployOnly,
            CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<InstanceForDeployView>> FindByTrackedRefAsync(string templateId, string gitRef,
            bool autoDeployOnly, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<InstanceForDeployView>> FindByClientAsync(string clientId, CancellationToken ct)
            => throw new NotSupportedException();
    }
}

/// <summary>Lo que hay fuera del proceso y sobrevive a un reinicio: reloj, servicios externos y env vars.</summary>
internal sealed class BindingTestWorld
{
    public MutableClock Clock { get; } = new();
    public FakeProvisioner Provisioner { get; } = new();
    public FakeEnvVars EnvVars { get; } = new();
    public JsonBindingCodec Codec { get; } = new();
    public SwitchableHost PostgresHost { get; } = new();

    internal sealed class MutableClock : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
    }

    internal sealed class SwitchableHost : IManagedServiceHostResolver
    {
        public string Host { get; set; } = "127.0.0.1";
        public Task<string> ResolveAsync(ManagedService service, CancellationToken cancellationToken)
            => Task.FromResult(Host);
        public Task<int> ResolveManagementPortAsync(ManagedService service, CancellationToken cancellationToken)
            => Task.FromResult(service.InternalPort);
    }

    internal sealed class JsonBindingCodec : IBindingCredentialsCodec
    {
        public bool Unreadable { get; set; }
        public byte[] Encode(BindingCredentials credentials) => JsonSerializer.SerializeToUtf8Bytes(credentials);
        public BindingCredentials Decode(byte[] cipher) => Unreadable
            ? throw new System.Security.Cryptography.CryptographicException("key ring perdido")
            : JsonSerializer.Deserialize<BindingCredentials>(cipher)!;
    }

    internal sealed class FakeEnvVars : IEnvVarWriter
    {
        public ConcurrentDictionary<string, IReadOnlyList<EnvVarUpsert>> BySource { get; } = new();
        public Exception? Failure { get; set; }

        public Task UpsertManyAsync(EnvVarScope scope, string scopeId, string source,
            IReadOnlyList<EnvVarUpsert> vars, CancellationToken ct)
        {
            if (Failure is not null) { throw Failure; }
            BySource[source] = vars;
            return Task.CompletedTask;
        }

        public Task RemoveBySourceAsync(EnvVarScope scope, string scopeId, string source, CancellationToken ct)
        {
            if (Failure is not null) { throw Failure; }
            BySource.TryRemove(source, out _);
            return Task.CompletedTask;
        }
    }

    /// <summary>Servicio externo simulado (Redis): guarda usuario y contraseña como lo haría el real.</summary>
    internal sealed class FakeProvisioner : IServiceProvisioner
    {
        private int _revokeCalls;
        public ConcurrentDictionary<string, string> Users { get; } = new();
        public Func<Task<RevokeOutcome>>? OnRevoke { get; set; }
        public int RevokeCalls => _revokeCalls;
        public Func<Task<RotateOutcome>>? OnRotate { get; set; }
        public ConcurrentQueue<string> RotatedPasswords { get; } = new();
        public ServiceType SupportedType => ServiceType.Redis;

        public Task<ProvisionOutcome> ProvisionAsync(ManagedService service, ServiceBinding binding,
            BindingCredentials newCreds, CancellationToken cancellationToken)
        {
            Users[newCreds.Username] = newCreds.Password;
            return Task.FromResult(new ProvisionOutcome(true, null, null));
        }

        public async Task<RevokeOutcome> RevokeAsync(ManagedService service, ServiceBinding binding,
            BindingCredentials credentials, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _revokeCalls);
            var outcome = OnRevoke is null ? new RevokeOutcome(true, null, null) : await OnRevoke();
            if (outcome.Success)
            {
                Users.TryRemove(credentials.Username, out _);
            }
            return outcome;
        }

        public async Task<RotateOutcome> RotateAsync(ManagedService service, ServiceBinding binding,
            BindingCredentials newCreds, CancellationToken cancellationToken)
        {
            RotatedPasswords.Enqueue(newCreds.Password);
            var outcome = OnRotate is null ? new RotateOutcome(true, null, null) : await OnRotate();
            if (outcome.Success)
            {
                Users[newCreds.Username] = newCreds.Password;
            }
            return outcome;
        }

        public Task<TestOutcome> TestConnectionAsync(ManagedService service, CancellationToken cancellationToken)
            => Task.FromResult(new TestOutcome(true, "ok"));
    }
}

internal sealed class FixedAdminCodec(AdminCredentials admin) : IAdminCredentialsCodec
{
    public byte[] Encode(AdminCredentials credentials) => [1];
    public AdminCredentials Decode(byte[] cipher) => admin;
}

public sealed class ServicesPostgreSqlFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer? _container = ContainerRuntime.UnavailableReason is null
        ? new PostgreSqlBuilder().WithImage("postgres:18").WithTmpfsMount("/var/lib/postgresql").Build()
        : null;

    /// <summary>El mismo contenedor hace también de servicio gestionado en las pruebas con Postgres real.</summary>
    public int Port => _container!.GetMappedPublicPort(5432);

    public Task InitializeAsync() => _container?.StartAsync() ?? Task.CompletedTask;

    public Task DisposeAsync() => _container?.DisposeAsync().AsTask() ?? Task.CompletedTask;

    public async Task<string> CreateDatabaseAsync()
    {
        var name = $"services_{Guid.NewGuid():N}";
        await ScalarAsync($"CREATE DATABASE \"{name}\"");
        return new NpgsqlConnectionStringBuilder(_container!.GetConnectionString()) { Database = name }.ConnectionString;
    }

    public async Task<object?> ScalarAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(_container!.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return await cmd.ExecuteScalarAsync();
    }

    public async Task<bool> CanLoginAsync(string username, string password, string database)
    {
        var builder = new NpgsqlConnectionStringBuilder(_container!.GetConnectionString())
        {
            Username = username, Password = password, Database = database, Pooling = false,
        };
        await using var conn = new NpgsqlConnection(builder.ConnectionString);
        try
        {
            await conn.OpenAsync();
            return true;
        }
        catch (PostgresException)
        {
            return false;
        }
    }
}
