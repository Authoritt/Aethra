using System.Security.Claims;
using Aethra.Modules.Vms.Domain;
using Aethra.Modules.Vms.UseCases.Vms.Commands;
using Aethra.Modules.Vms.UseCases.Vms.Queries;
using Aethra.Shared.Contracts.Authentication;
using Aethra.Shared.Kernel.Errors;
using Aethra.Shared.Kernel.Results;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Hosting;

namespace Aethra.Modules.Vms.Presentation;

public static class VmsEndpoints
{
    private const string ScopeRead = "scope:vms:read";
    private const string ScopeWrite = "scope:vms:write";
    private const string ScopeRotateHostKey = "scope:vms:host-key:rotate";
    public const string SshProbeRateLimitPolicy = "aethra-ssh-probe";

    public static IEndpointRouteBuilder MapVmsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/vms").WithTags("Vms");

        group.MapGet("/", async (IMediator mediator, CancellationToken ct) =>
            ToResult(await mediator.Send(new ListVmsQuery(), ct)))
            .RequireAuthorization(ScopeRead)
            .WithName("ListVms");

        group.MapGet("/{vmId}", async (string vmId, IMediator mediator, CancellationToken ct) =>
            ToResult(await mediator.Send(new GetVmByIdQuery(vmId), ct)))
            .RequireAuthorization(ScopeRead)
            .WithName("GetVm");

        group.MapPost("/", async ([FromBody] RegisterVmRequest body, IMediator mediator, CancellationToken ct) =>
        {
            var cmd = new RegisterVmCommand(body.Name, body.Slug, body.PublicIp, body.PrivateIp, body.Description);
            var r = await mediator.Send(cmd, ct);
            return r.IsSuccess ? Results.Created($"/api/vms/{r.Value.VmId}", r.Value) : MapError(r.Error);
        })
        .RequireAuthorization(ScopeWrite)
        .WithName("RegisterVm")
        .WithDescription("Registra una VM. La respuesta incluye el TOKEN UNA SOLA VEZ.");

        // F11.4 — Auto-install via SSH.
        group.MapPost("/{vmId}/install/auto", async (
                string vmId,
                [FromBody] AutoInstallRequest body,
                HttpContext http,
                IAuthorizationService authorization,
                IMediator mediator,
                CancellationToken ct) =>
        {
            // GH-137: rotar la huella desde el install exige el mismo permiso que rotarla directamente.
            if (body.RotateHostKey
                && !(await authorization.AuthorizeAsync(http.User, ScopeRotateHostKey)).Succeeded)
            {
                return Results.Json(new
                {
                    Code = "insufficient_scope",
                    Message = "Rotar la huella SSH (rotateHostKey=true) requiere el scope 'vms:host-key:rotate'.",
                }, statusCode: StatusCodes.Status403Forbidden);
            }
            var creds = body.Ssh is null
                ? null
                : new SshCredentialsInput(
                    Host: body.Ssh.Host,
                    Port: body.Ssh.Port,
                    User: body.Ssh.User,
                    AuthMethod: body.Ssh.AuthMethod,
                    Value: body.Ssh.Value,
                    ExpectedHostKeyFingerprint: body.Ssh.ExpectedHostKeyFingerprint ?? body.ExpectedHostKeyFingerprint);
            var cmd = new AutoInstallSatelliteCommand(
                VmId: vmId,
                Credentials: creds,
                InstallContainerRuntime: body.InstallContainerRuntime,
                ContainerRuntime: body.ContainerRuntime ?? "docker",
                DryRun: body.DryRun,
                ExpectedHostKeyFingerprint: body.ExpectedHostKeyFingerprint ?? body.Ssh?.ExpectedHostKeyFingerprint,
                HostKeyRotation: body.RotateHostKey
                    ? OriginOf(http.User, HostKeyRotationOrigin.InstallSurface)
                    : null);
            var r = await mediator.Send(cmd, ct);
            return r.IsSuccess ? Results.Accepted(r.Value.InstallUrl, r.Value) : MapError(r.Error);
        })
        .RequireAuthorization(ScopeWrite)
        .WithName("AutoInstallSatellite")
        .WithDescription("Auto-instala el satélite vía SSH desde el central.");

