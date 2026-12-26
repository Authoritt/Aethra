using Aethra.Modules.Vms.Authentication;
using Aethra.Modules.Vms.Domain;
using Aethra.Modules.Vms.Infrastructure;
using Aethra.Shared.Contracts.Containers;
using Aethra.Shared.Contracts.Vms;
using Aethra.Shared.Infrastructure.Outbox;
using Aethra.Shared.Kernel.Time;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Aethra.Modules.Vms.Presentation;

/// <summary>
/// Hub SignalR del satélite. El satélite envía:
/// - <c>Handshake</c>: una sola vez al conectarse.
/// - <c>ReportMetrics</c>: cada 5s.
/// - <c>ReportContainers</c>: cada 10s.
/// El central nunca llama métodos del satélite (por ahora — eso será F4 con BuildImage/RunContainer).
/// </summary>
[Authorize(AuthenticationSchemes = SatelliteAuthSchemes.TokenHeader)]
public sealed class SatelliteHub(
    VmsDbContext db,
    IClock clock,
    IIntegrationEventBus integrationBus,
    ISatelliteConnectionRegistry registry,
    ISatelliteRpcCallbacks rpcCallbacks,
    ILogger<SatelliteHub> logger) : Hub
{
    private static readonly TimeSpan DisconnectionTimeout = TimeSpan.FromSeconds(15);

    public override async Task OnConnectedAsync()
    {
        var vmId = ResolveVmId();
        if (vmId is null)
        {
            Context.Abort();
            return;
        }
        logger.LogInformation("Satélite conectado para VM {VmId} con connectionId={Conn}",
            vmId, Context.ConnectionId);
        await Groups.AddToGroupAsync(Context.ConnectionId, GroupName(vmId.Value));

        // F9.8C: registro de conexión central → satélite (vmId → connectionId) para que
        // SignalRSatelliteRpcClient pueda chequear "está conectado?" antes de mandar comandos.
        // F9.10 D1: registry inyectado por ctor (antes se resolvía via Context.GetHttpContext()
        // que puede estar disposed post-handshake).
        registry.Register(vmId.Value.ToString()!, Context.ConnectionId);

        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        var vmId = ResolveVmId();
        if (vmId is not null)
        {
            // F9.8C: desregistrar antes de hacer el resto para que cualquier RPC en vuelo
            // detecte rápidamente que el satélite ya no está disponible.
            registry.Unregister(vmId.Value.ToString()!, Context.ConnectionId);

            // Si sigue registrado es que el satélite ya volvió con otra conexión: este cierre tardío
            // no puede marcar como caída a una VM que está conectada.
            if (!registry.IsConnected(vmId.Value.ToString()!))
            {
                await RecordDisconnectionAsync(vmId.Value, exception);
            }
        }
        await base.OnDisconnectedAsync(exception);
    }

    private async Task RecordDisconnectionAsync(VmId vmId, Exception? exception)
    {
        // NO Context.ConnectionAborted: aquí SignalR ya lo canceló, y con él ni se guardaba el estado
        // ni salía el evento. El límite evita que una BD colgada retenga el cierre para siempre.
        using var timeout = new CancellationTokenSource(DisconnectionTimeout);
        var vm = await db.Vms.FindAsync([vmId], timeout.Token);
        // Ya dada por perdida por el vigilante de latidos: no se anuncia dos veces.
        if (vm is null || vm.Status == VmStatus.Disconnected)
        {
            return;
        }
        vm.RecordDisconnected(exception?.Message, clock.UtcNow);
        await db.SaveChangesAsync(timeout.Token);
        await integrationBus.PublishAsync(new SatelliteDisconnectedEvent(
            vmId.ToString(), exception?.Message ?? "client_closed"), timeout.Token);
    }

    public async Task Handshake(SatelliteHandshake info)
    {
        var vmId = ResolveVmId() ?? throw new HubException("VM no resoluble.");
        var vm = await db.Vms.FindAsync([vmId], Context.ConnectionAborted)
            ?? throw new HubException($"VM {vmId} no existe.");

        vm.RecordConnected(info.Hostname, info.KernelVersion, info.CpuModel, info.CpuCores,
            info.TotalMemoryBytes, info.AgentVersion, clock.UtcNow, info.ContainerRuntime,
            info.ContainerRuntimeVersion, info.RootDiskTotalBytes, info.RootDiskAvailableBytes,
            info.RuntimeSocketAccessible, info.DataVolumePath, info.DataVolumeTotalBytes,
            info.DataVolumeAvailableBytes);
        await db.SaveChangesAsync(Context.ConnectionAborted);

        await integrationBus.PublishAsync(new SatelliteConnectedEvent(
            VmId: vmId.ToString()!,
            Hostname: info.Hostname,
            KernelVersion: info.KernelVersion,
            CpuModel: info.CpuModel,
            CpuCores: info.CpuCores,
            TotalMemoryBytes: info.TotalMemoryBytes), Context.ConnectionAborted);
    }

    /// <summary>
    /// El satélite envía un snapshot de métricas. Lo publicamos como integration event
    /// para que <c>Modules.Metrics</c> lo persista y <c>DashboardHub</c> lo reenvíe al frontend.
    /// </summary>
    public async Task ReportMetrics(VmMetricSnapshot snapshot)
    {
        var vmId = ResolveVmId() ?? throw new HubException("VM no resoluble.");
        // F11.4: cada métrica es un heartbeat. Tocamos LastSeenAt para que la UI pueda
        // mostrar "última actividad hace 5s" y para que el provisioner SSH pueda confirmar
        // que el satélite está vivo aun si el handshake ya pasó.
        var vm = await db.Vms.FindAsync([vmId], Context.ConnectionAborted);
        if (vm is not null)
        {
            var recovered = vm.RecordHeartbeat(clock.UtcNow);
            await db.SaveChangesAsync(Context.ConnectionAborted);
            if (recovered)
            {
                await AnnounceRecoveryAsync(vm);
            }
        }
        await integrationBus.PublishAsync(
            new VmMetricsReportedEvent(vmId.ToString()!, snapshot),
            Context.ConnectionAborted);
    }

    /// <summary>La VM volvió a latir por la misma conexión tras darla por perdida: vuelve a ser destino.</summary>
    private async Task AnnounceRecoveryAsync(Vm vm)
    {
        var vmId = vm.Id.ToString();
        if (!registry.IsConnected(vmId))
        {
            registry.Register(vmId, Context.ConnectionId);
        }
        logger.LogInformation("VM {VmId} volvió a latir y pasa a Connected", vmId);
        await integrationBus.PublishAsync(new SatelliteConnectedEvent(
            VmId: vmId,
            Hostname: vm.Hostname ?? string.Empty,
            KernelVersion: vm.KernelVersion ?? string.Empty,
            CpuModel: vm.CpuModel ?? string.Empty,
            CpuCores: vm.CpuCores ?? 0,
            TotalMemoryBytes: vm.TotalMemoryBytes ?? 0), Context.ConnectionAborted);
    }

    public async Task ReportContainers(ContainerListSnapshot snapshot)
    {
        var vmId = ResolveVmId() ?? throw new HubException("VM no resoluble.");
        await integrationBus.PublishAsync(
            new ContainersReportedEvent(vmId.ToString()!, snapshot),
            Context.ConnectionAborted);
    }

    // -------------------------------------------------------------------------
    // Respuestas RPC del satélite (canal central → satélite → central). El satélite
    // invoca estos métodos como callback al request original; cada uno resuelve el
    // TaskCompletionSource pendiente registrado por SignalRSatelliteRpcClient.
    // -------------------------------------------------------------------------

    public Task BuildImageResponse(BuildImageResponse response)
    {
        rpcCallbacks.CompleteRequest(response.CorrelationId, response);
        return Task.CompletedTask;
    }

    public Task RunContainerResponse(RunContainerResponse response)
    {
        rpcCallbacks.CompleteRequest(response.CorrelationId, response);
        return Task.CompletedTask;
    }

    public Task StopContainerAck(string correlationId)
    {
        rpcCallbacks.CompleteRequest(correlationId, new object());
        return Task.CompletedTask;
    }

    public Task RestartContainerAck(string correlationId)
    {
        rpcCallbacks.CompleteRequest(correlationId, new object());
        return Task.CompletedTask;
    }

    public Task RemoveContainerAck(string correlationId)
    {
        rpcCallbacks.CompleteRequest(correlationId, new object());
        return Task.CompletedTask;
    }

    public Task ListContainersResponse(ListContainersResponse response)
    {
        rpcCallbacks.CompleteRequest(response.CorrelationId, response);
        return Task.CompletedTask;
    }

    public Task ExecInContainerResponse(ExecInContainerResponse response)
    {
        rpcCallbacks.CompleteRequest(response.CorrelationId, response);
        return Task.CompletedTask;
    }

    public Task StoreFileResponse(StoreFileResponse response)
    {
        rpcCallbacks.CompleteRequest(response.CorrelationId, response);
        return Task.CompletedTask;
    }

    public Task ReadFileResponse(ReadFileResponse response)
    {
        rpcCallbacks.CompleteRequest(response.CorrelationId, response);
        return Task.CompletedTask;
    }

    public Task DeleteFileAck(string correlationId)
    {
        rpcCallbacks.CompleteRequest(correlationId, new object());
        return Task.CompletedTask;
    }

    public Task RpcFailed(string correlationId, string errorMessage)
    {
        rpcCallbacks.FailRequest(correlationId, new InvalidOperationException(errorMessage));
        return Task.CompletedTask;
    }

    public Task LogChunkPush(LogChunk chunk)
    {
        rpcCallbacks.PushLogChunk(chunk);
        return Task.CompletedTask;
    }

    public Task LogStreamCompleted(string correlationId, string? errorMessage)
    {
        rpcCallbacks.CompleteStream(
            correlationId,
            errorMessage is null ? null : new InvalidOperationException(errorMessage));
        return Task.CompletedTask;
    }

    private VmId? ResolveVmId()
    {
        var claim = Context.User?.FindFirst(SatelliteAuthSchemes.VmIdClaim)?.Value;
        if (string.IsNullOrWhiteSpace(claim))
        {
            return null;
        }
        return Aethra.Shared.Kernel.Ids.AethraId.TryParse(claim, out var parsed)
            ? new VmId(parsed.Value)
            : null;
    }

    public static string GroupName(VmId id) => $"vm:{id}";
}

public static class SatelliteHubMap
{
    public static IEndpointRouteBuilder MapSatelliteHub(this IEndpointRouteBuilder app)
    {
        app.MapHub<SatelliteHub>("/hubs/satellite");
        return app;
    }
}
