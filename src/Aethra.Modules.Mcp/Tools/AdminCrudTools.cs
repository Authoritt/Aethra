using System.ComponentModel;
using Aethra.Modules.Identity.Infrastructure.Authentication;
using Aethra.Modules.Cloudflare.UseCases.Tunnels.Commands;
using Aethra.Modules.Identity.UseCases.Commands;
using Aethra.Modules.Mcp.Security;
using Aethra.Modules.Projects.UseCases.Clients.Commands;
using Aethra.Modules.Projects.UseCases.Instances.Commands;
using Aethra.Modules.Projects.UseCases.Instances.Queries;
using Aethra.Modules.Projects.UseCases.Projects.Commands;
using Aethra.Modules.Projects.UseCases.Templates.Commands;
using Aethra.Modules.Projects.UseCases.Templates.Dtos;
using Aethra.Modules.Services.UseCases.Commands;
using Aethra.Modules.Vms.UseCases.Vms.Commands;
using MediatR;
using ModelContextProtocol.Server;

namespace Aethra.Modules.Mcp.Tools;

/// <summary>
/// Tools de CRUD administrativo (update/delete) para Templates, Instances, Clients, Projects y
/// ManagedServices. Reutilizan los Commands MediatR (misma validación / side-effects que el REST).
/// Scope <c>projects:write</c> salvo update_service (<c>services:write</c>).
/// </summary>
[McpServerToolType]
public sealed class AdminCrudTools(
    IMediator mediator,
    IMcpCallerContext caller,
    ICurrentPrincipalAccessor currentPrincipal)
{
    /// <summary>
    /// Relee la Instance despues de escribirla y proyecta lo que quedo GUARDADO.
    ///
    /// <para>
    /// Estos setters devolvian el argumento del llamante como si fuera el estado resultante: si la
    /// escritura se hubiera recortado, ignorado o perdido contra una escritura concurrente, la
    /// respuesta habria sido identica byte a byte. Un agente no confirmaba nada salvo que recuerda
    /// lo que acaba de pedir. Ver issue #27.
    /// </para>
    ///
    /// <para>
    /// Tres desenlaces, no dos: escrito-y-confirmado, escrito-pero-no-confirmable (la relectura
    /// fallo), y error de escritura. El de en medio es el que un booleano aplastaria, y es justo el
    /// que el llamante necesita distinguir.
    /// </para>
    /// </summary>
    private async Task<object> InstanciaTrasEscribir(
        string instanceId,
        Func<Aethra.Modules.Projects.UseCases.Instances.Dtos.InstanceDetail, object> proyectar,
        CancellationToken ct)
    {
        return await McpWriteBack.ConfirmarAsync(
            c => mediator.Send(new GetInstanceByIdQuery(instanceId), c),
            proyectar,
            motivo => new
            {
                instance_id = instanceId,
                written = true,
                state_confirmed = false,
                note = McpWriteBack.NotaSinConfirmar,
                readback_error = motivo,
            },
            ct).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- Templates
    [McpServerTool(Name = "aethra_update_template", Destructive = false, Idempotent = true, OpenWorld = false)]
    [RequiresScope(McpScopes.ProjectsWrite)]
    [Description("Edita un Template (reemplaza name/description/source/build con los valores provistos — el slug NO cambia). " +
        "buildType debe ser Dockerfile|DockerCompose|Nixpacks. Pasa los valores actuales para los campos que no quieras cambiar.")]
    public async Task<object> UpdateTemplateAsync(
        [Description("ID del Template (formato 'tpl_...').")] string templateId,
        [Description("Nombre display.")] string name,
        [Description("Descripción (opcional).")] string? description,
        [Description("URL del repo Git.")] string gitRepoUrl,
        [Description("Branch por defecto (ej. 'main').")] string branch,
        [Description("Subdirectorio base del build (default '/').")] string? baseDirectory,
        [Description("BuildType: Dockerfile, DockerCompose o Nixpacks.")] string buildType,
        [Description("Path al Dockerfile (si buildType=Dockerfile).")] string? dockerfilePath,
        [Description("Path al compose (si buildType=DockerCompose).")] string? composeFilePath,
        [Description("Build args (opcional).")] IReadOnlyList<TemplateBuildArgDto>? buildArgs,
        [Description(McpDryRun.Param)] bool dryRun = false,
        CancellationToken ct = default)
    {
        if (!caller.HasScope(McpScopes.ProjectsWrite))
        {
            return McpResponses.InsufficientScope(McpScopes.ProjectsWrite);
        }
        if (dryRun)
        {
            return await McpDryRun.PlanAsync(
                mediator.Send(new Aethra.Modules.Projects.UseCases.Templates.Queries.GetTemplateByIdQuery(templateId), ct),
                $"PATCH /api/templates/{templateId}",
                t => new
                {
                    templateId,
                    current = new { t.name, t.description, gitRepoUrl = McpDryRun.WithoutUserInfo(t.gitRepoUrl), t.branch, t.baseDirectory, t.buildType, t.dockerfilePath, t.composeFilePath, buildArgs = t.buildArgs.Select(a => a.key) },
                    requested = new { name, description, gitRepoUrl = McpDryRun.WithoutUserInfo(gitRepoUrl), branch, baseDirectory, buildType, dockerfilePath, composeFilePath, buildArgs = buildArgs?.Select(a => a.key) },
                    // Esta tool no recibe estos dos campos y el comando reemplaza la fuente entera: se pierden.
                    cleared = new { t.watchPaths, t.accessTokenCredentialName },
                }).ConfigureAwait(false);
        }
        var cmd = new UpdateTemplateCommand(
            templateId, name, description, gitRepoUrl, branch, baseDirectory,
            WatchPaths: null, AccessTokenCredentialName: null, buildType, dockerfilePath, composeFilePath, buildArgs);
        var r = await mediator.Send(cmd, ct).ConfigureAwait(false);
        return r.IsSuccess ? McpResponses.Ok(new { template_id = templateId, updated = true }) : McpResponses.FromError(r.Error);
    }

    [McpServerTool(Name = "aethra_delete_template", Destructive = true, Idempotent = true, OpenWorld = false)]
    [RequiresScope(McpScopes.ProjectsWrite)]
    [Description("Borra un Template. Si tiene instancias requiere force=true (cascada: instancias + env vars + secrets). " +
        "No detiene contenedores ni limpia rutas — eso lo hacen los integration events.")]
    public async Task<object> DeleteTemplateAsync(
        [Description("ID del Template.")] string templateId,
        [Description("true = cascada de instancias.")] bool force,
        [Description("Si true, NO ejecuta — devuelve plan.")] bool dryRun,
        CancellationToken ct)
    {
        if (!caller.HasScope(McpScopes.ProjectsWrite))
        {
            return McpResponses.InsufficientScope(McpScopes.ProjectsWrite);
        }
        if (dryRun)
        {
            return McpResponses.DryRun($"DELETE /api/templates/{templateId}?force={force}", new { templateId, force });
        }
        var r = await mediator.Send(new DeleteTemplateCommand(templateId, force), ct).ConfigureAwait(false);
        return r.IsSuccess ? McpResponses.Ok(new { template_id = templateId, deleted = true }) : McpResponses.FromError(r.Error);
    }

    [McpServerTool(Name = "aethra_rotate_webhook_secret", Destructive = true, Idempotent = false, OpenWorld = false)]
    [RequiresScope(McpScopes.ProjectsWrite)]
    [Description("Rota el webhook secret de un Template. Devuelve el nuevo secreto en claro UNA vez — guárdalo, no se vuelve a mostrar.")]
    public async Task<object> RotateWebhookSecretAsync(
        [Description("ID del Template.")] string templateId,
        [Description(McpDryRun.Param)] bool dryRun = false,
        CancellationToken ct = default)
    {
        if (!caller.HasScope(McpScopes.ProjectsWrite))
        {
            return McpResponses.InsufficientScope(McpScopes.ProjectsWrite);
        }
        if (dryRun)
        {
            return await McpDryRun.PlanAsync(
                mediator.Send(new Aethra.Modules.Projects.UseCases.Templates.Queries.GetTemplateByIdQuery(templateId), ct),
                $"POST /api/templates/{templateId}/rotate-webhook-secret",
                t => new { templateId, t.slug, action = "genera un webhook secret nuevo; el actual deja de valer al instante" }).ConfigureAwait(false);
        }
        var r = await mediator.Send(new RotateWebhookSecretCommand(templateId), ct).ConfigureAwait(false);
        return r.IsSuccess ? McpResponses.Ok(r.Value) : McpResponses.FromError(r.Error);
    }

    // ---------------------------------------------------------------- Instances
    [McpServerTool(Name = "aethra_set_instance_tracked_ref", Destructive = false, Idempotent = true, OpenWorld = false)]
    [RequiresScope(McpScopes.ProjectsWrite)]
    [Description("Fija (o limpia) la rama que despliega una Instance. trackedRef null/vacío = heredar del template " +
        "(mapping del environment o branch por defecto). Ej. 'refs/heads/feature-x' o 'develop'.")]
    public async Task<object> SetInstanceTrackedRefAsync(
        [Description("ID de la Instance (formato 'ins_...').")] string instanceId,
        [Description("Rama explícita, o null/vacío para heredar del template.")] string? trackedRef,
        [Description(McpDryRun.Param)] bool dryRun = false,
        CancellationToken ct = default)
    {
        if (!caller.HasScope(McpScopes.ProjectsWrite))
        {
            return McpResponses.InsufficientScope(McpScopes.ProjectsWrite);
        }
        var value = string.IsNullOrWhiteSpace(trackedRef) ? null : trackedRef.Trim();
        if (dryRun)
        {
            return await McpDryRun.PlanAsync(
                mediator.Send(new GetInstanceByIdQuery(instanceId), ct),
                $"PATCH /api/instances/{instanceId}/tracked-ref",
                i => new { instanceId, current = new { i.trackedRef, i.effectiveTrackedRef }, requested = new { trackedRef = value } }).ConfigureAwait(false);
        }
        var r = await mediator.Send(new SetTrackedRefCommand(instanceId, value), ct).ConfigureAwait(false);
        if (!r.IsSuccess)
        {
            return McpResponses.FromError(r.Error);
        }
        return await InstanciaTrasEscribir(instanceId,
            // effective_tracked_ref es lo que de verdad se desplegara (se resuelve contra el
            // Template): un dato que el eco del argumento no podia dar nunca.
            i => new { instance_id = i.id, tracked_ref = i.trackedRef, effective_tracked_ref = i.effectiveTrackedRef, state_confirmed = true },
            ct).ConfigureAwait(false);
    }

    [McpServerTool(Name = "aethra_set_instance_autodeploy", Destructive = false, Idempotent = true, OpenWorld = false)]
    [RequiresScope(McpScopes.ProjectsWrite)]
    [Description("Habilita o deshabilita el auto-deploy de una Instance cuando hay un nuevo build verde del template.")]
    public async Task<object> SetInstanceAutoDeployAsync(
        [Description("ID de la Instance.")] string instanceId,
        [Description("true = habilitar; false = deshabilitar.")] bool enabled,
        [Description(McpDryRun.Param)] bool dryRun = false,
        CancellationToken ct = default)
    {
        if (!caller.HasScope(McpScopes.ProjectsWrite))
        {
            return McpResponses.InsufficientScope(McpScopes.ProjectsWrite);
        }
        if (dryRun)
        {
            return await McpDryRun.PlanAsync(
                mediator.Send(new GetInstanceByIdQuery(instanceId), ct),
                $"POST /api/instances/{instanceId}/auto-deploy/{(enabled ? "enable" : "disable")}",
                i => new { instanceId, current = new { i.autoDeployOnNewBuild }, requested = new { autoDeployOnNewBuild = enabled } }).ConfigureAwait(false);
        }
        var r = await mediator.Send(new SetAutoDeployCommand(instanceId, enabled), ct).ConfigureAwait(false);
        if (!r.IsSuccess)
        {
            return McpResponses.FromError(r.Error);
        }
        return await InstanciaTrasEscribir(instanceId,
            i => new { instance_id = i.id, auto_deploy_on_new_build = i.autoDeployOnNewBuild, state_confirmed = true },
            ct).ConfigureAwait(false);
    }

    [McpServerTool(Name = "aethra_set_custom_domain", Destructive = false, Idempotent = true, OpenWorld = false)]
    [RequiresScope(McpScopes.ProjectsWrite)]
    [Description("Fija (o limpia) el dominio custom de una Instance. customDomain null/vacío vuelve al auto-hostname.")]
    public async Task<object> SetCustomDomainAsync(
        [Description("ID de la Instance.")] string instanceId,
        [Description("Dominio custom (ej. 'app.cliente.com'), o null/vacío para limpiar.")] string? customDomain,
        [Description(McpDryRun.Param)] bool dryRun = false,
        CancellationToken ct = default)
    {
        if (!caller.HasScope(McpScopes.ProjectsWrite))
        {
            return McpResponses.InsufficientScope(McpScopes.ProjectsWrite);
        }
        var value = string.IsNullOrWhiteSpace(customDomain) ? null : customDomain.Trim();
        if (dryRun)
        {
            return await McpDryRun.PlanAsync(
                mediator.Send(new GetInstanceByIdQuery(instanceId), ct),
                $"POST /api/instances/{instanceId}/custom-domain",
                i => new { instanceId, current = new { i.customDomain, i.autoHostname }, requested = new { customDomain = value } }).ConfigureAwait(false);
        }
        var r = await mediator.Send(new SetCustomDomainCommand(instanceId, value), ct).ConfigureAwait(false);
        if (!r.IsSuccess)
        {
            return McpResponses.FromError(r.Error);
        }
        return await InstanciaTrasEscribir(instanceId,
            i => new { instance_id = i.id, custom_domain = i.customDomain, auto_hostname = i.autoHostname, state_confirmed = true },
            ct).ConfigureAwait(false);
    }

    [McpServerTool(Name = "aethra_set_service_hostname", Destructive = true, Idempotent = true, OpenWorld = false)]
    [RequiresScope(McpScopes.ProjectsWrite)]
    [Description("Fija (o quita) el hostname público de UN servicio del template en una Instance (OT-009). Gana sobre el"
        + " hostname del template ('api.{domain}'): p.ej. staging con api → 'pruebas-api.inonetickets.lat'. hostname null/vacío"
        + " quita el override (vuelve al del template). DESTRUCTIVO: reconcilia en background y borra las rutas (e ingress Direct) del host anterior. Rechaza un host que ya use otra instancia o ruta; {domain} de"
        + " BuildArgs/Env NO cambia.")]
    public async Task<object> SetServiceHostnameAsync(
        [Description("ID de la Instance (formato 'ins_...').")] string instanceId,
        [Description("Nombre del servicio tal como lo declara el template (ej. 'api', 'org', 'admin').")] string serviceName,
        [Description("FQDN del servicio en esta instancia (ej. 'pruebas-api.inonetickets.lat'), o null/vacío para quitarlo.")]
        string? hostname,
        [Description(McpDryRun.Param)] bool dryRun = false,
        CancellationToken ct = default)
    {
        if (!caller.HasScope(McpScopes.ProjectsWrite))
        {
            return McpResponses.InsufficientScope(McpScopes.ProjectsWrite);
        }
        var value = string.IsNullOrWhiteSpace(hostname) ? null : hostname.Trim();
        if (dryRun)
        {
            return await McpDryRun.PlanAsync(
                mediator.Send(new GetInstanceByIdQuery(instanceId), ct),
                $"{(value is null ? "DELETE" : "PUT")} /api/instances/{instanceId}/service-hostnames/{serviceName}",
                i => new { instanceId, serviceName, current = new { serviceHostnames = i.serviceHostnames ?? [] }, requested = new { hostname = value }, action = "reconcilia en background y borra las rutas del host anterior del servicio" }).ConfigureAwait(false);
        }
        var r = await mediator.Send(new SetServiceHostnameCommand(instanceId, serviceName, value), ct).ConfigureAwait(false);
        if (!r.IsSuccess)
        {
            return McpResponses.FromError(r.Error);
        }
        return await InstanciaTrasEscribir(instanceId,
            i => new { instance_id = i.id, service_hostnames = i.serviceHostnames ?? [], state_confirmed = true },
            ct).ConfigureAwait(false);
    }

    [McpServerTool(Name = "aethra_delete_instance", Destructive = true, Idempotent = true, OpenWorld = false)]
    [RequiresScope(McpScopes.ProjectsWrite)]
    [Description("Borra una Instance (también las no-ephemeral con force=true). Emite los integration events para que " +
        "Proxy/Containers/Cloudflare limpien en cascada. No detiene contenedores directamente.")]
    public async Task<object> DeleteInstanceAsync(
        [Description("ID de la Instance.")] string instanceId,
        [Description("true = permite borrar instancias no-ephemeral.")] bool force,
        [Description("Si true, NO ejecuta — devuelve plan.")] bool dryRun,
        CancellationToken ct)
    {
        if (!caller.HasScope(McpScopes.ProjectsWrite))
        {
            return McpResponses.InsufficientScope(McpScopes.ProjectsWrite);
        }
        if (dryRun)
        {
            return McpResponses.DryRun($"DELETE /api/instances/{instanceId}?force={force}", new { instanceId, force });
        }
        var r = await mediator.Send(new DeleteInstanceCommand(instanceId, force), ct).ConfigureAwait(false);
        return r.IsSuccess ? McpResponses.Ok(new { instance_id = instanceId, deleted = true }) : McpResponses.FromError(r.Error);
    }

    // ---------------------------------------------------------------- Clients
    [McpServerTool(Name = "aethra_update_client", Destructive = false, Idempotent = true, OpenWorld = false)]
    [RequiresScope(McpScopes.ProjectsWrite)]
    [Description("Actualiza info administrativa de un Client (display name/descripción/email/billing tag). El slug NO cambia.")]
    public async Task<object> UpdateClientAsync(
        [Description("ID del Client (formato 'cli_...').")] string clientId,
        [Description("Nombre display.")] string displayName,
        [Description("Descripción (opcional).")] string? description,
        [Description("Email de contacto (opcional).")] string? contactEmail,
        [Description("Billing tag (opcional).")] string? billingTag,
        [Description(McpDryRun.Param)] bool dryRun = false,
        CancellationToken ct = default)
    {
        if (!caller.HasScope(McpScopes.ProjectsWrite))
        {
            return McpResponses.InsufficientScope(McpScopes.ProjectsWrite);
        }
        if (dryRun)
        {
            return await McpDryRun.PlanAsync(
                mediator.Send(new Aethra.Modules.Projects.UseCases.Clients.Queries.GetClientByIdQuery(clientId), ct),
                $"PATCH /api/clients/{clientId}",
                c => new { clientId, current = new { c.displayName, c.description, c.contactEmail, c.billingTag }, requested = new { displayName, description, contactEmail, billingTag } }).ConfigureAwait(false);
        }
        var r = await mediator.Send(new UpdateClientCommand(clientId, displayName, description, contactEmail, billingTag), ct).ConfigureAwait(false);
        return r.IsSuccess ? McpResponses.Ok(new { client_id = clientId, updated = true }) : McpResponses.FromError(r.Error);
    }

    [McpServerTool(Name = "aethra_delete_client", Destructive = true, Idempotent = true, OpenWorld = false)]
    [RequiresScope(McpScopes.ProjectsWrite)]
    [Description("Borra un Client. Si tiene instancias requiere force=true (cascada: instancias + env vars + secrets).")]
    public async Task<object> DeleteClientAsync(
        [Description("ID del Client.")] string clientId,
        [Description("true = cascada de instancias asociadas.")] bool force,
        [Description("Si true, NO ejecuta — devuelve plan.")] bool dryRun,
        CancellationToken ct)
    {
        if (!caller.HasScope(McpScopes.ProjectsWrite))
        {
            return McpResponses.InsufficientScope(McpScopes.ProjectsWrite);
        }
        if (dryRun)
        {
            return McpResponses.DryRun($"DELETE /api/clients/{clientId}?force={force}", new { clientId, force });
        }
        var r = await mediator.Send(new DeleteClientCommand(clientId, force), ct).ConfigureAwait(false);
        return r.IsSuccess ? McpResponses.Ok(new { client_id = clientId, deleted = true }) : McpResponses.FromError(r.Error);
    }

    // ---------------------------------------------------------------- Projects
    [McpServerTool(Name = "aethra_update_project", Destructive = false, Idempotent = true, OpenWorld = false)]
    [RequiresScope(McpScopes.ProjectsWrite)]
    [Description("Actualiza nombre y apariencia (descripción/color/icono) de un Project. El slug NO cambia.")]
    public async Task<object> UpdateProjectAsync(
        [Description("ID del Project (formato 'prj_...').")] string projectId,
        [Description("Nombre display.")] string name,
        [Description("Descripción (opcional).")] string? description,
        [Description("Color hex (opcional, ej. '#10b981').")] string? color,
        [Description("Nombre del icono (opcional).")] string? icon,
        [Description(McpDryRun.Param)] bool dryRun = false,
        CancellationToken ct = default)
    {
        if (!caller.HasScope(McpScopes.ProjectsWrite))
        {
            return McpResponses.InsufficientScope(McpScopes.ProjectsWrite);
        }
        if (dryRun)
        {
            return await McpDryRun.PlanAsync(
                mediator.Send(new Aethra.Modules.Projects.UseCases.Projects.Queries.GetProjectByIdQuery(projectId), ct),
                $"PATCH /api/projects/{projectId}",
                p => new { projectId, current = new { p.name, p.description, p.color, p.icon }, requested = new { name, description, color, icon } }).ConfigureAwait(false);
        }
        var r = await mediator.Send(new UpdateProjectCommand(projectId, name, description, color, icon), ct).ConfigureAwait(false);
        return r.IsSuccess ? McpResponses.Ok(new { project_id = projectId, updated = true }) : McpResponses.FromError(r.Error);
    }

    // ---------------------------------------------------------------- Services
    [McpServerTool(Name = "aethra_update_service", Destructive = false, Idempotent = true, OpenWorld = false)]
    [RequiresScope(McpScopes.ServicesWrite)]
    [Description("Actualiza metadata editable de un ManagedService: nombre display y exposición externa. " +
        "Slug/imagen/puerto/VM son inmutables. Devuelve el detalle actualizado.")]
    public async Task<object> UpdateServiceAsync(
        [Description("ID del ManagedService (formato 'svc_...').")] string serviceId,
        [Description("Nombre display.")] string name,
        [Description("true = expone el servicio a Internet.")] bool exposedExternally,
        [Description(McpDryRun.Param)] bool dryRun = false,
        CancellationToken ct = default)
    {
        if (!caller.HasScope(McpScopes.ServicesWrite))
        {
            return McpResponses.InsufficientScope(McpScopes.ServicesWrite);
        }
        if (dryRun)
        {
            return await McpDryRun.PlanAsync(
                mediator.Send(new Aethra.Modules.Services.UseCases.Queries.GetServiceByIdQuery(serviceId), ct),
                $"PATCH /api/services/{serviceId}",
                s => new { serviceId, current = new { name = s.Name, exposedExternally = s.ExposedExternally }, requested = new { name, exposedExternally } }).ConfigureAwait(false);
        }
        var r = await mediator.Send(new UpdateServiceCommand(serviceId, name, exposedExternally), ct).ConfigureAwait(false);
        return r.IsSuccess ? McpResponses.Ok(r.Value) : McpResponses.FromError(r.Error);
    }

    // ---------------------------------------------------------------- Cloudflare Tunnel
    [McpServerTool(Name = "aethra_delete_tunnel", Destructive = true, Idempotent = true, OpenWorld = false)]
    [RequiresScope(McpScopes.CloudflareWrite)]
    [Description("Borra el túnel Cloudflare gestionado del registro de Aethra. NO toca la config remota en " +
        "Cloudflare (el túnel sigue existiendo allá); solo desvincula a Aethra de su gestión.")]
    public async Task<object> DeleteTunnelAsync(
        [Description("Si true, NO ejecuta — devuelve plan.")] bool dryRun,
        CancellationToken ct)
    {
        if (!caller.HasScope(McpScopes.CloudflareWrite))
        {
            return McpResponses.InsufficientScope(McpScopes.CloudflareWrite);
        }
        if (dryRun)
        {
            return McpResponses.DryRun("DELETE /api/cloudflare/tunnel", new { });
        }
        var r = await mediator.Send(new DeleteTunnelCommand(), ct).ConfigureAwait(false);
        return r.IsSuccess ? McpResponses.Ok(new { tunnel = "deleted" }) : McpResponses.FromError(r.Error);
    }

    // ---------------------------------------------------------------- Vms
    [McpServerTool(Name = "aethra_update_vm", Destructive = false, Idempotent = true, OpenWorld = false)]
    [RequiresScope(McpScopes.VmsWrite)]
    [Description("Actualiza metadata editable de una VM (nombre, IPs pública/privada, descripción). El slug es inmutable.")]
    public async Task<object> UpdateVmAsync(
        [Description("ID de la VM (formato 'vm_...').")] string vmId,
        [Description("Nombre display.")] string name,
        [Description("IP pública (opcional).")] string? publicIp,
        [Description("IP privada (opcional).")] string? privateIp,
        [Description("Descripción (opcional).")] string? description,
        [Description(McpDryRun.Param)] bool dryRun = false,
        CancellationToken ct = default)
    {
        if (!caller.HasScope(McpScopes.VmsWrite))
        {
            return McpResponses.InsufficientScope(McpScopes.VmsWrite);
        }
        if (dryRun)
        {
            return await McpDryRun.PlanAsync(
                mediator.Send(new Aethra.Modules.Vms.UseCases.Vms.Queries.GetVmByIdQuery(vmId), ct),
                $"PATCH /api/vms/{vmId}",
                v => new { vmId, current = new { name = v.Name, publicIp = v.PublicIp, privateIp = v.PrivateIp, description = v.Description }, requested = new { name, publicIp, privateIp, description } }).ConfigureAwait(false);
        }
        var r = await mediator.Send(new UpdateVmCommand(vmId, name, publicIp, privateIp, description), ct).ConfigureAwait(false);
        return r.IsSuccess ? McpResponses.Ok(new { vm_id = vmId, updated = true }) : McpResponses.FromError(r.Error);
    }

    [McpServerTool(Name = "aethra_delete_vm", Destructive = true, Idempotent = true, OpenWorld = false)]
    [RequiresScope(McpScopes.VmsWrite)]
    [Description("Borra una VM del registro de Aethra (junto con su satélite/token). Si la VM tiene cargas activas " +
        "(instancias, servicios gestionados o túneles) falla con error de conflicto vm.in_use (con o sin force). " +
        "Si el satélite está conectado exige force=true para confirmar el borrado.")]
    public async Task<object> DeleteVmAsync(
        [Description("ID de la VM.")] string vmId,
        [Description("true = confirma el borrado cuando el satélite está conectado (no omite la protección de cargas activas).")] bool force,
        [Description("Si true, NO ejecuta — devuelve plan.")] bool dryRun,
        CancellationToken ct)
    {
        if (!caller.HasScope(McpScopes.VmsWrite))
        {
            return McpResponses.InsufficientScope(McpScopes.VmsWrite);
        }
        if (dryRun)
        {
            return McpResponses.DryRun($"DELETE /api/vms/{vmId}?force={force}", new { vmId, force });
        }
        var r = await mediator.Send(new DeleteVmCommand(vmId, force), ct).ConfigureAwait(false);
        return r.IsSuccess ? McpResponses.Ok(new { vm_id = vmId, deleted = true }) : McpResponses.FromError(r.Error);
    }

    // ---------------------------------------------------------------- Identity Roles
    [McpServerTool(Name = "aethra_update_role", Destructive = false, Idempotent = true, OpenWorld = false)]
    [RequiresScope(McpScopes.UsersWrite)]
    [Description("Edita un rol custom (displayName + scopes). Los roles del sistema no se pueden modificar. " +
        "Reemplaza la lista de scopes completa — pasa los scopes actuales que quieras conservar.")]
    public async Task<object> UpdateRoleAsync(
        [Description("ID del Role (formato 'rol_...').")] string roleId,
        [Description("Nombre display.")] string displayName,
        [Description("Lista completa de scopes del rol.")] IReadOnlyList<string> scopes,
        [Description(McpDryRun.Param)] bool dryRun = false,
        CancellationToken ct = default)
    {
        if (!caller.HasScope(McpScopes.UsersWrite))
        {
            return McpResponses.InsufficientScope(McpScopes.UsersWrite);
        }
        if (dryRun)
        {
            return await McpDryRun.PlanAsync(
                McpDryRun.FindAsync(mediator.Send(new Aethra.Modules.Identity.UseCases.Queries.ListRolesQuery(), ct), r => r.Id == roleId, roleId),
                $"PATCH /api/identity/roles/{roleId}",
                r => new { roleId, isSystem = r.IsSystem, current = new { displayName = r.DisplayName, scopes = r.Scopes }, requested = new { displayName, scopes } }).ConfigureAwait(false);
        }
        using var grantContext = currentPrincipal.UseScopes(caller.Scopes);
        var r = await mediator.Send(new UpdateRoleCommand(roleId, displayName, scopes), ct).ConfigureAwait(false);
        return r.IsSuccess ? McpResponses.Ok(new { role_id = roleId, updated = true }) : McpResponses.FromError(r.Error);
    }
}