        // GH-33 / B1 — Sondeo de clave pública de host SSH libre (exige vms:write + rate limit).
        group.MapPost("/ssh/probe", async (
                [FromBody] ProbeHostRequest body,
                IMediator mediator,
                CancellationToken ct) =>
        {
            var q = new ProbeVmHostKeyQuery(Host: body.Host, Port: body.Port);
            return ToResult(await mediator.Send(q, ct));
        })
        .RequireAuthorization(ScopeWrite)
        .RequireRateLimiting(SshProbeRateLimitPolicy)
        .WithName("ProbeSshHostKey")
        .WithDescription("Sondea la clave pública del host SSH sin enviar credenciales. La huella debe confirmarse por otro canal fuera de banda (TOFU).");

        // GH-33 / B1 — Sondeo de clave pública SSH de VM registrada (usa SOLO el host registrado de la VM).
        group.MapPost("/{vmId}/ssh/probe", async (
                string vmId,
                IMediator mediator,
                CancellationToken ct) =>
        {
            var q = new ProbeVmHostKeyQuery(VmId: vmId);
            return ToResult(await mediator.Send(q, ct));
        })
        .RequireAuthorization(ScopeRead)
        .RequireRateLimiting(SshProbeRateLimitPolicy)
        .WithName("ProbeVmSshHostKey")
        .WithDescription("Sondea la clave pública del host SSH de una VM registrada sin enviar credenciales. La huella debe confirmarse por otro canal fuera de banda (TOFU).");

        // GH-33 — Rotación explícita de huella SSH de host.
        group.MapPost("/{vmId}/ssh/rotate-host-key", async (
                string vmId,
                [FromBody] RotateHostKeyRequest body,
                HttpContext http,
                IMediator mediator,
                CancellationToken ct) =>
        {
            var cmd = new RotateVmHostKeyCommand(vmId, body.NewFingerprint,
                OriginOf(http.User, HostKeyRotationOrigin.HttpSurface));
            var r = await mediator.Send(cmd, ct);
            return r.IsSuccess ? Results.Ok(r.Value) : MapError(r.Error);
        })
        .RequireAuthorization(ScopeRotateHostKey)
        .WithName("RotateVmHostKey")
        .WithDescription("Rota explícitamente la huella SHA256 confiable del host SSH de una VM. Queda auditado.");

        // GH-137 — Auditoría de rotaciones.
        group.MapGet("/{vmId}/ssh/host-key-rotations", async (string vmId, IMediator mediator, CancellationToken ct) =>
            ToResult(await mediator.Send(new ListVmHostKeyRotationsQuery(vmId), ct)))
        .RequireAuthorization(ScopeRead)
        .WithName("ListVmHostKeyRotations")
        .WithDescription("Lista las últimas rotaciones de la huella SSH de una VM: anterior, nueva, actor, superficie y fecha.");

        // F11.4 — Estado de instalación.
        group.MapGet("/{vmId}/install/status", async (string vmId, IMediator mediator, CancellationToken ct) =>
            ToResult(await mediator.Send(new GetInstallStatusQuery(vmId), ct)))
            .RequireAuthorization(ScopeRead)
            .WithName("GetInstallStatus");

        // F11.4 — Reinstall usando credenciales guardadas.
        group.MapPost("/{vmId}/install/reinstall", async (
                string vmId,
                [FromBody] ReinstallRequest? body,
                IMediator mediator,
                CancellationToken ct) =>
        {
            var cmd = new ReinstallSatelliteCommand(
                VmId: vmId,
                InstallContainerRuntime: body?.InstallContainerRuntime ?? false,
                ContainerRuntime: body?.ContainerRuntime ?? "docker");
            var r = await mediator.Send(cmd, ct);
            return r.IsSuccess ? Results.Accepted(r.Value.InstallUrl, r.Value) : MapError(r.Error);
        })
        .RequireAuthorization(ScopeWrite)
        .WithName("ReinstallSatellite");

