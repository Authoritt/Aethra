using Aethra.Modules.Metrics.Infrastructure;
using Aethra.Shared.Contracts.Vms;
using Aethra.Shared.Infrastructure.Cqrs;
using Aethra.Shared.Kernel.Results;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Aethra.Modules.Metrics.UseCases.Queries;

/// <summary>
/// Devuelve el último snapshot de contenedores reportado por el satélite de una VM: TODOS los
/// contenedores del host (gestionados por Aethra o no) con sus stats de uso. Para el panel de
/// contenedores del detalle de VM (carga inicial; las actualizaciones en vivo llegan por SignalR).
/// </summary>
public sealed record GetVmContainersQuery(string VmId) : IQuery<VmContainersDto>;

/// <summary>
/// Último snapshot de contenedores. <paramref name="Containers"/> es <c>null</c> cuando
/// <paramref name="SnapshotStatus"/> es <see cref="VmContainersSnapshotStatus.Corrupt"/>: lo que corre
/// en la VM es DESCONOCIDO, y una lista vacía afirmaría que no corre nada. <c>[]</c> con estado
/// <see cref="VmContainersSnapshotStatus.Ok"/> es el único "cero contenedores" verificado.
/// </summary>
public sealed record VmContainersDto(
    DateTimeOffset? Timestamp,
    IReadOnlyList<ContainerInfo>? Containers,
    string SnapshotStatus);

/// <summary>Valores de <see cref="VmContainersDto.SnapshotStatus"/>.</summary>
public static class VmContainersSnapshotStatus
{
    /// <summary>Snapshot leído correctamente (puede contener cero contenedores).</summary>
    public const string Ok = "ok";

    /// <summary>El satélite de la VM todavía no ha reportado ningún snapshot.</summary>
    public const string NoData = "no_data";

    /// <summary>Hay snapshot, pero no se puede leer: el estado de los contenedores es desconocido.</summary>
    public const string Corrupt = "corrupt";
}

internal sealed class GetVmContainersHandler(
    MetricsDbContext db,
    ILogger<GetVmContainersHandler> logger)
    : IQueryHandler<GetVmContainersQuery, VmContainersDto>
{
    private static readonly System.Text.Json.JsonSerializerOptions JsonOptions = new(System.Text.Json.JsonSerializerDefaults.Web);

    public async Task<Result<VmContainersDto>> Handle(GetVmContainersQuery request, CancellationToken ct)
    {
        var latest = await db.ContainerSnapshots
            .AsNoTracking()
            .Where(s => s.VmId == request.VmId)
            .OrderByDescending(s => s.Timestamp)
            .Select(s => new { s.Timestamp, s.ContainersJson })
            .FirstOrDefaultAsync(ct);

        if (latest is null)
        {
            return Result.Success(new VmContainersDto(null, [], VmContainersSnapshotStatus.NoData));
        }

        List<ContainerInfo> containers;
        try
        {
            containers = ParseContainers(latest.ContainersJson);
        }
        catch (System.Text.Json.JsonException ex)
        {
            // Bytes UTF-8 de verdad, no string.Length: eso cuenta unidades UTF-16, y un nombre de
            // contenedor con acentos o un emoji bastaria para que un diagnostico puesto AQUI, para
            // ser honesto, informara un numero que no es el que se recibio ni el que se almaceno.
            // Se compara contra limites de transporte, asi que la unidad de la etiqueta importa.
            var bytesJson = latest.ContainersJson is null
                ? 0
                : System.Text.Encoding.UTF8.GetByteCount(latest.ContainersJson);
            logger.LogWarning(ex,
                "Snapshot de contenedores ILEGIBLE para la VM {VmId} (timestamp {Ts}): se devuelve estado '{SnapshotStatus}' sin lista. Longitud del JSON: {Bytes} bytes.",
                request.VmId, latest.Timestamp, VmContainersSnapshotStatus.Corrupt, bytesJson);
            return Result.Success(new VmContainersDto(
                latest.Timestamp, Containers: null, VmContainersSnapshotStatus.Corrupt));
        }

        // Orden estable y útil: corriendo primero, luego por nombre.
        containers.Sort((a, b) =>
        {
            var aRun = string.Equals(a.State, "running", StringComparison.OrdinalIgnoreCase);
            var bRun = string.Equals(b.State, "running", StringComparison.OrdinalIgnoreCase);
            if (aRun != bRun)
            {
                return aRun ? -1 : 1;
            }
            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });

        return Result.Success(new VmContainersDto(latest.Timestamp, containers, VmContainersSnapshotStatus.Ok));
    }

    /// <summary>
    /// El literal JSON <c>null</c> y los elementos <c>null</c> se deserializan sin excepción, pero el
    /// satélite nunca los produce: son un snapshot ilegible, no "cero contenedores".
    /// </summary>
    private static List<ContainerInfo> ParseContainers(string json)
    {
        var containers = System.Text.Json.JsonSerializer.Deserialize<List<ContainerInfo>>(json, JsonOptions);
        if (containers is null || containers.Exists(c => c is null))
        {
            throw new System.Text.Json.JsonException("El snapshot contiene null donde se esperaba un contenedor o la lista.");
        }

        return containers;
    }
}
