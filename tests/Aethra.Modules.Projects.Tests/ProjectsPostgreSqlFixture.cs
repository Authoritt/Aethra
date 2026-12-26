using Aethra.Modules.Projects.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Aethra.Modules.Projects.Tests;

/// <summary>Un solo contenedor para todas las clases que borran de verdad (transacciones y ExecuteDelete).</summary>
[CollectionDefinition(Name)]
public sealed class ProjectsPostgreSqlCollection : ICollectionFixture<ProjectsPostgreSqlFixture>
{
    public const string Name = "projects-postgresql";
}

/// <summary>
/// PostgreSQL real, con el esquema de las migraciones y la misma estrategia de reintentos que producción.
/// EF InMemory no sirve aquí: sus transacciones no hacen nada y no implementa <c>ExecuteDelete</c>.
/// </summary>
public sealed class ProjectsPostgreSqlFixture : IAsyncLifetime
{
    private const string TemplateDatabase = "projects_template";

    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder()
        .WithImage("postgres:18")
        .Build();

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

        // Se migra una vez y cada prueba clona esa base.
        await ExecuteAsync($"CREATE DATABASE {TemplateDatabase}");
        await using var db = CreateDbContext(ConnectionStringFor(TemplateDatabase));
        await db.Database.MigrateAsync();
    }

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    public async Task<ProjectsDbContext> CreateCleanDbContextAsync()
        => CreateDbContext(await CreateDatabaseAsync());

    public async Task<string> CreateDatabaseAsync()
    {
        var name = $"projects_{Guid.NewGuid():N}";
        await ExecuteAsync($"CREATE DATABASE {name} TEMPLATE {TemplateDatabase}");
        return ConnectionStringFor(name);
    }

    public static ProjectsDbContext CreateDbContext(string connectionString, params IInterceptor[] interceptors)
        => new(new DbContextOptionsBuilder<ProjectsDbContext>()
            .UseNpgsql(connectionString, npgsql =>
            {
                npgsql.EnableRetryOnFailure(3, TimeSpan.FromMilliseconds(50), errorCodesToAdd: null);
                npgsql.MigrationsHistoryTable("__EFMigrationsHistory", "projects");
            })
            .AddInterceptors(interceptors)
            .Options);

    // Sin pool: PostgreSQL no clona una base con conexiones abiertas.
    private string ConnectionStringFor(string database)
        => new NpgsqlConnectionStringBuilder(_container.GetConnectionString())
        {
            Database = database,
            Pooling = false,
        }.ConnectionString;

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_container.GetConnectionString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }
}