        // F11.4 — Script bash one-liner. Rota el token cada vez.
        group.MapGet("/{vmId}/install-script", async (
                string vmId,
                [FromQuery(Name = "container_runtime")] string? containerRuntime,
                [FromQuery(Name = "install_container_runtime")] bool installContainerRuntime,
                IMediator mediator,
                CancellationToken ct) =>
        {
            var q = new GetInstallScriptQuery(vmId, containerRuntime ?? "docker", installContainerRuntime);
            return ToResult(await mediator.Send(q, ct));
        })
        .RequireAuthorization(ScopeWrite)
        .WithName("GetInstallScript");

        // F11.4 — Endpoint público que sirve el tarball del satélite. Sin auth porque el
        // script bash necesita descargar sin headers. La SEGURIDAD viene del token Bearer
        // que el satélite usa para el handshake (validado por SatelliteTokenAuthHandler).
        app.MapGet("/api/satellite/binary", (
                [FromQuery] string arch,
                IHostEnvironment env) =>
        {
            if (string.IsNullOrWhiteSpace(arch))
            {
                return Results.BadRequest(new { error = "missing_arch", message = "Query param 'arch' requerido (linux-x64 o linux-arm64)." });
            }
            if (arch is not "linux-x64" and not "linux-arm64")
            {
                return Results.BadRequest(new { error = "unsupported_arch", message = $"Arch no soportada: {arch}." });
            }
            var basePath = Path.Combine(env.ContentRootPath, "satellite-binaries");
            var file = Path.Combine(basePath, $"aethra-satellite-{arch}.tar.gz");
            if (!File.Exists(file))
            {
                return Results.Json(new
                {
                    error = "binary_not_published",
                    message = "El binario del satélite no está disponible. Corre `scripts/publish-satellite.sh` primero.",
                }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            var contentType = "application/gzip";
            return Results.File(file, contentType, $"aethra-satellite-{arch}.tar.gz");
        })
        .AllowAnonymous()
        .WithName("DownloadSatelliteBinary")
        .WithTags("Vms");

        // F11.4 — Endpoint público que sirve el script bash de install. Permite el flow
        // `curl -fsSL .../install-satellite.sh | sudo bash -s -- ...`.
        app.MapGet("/install-satellite.sh", (IHostEnvironment env) =>
        {
            var scriptPath = ResolveInstallScriptPath(env);
            if (!File.Exists(scriptPath))
            {
                return Results.Json(new
                {
                    error = "script_not_found",
                    message = "scripts/install-satellite.sh no está disponible en el servidor.",
                }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            // Servimos como text/x-shellscript para que curl no se queje, pero text/plain
            // también funciona (curl -fsSL no valida content-type).
            return Results.File(scriptPath, "text/x-shellscript", "install-satellite.sh");
        })
        .AllowAnonymous()
        .WithName("DownloadInstallScript");

        group.MapPatch("/{vmId}", async (
            string vmId,
            [FromBody] UpdateVmRequest body,
            IMediator mediator,
            CancellationToken ct) =>
        {
            var cmd = new UpdateVmCommand(vmId, body.Name, body.PublicIp, body.PrivateIp, body.Description);
            var r = await mediator.Send(cmd, ct);
            return r.IsSuccess ? Results.NoContent() : MapError(r.Error);
        })
        .RequireAuthorization(ScopeWrite)
        .WithName("UpdateVm");

        group.MapDelete("/{vmId}", async (
            string vmId,
            [FromQuery] bool? force,
            IMediator mediator,
            CancellationToken ct) =>
        {
            var r = await mediator.Send(new DeleteVmCommand(vmId, force ?? false), ct);
            return r.IsSuccess ? Results.NoContent() : MapError(r.Error);
        })
        .RequireAuthorization(ScopeWrite)
        .WithName("DeleteVm")
        .WithDescription("Borra una VM registrada. Si tiene cargas activas (instancias, servicios, túneles) falla con 409 (vm.in_use) con o sin force. Si el satélite está conectado y force=false, falla con 409 (vm.satellite_connected); con force=true borra la VM revocando su satélite.");

        // F12.3 — opt-in / opt-out al pool de previews.
        group.MapPatch("/{vmId}/accepts-previews", async (
            string vmId,
            [FromBody] SetAcceptsPreviewsRequest body,
            IMediator mediator,
            CancellationToken ct) =>
        {
            var r = await mediator.Send(new SetAcceptsPreviewsCommand(vmId, body.AcceptsPreviews), ct);
            return r.IsSuccess ? Results.NoContent() : MapError(r.Error);
        })
        .RequireAuthorization(ScopeWrite)
        .WithName("SetVmAcceptsPreviews");

        return app;
    }

    private static HostKeyRotationOrigin OriginOf(ClaimsPrincipal user, string surface)
        => HostKeyRotationOrigin.FromIds(
            user.FindFirst(ApiKeyAuthSchemes.ApiKeyIdClaim)?.Value,
            user.FindFirst(ClaimTypes.NameIdentifier)?.Value,
            surface);

    private static string ResolveInstallScriptPath(IHostEnvironment env)
    {
        // En desarrollo el script vive en el repo bajo scripts/. En despliegues custom,
        // el operador puede copiarlo al ContentRoot/satellite-binaries/ — chequeamos ambos.
        var inRepo = Path.Combine(env.ContentRootPath, "..", "..", "scripts", "install-satellite.sh");
        if (File.Exists(inRepo))
        {
            return Path.GetFullPath(inRepo);
        }
        var inContentRoot = Path.Combine(env.ContentRootPath, "satellite-binaries", "install-satellite.sh");
        return inContentRoot;
    }

    public sealed record RegisterVmRequest(string Name, string? Slug, string? PublicIp, string? PrivateIp,
        string? Description);

    public sealed record AutoInstallRequest(
        SshBlock? Ssh,
        bool InstallContainerRuntime,
        string? ContainerRuntime,
        bool DryRun,
        string? ExpectedHostKeyFingerprint = null,
        bool RotateHostKey = false);

    public sealed record SshBlock(
        string Host,
        int Port,
        string User,
        string AuthMethod,
        string Value,
        string? ExpectedHostKeyFingerprint = null);

    public sealed record ReinstallRequest(bool InstallContainerRuntime, string? ContainerRuntime);

    /// <summary>F12.3 — body para <c>PATCH /api/vms/{id}/accepts-previews</c>.</summary>
    public sealed record SetAcceptsPreviewsRequest(bool AcceptsPreviews);

    /// <summary>Body para <c>PATCH /api/vms/{vmId}</c>.</summary>
    public sealed record UpdateVmRequest(string Name, string? PublicIp, string? PrivateIp, string? Description);

    public sealed record ProbeHostRequest(string? Host, int? Port);

    public sealed record RotateHostKeyRequest(string NewFingerprint);

    private static IResult ToResult<T>(Result<T> r)
        => r.IsSuccess ? Results.Ok(r.Value) : MapError(r.Error);

    private static IResult MapError(Error e) => e.Type switch
    {
        ErrorType.Validation => Results.UnprocessableEntity(new { e.Code, e.Message }),
        ErrorType.NotFound => Results.NotFound(new { e.Code, e.Message }),
        ErrorType.Conflict => Results.Conflict(new { e.Code, e.Message }),
        _ => Results.Problem(e.Message),
    };
}
