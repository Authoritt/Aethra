using Aethra.Modules.Vms.Domain;
using Aethra.Modules.Vms.Infrastructure.Configurations;
using Aethra.Shared.Kernel.Errors;
using Aethra.Shared.Kernel.Results;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Aethra.Modules.Vms.Infrastructure.Provisioning;

/// <summary>
/// Guarda de una vez el estado <c>Installing</c> de la VM y el trabajo que lo respalda (GH-68).
/// Lo comparten auto-install y reinstall.
/// </summary>
internal static class InstallationScheduler
{
    public static async Task<Result> ScheduleAsync(VmsDbContext db, Vm vm, InstallationJob job,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (await db.InstallationJobs.AnyAsync(j => j.VmId == vm.Id
                && (j.Status == InstallationJobStatus.Pending || j.Status == InstallationJobStatus.Running),
                cancellationToken))
        {
            return AlreadyInProgress(vm);
        }

        vm.BeginInstall(now);
        db.InstallationJobs.Add(job);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return Result.Success();
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: InstallationJobConfiguration.ActivePerVmIndex,
        })
        {
            // Dos peticiones a la vez pasaron la comprobación; la base solo admite una.
            return AlreadyInProgress(vm);
        }
    }

    private static Error AlreadyInProgress(Vm vm) => Error.Conflict("vm.install_in_progress",
        $"Ya hay una instalación en curso para la VM '{vm.Id}'. Consulte su estado antes de reintentar.");
}
