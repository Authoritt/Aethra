using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Aethra.Api.Tests;

/// <summary>PostgreSQL real para las pruebas que arrancan el host completo contra una BD.</summary>
public sealed class ApiPostgreSqlFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder()
        .WithImage("postgres:18")
        .Build();

    public async Task InitializeAsync()
    {
        // Docker.DotNet da 100 ms para conectar al named pipe de Docker/Podman en Windows; con varias clases
        // arrancando contenedores a la vez el pipe esta ocupado y expira. Es transitorio: se reintenta.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await _container.StartAsync();
                return;
            }
            catch (TimeoutException) when (attempt < 10)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt));
            }
        }
    }

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    public async Task<string> CreateDatabaseAsync()
    {
        var name = $"api_{Guid.NewGuid():N}";
        await using var connection = new NpgsqlConnection(_container.GetConnectionString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"CREATE DATABASE \"{name}\"";
        await command.ExecuteNonQueryAsync();

        return new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Database = name }.ConnectionString;
    }
}
