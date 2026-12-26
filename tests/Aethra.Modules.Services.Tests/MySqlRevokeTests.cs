using Aethra.Modules.Services.Domain;
using Aethra.Modules.Services.Infrastructure.Provisioning;
using Aethra.Shared.Contracts.Services;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using MySqlConnector;
using Xunit;

namespace Aethra.Modules.Services.Tests;

/// <summary>GH-71: el revoke de MySQL/MariaDB se tragaba el fallo de DROP USER y daba la credencial por retirada.</summary>
public sealed class MySqlRevokeTests : IAsyncLifetime
{
    private readonly IContainer? _container = ContainerRuntime.UnavailableReason is null
        ? new ContainerBuilder().WithImage("mariadb:11.4")
            .WithEnvironment("MARIADB_ROOT_PASSWORD", "root")
            .WithPortBinding(3306, assignRandomHostPort: true)
            .WithTmpfsMount("/var/lib/mysql")
            .Build()
        : null;

    public async Task InitializeAsync()
    {
        if (_container is null) { return; }
        await _container.StartAsync();
        // MariaDB no abre red hasta terminar de inicializarse, así que poder entrar es la señal de que está
        // lista. Preguntarlo por la API del contenedor cada segundo falla con el equipo cargado.
        for (var deadline = DateTime.UtcNow.AddMinutes(5); ; await Task.Delay(500))
        {
            try
            {
                await ExecuteAsync("SELECT 1");
                return;
            }
            catch (MySqlException) when (DateTime.UtcNow < deadline)
            {
            }
        }
    }

    public Task DisposeAsync() => _container?.DisposeAsync().AsTask() ?? Task.CompletedTask;

    [RequiresContainerRuntimeFact]
    public async Task Revoke_reports_success_only_when_the_user_is_gone()
    {
        var service = ManagedService.Adopt("db", "db", ServiceType.MariaDB, "11", "vm_1", "db", "mariadb",
            _container!.GetMappedPublicPort(3306), "aethra-net", [1], DateTimeOffset.UnixEpoch);
        var binding = ServiceBinding.Create(service.Id, "ins_1", "app", [1], BindingPermissions.ReadWrite, null, null,
            DateTimeOffset.UnixEpoch);
        var creds = new BindingCredentials("app_user", "secreta");
        (await Provisioner("root", "root").ProvisionAsync(service, binding, creds, default)).Success.Should().BeTrue();
        await ExecuteAsync("CREATE USER 'limitado'@'%' IDENTIFIED BY 'x'");
        await ExecuteAsync("GRANT SELECT ON mysql.* TO 'limitado'@'%'");

        var denied = await Provisioner("limitado", "x").RevokeAsync(service, binding, creds, default);

        denied.Success.Should().BeFalse("el usuario sigue existiendo");
        (await ExecuteAsync("SELECT COUNT(*) FROM mysql.user WHERE user = 'app_user'")).Should().Be(1);

        (await Provisioner("root", "root").RevokeAsync(service, binding, creds, default)).Success.Should().BeTrue();
        (await ExecuteAsync("SELECT COUNT(*) FROM mysql.user WHERE user = 'app_user'")).Should().Be(0);
        (await Provisioner("root", "root").RevokeAsync(service, binding, creds, default)).Success
            .Should().BeTrue("ya no existe, que es lo que se buscaba");
    }

    private static MariaDbProvisioner Provisioner(string user, string password)
        => new(new BindingTestWorld.SwitchableHost(), new FixedAdminCodec(new(user, password)),
            NullLogger<MariaDbProvisioner>.Instance);

    private async Task<long> ExecuteAsync(string sql)
    {
        await using var conn = new MySqlConnection(
            $"Server=127.0.0.1;Port={_container!.GetMappedPublicPort(3306)};Uid=root;Pwd=root");
        await conn.OpenAsync();
        await using var cmd = new MySqlCommand(sql, conn);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync() ?? 0, System.Globalization.CultureInfo.InvariantCulture);
    }
}
