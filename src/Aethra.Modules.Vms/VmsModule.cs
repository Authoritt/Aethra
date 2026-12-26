using Aethra.Modules.Vms.Infrastructure;
using Aethra.Modules.Vms.Infrastructure.Connectivity;
using Aethra.Modules.Vms.Infrastructure.Lookups;
using Aethra.Modules.Vms.Infrastructure.Provisioning;
using Aethra.Modules.Vms.Infrastructure.Security;
using Aethra.Modules.Vms.Presentation;
using Aethra.Shared.Contracts.Vms;
using Aethra.Shared.Infrastructure.Modules;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Aethra.Modules.Vms;

/// <summary>
/// Punto de entrada del módulo Vms. Registra:
/// - DbContext + outbox dispatcher.
/// - <see cref="Authentication.SatelliteTokenAuthHandler"/> para autenticar conexiones SignalR del satélite.
/// - F11.4: codec SSH (DataProtection) + provisioner SSH.NET + cola in-memory + BackgroundService dispatcher.
/// - GH-33: factoría SSH + sondeo y verificación de huella de host.
/// </summary>
public static class VmsModule
{
    public static IServiceCollection AddVmsModule(this IServiceCollection services, IConfiguration configuration)
    {
        var conn = configuration.GetConnectionString("Aethra")
            ?? throw new InvalidOperationException("ConnectionStrings:Aethra no configurado.");
        services.AddAethraModuleDbContext<VmsDbContext>(conn);
        services.AddScoped<Authentication.ISatelliteAuthenticator, Authentication.DbSatelliteAuthenticator>();

        // F11.4 & GH-33 — Auto-install via SSH y verificación de clave de host.
        services.AddSingleton<ISshClientFactory, DefaultSshClientFactory>();
        services.AddScoped<ISshHostKeyProber, RenciSshHostKeyProber>();
        services.AddSingleton<ISshCredentialsCodec, DataProtectionSshCredentialsCodec>();
        services.AddSingleton<IInstallationJobQueue, InMemoryInstallationJobQueue>();
        services.AddScoped<ISshProvisioner, RenciSshProvisioner>();
        services.AddHostedService<InstallationDispatcher>();

        // #19 — VMs que dejan de latir sin que SignalR observe la desconexión.
        services.Configure<SatelliteHeartbeatOptions>(configuration.GetSection("Vms"));
        services.AddHostedService<SatelliteHeartbeatWatchdog>();

        // F12.3 — Read-model cross-module para el pool de previews.
        services.AddScoped<IPreviewVmPool, EfPreviewVmPool>();

        return services;
    }

    public static IEndpointRouteBuilder MapVmsModuleEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapVmsEndpoints();
        app.MapSatelliteHub();
        return app;
    }
}
