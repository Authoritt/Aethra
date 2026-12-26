using System.Text.Json;
using Aethra.Modules.Deployments.Domain.Build;
using Aethra.Modules.Deployments.UseCases.Build.Commands;
using Aethra.Modules.Deployments.Webhooks;
using Aethra.Shared.Contracts.Deployments;
using Aethra.Shared.Contracts.Identity;
using Aethra.Shared.Contracts.Projects;
using Aethra.Shared.Kernel.Security;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace Aethra.Modules.Deployments.Presentation;

/// <summary>
/// Endpoint webhook de Git providers (GitHub). En el modelo F9 el fan-out apunta a
/// <c>Templates</c> en lugar de <c>Applications</c>, y cada Template tiene su propio
/// <c>WebhookSecret</c>. Un push a un monorepo puede generar N builds (uno por Template
/// que apunte a ese repo+branch y matchee WatchPaths).
///
/// F12.3 agrega soporte para <c>pull_request</c> events:
/// - <c>opened</c>/<c>reopened</c>: crear Instance ephemeral + trigger Build sobre refs/pull/N/head.
/// - <c>synchronize</c>: trigger Build (el fan-out por TrackedRef redeploya la Instance existente).
/// - <c>closed</c>: borrar Instance ephemeral (cascade route/dns/container cleanup).
///
/// Endpoint ANÓNIMO (lo llama GitHub). El secret HMAC hace de autenticación.
/// </summary>
public static class WebhookEndpoints
{
    // Cacheado (CA1869): instancia única reutilizada en cada request.
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>F12.3 — Label que fuerza preview deploy aunque el Template tenga AutoPreviewPullRequests=false.</summary>
    private const string PreviewLabel = "aethra-preview";

    public static IEndpointRouteBuilder MapWebhookEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/webhooks/git", HandleAsync)
            .AllowAnonymous()
            .WithTags("Deployments")
            .WithName("GitWebhook")
            .WithDescription("Fan-out de push/pull_request events hacia Builds y previews.")
            .DisableAntiforgery();
        return app;
    }

    private static async Task<IResult> HandleAsync(
        HttpContext http,
        ITemplateLookup lookup,
        IInstanceLookup instanceLookup,
        IMediator mediator,
        IGitHubUserResolver gitHubUsers,
        IPreviewInstanceCoordinator previewCoordinator,
        IWebhookDeliveryLedger ledger,
        ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        var logger = loggerFactory.CreateLogger("GitWebhook");

        // 1. Body raw para HMAC, acotado antes de autenticar porque este endpoint es anonimo.
        var bodyRead = await GitHubWebhookBodyReader.ReadAsync(http.Request, ct).ConfigureAwait(false);
        if (bodyRead.IsPayloadTooLarge)
        {
            logger.LogWarning(
                "Webhook payload excede el limite de {MaxBodyBytes} bytes desde {Ip}",
                GitHubWebhookBodyReader.MaxBodyBytes,
                http.Connection.RemoteIpAddress);
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }
        var body = bodyRead.Body;

        // Routing por X-GitHub-Event. Si está ausente, asumimos push para compatibilidad.
        var eventName = http.Request.Headers["X-GitHub-Event"].ToString();
        if (string.IsNullOrWhiteSpace(eventName)
            || string.Equals(eventName, "ping", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Ok(new { event_name = eventName, handled = false });
        }

        var deliveries = new DeliveryBatch(
            ledger, http.Request.Headers["X-GitHub-Delivery"].ToString(), body, logger);
        try
        {
            var response = eventName switch
            {
                "push" => await HandlePushAsync(http, body, lookup, instanceLookup, mediator, deliveries, logger, ct).ConfigureAwait(false),
                "pull_request" => await HandlePullRequestAsync(
                    http, body, lookup, mediator, gitHubUsers, previewCoordinator, deliveries, logger, ct).ConfigureAwait(false),
                _ => Results.Ok(new { event_name = eventName, handled = false }),
            };
            await deliveries.CompletePendingAsync().ConfigureAwait(false);
            return response;
        }
        catch (Exception ex)
        {
            // El reintento de GitHub (mismo id y cuerpo) no debe tomarse por entrega repetida, pero
            // solo para los Templates que se quedaron sin procesar.
            logger.LogWarning(ex, "Webhook {Event} falló; se liberan los Templates sin procesar", eventName);
            await deliveries.ReleasePendingAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Reservas de UNA petición en el <see cref="IWebhookDeliveryLedger"/>, por Template autenticado.
    /// </summary>
    private sealed class DeliveryBatch(
        IWebhookDeliveryLedger ledger, string deliveryId, byte[] body, ILogger logger)
    {
        private readonly Dictionary<string, Guid> _pending = new(StringComparer.Ordinal);

        /// <summary>
        /// Deja solo los Templates para los que esta entrega es nueva. Si no queda ninguno devuelve la
        /// respuesta: 200 si es la misma entrega otra vez, 409 si el cuerpo o el id se están reutilizando.
        /// </summary>
        public async Task<(List<TemplateForBuildView> Fresh, IResult? Duplicate)> KeepFreshAsync(
            IReadOnlyList<TemplateForBuildView> authenticated, HttpContext http, CancellationToken ct)
        {
            var fresh = new List<TemplateForBuildView>(authenticated.Count);
            var replayed = false;
            foreach (var tpl in authenticated)
            {
                var claim = await ledger.ClaimAsync(tpl.TemplateId, deliveryId, body, ct).ConfigureAwait(false);
                if (claim.Status == WebhookDeliveryStatus.Fresh)
                {
                    _pending[tpl.TemplateId] = claim.Id;
                    fresh.Add(tpl);
                }
                replayed |= claim.Status == WebhookDeliveryStatus.Replay;
            }
            if (fresh.Count > 0)
            {
                return (fresh, null);
            }
            if (replayed)
            {
                logger.LogWarning("Webhook REPETIDO rechazado (delivery {Delivery}) desde {Ip}",
                    deliveryId, http.Connection.RemoteIpAddress);
                return (fresh, Results.Conflict(new { error = "duplicate_delivery" }));
            }
            logger.LogInformation("Webhook ya recibido (delivery {Delivery}): no se relanza nada", deliveryId);
            return (fresh, Results.Ok(new { duplicate = true, handled = false }));
        }

        /// <summary>
        /// Recorre los Templates y da por procesado cada uno al pasar al siguiente: si uno falla, el
        /// reintento no repite los builds de los anteriores.
        /// </summary>
        public async IAsyncEnumerable<TemplateForBuildView> ProcessEachAsync(IReadOnlyList<TemplateForBuildView> templates)
        {
            foreach (var tpl in templates)
            {
                yield return tpl;
                await CompleteAsync(tpl.TemplateId).ConfigureAwait(false);
            }
        }

        public async Task CompletePendingAsync()
        {
            foreach (var templateId in _pending.Keys.ToList())
            {
                await CompleteAsync(templateId).ConfigureAwait(false);
            }
        }

        private async Task CompleteAsync(string templateId)
        {
            // Fuera de _pending antes de nada: sus efectos ya salieron, así que un fallo aquí no debe
            // acabar liberando la entrega y repitiendo el build. La reserva corta la sigue protegiendo.
            if (!_pending.Remove(templateId, out var claimId))
            {
                return;
            }
            try
            {
                await ledger.CompleteAsync(claimId).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "No se pudo confirmar la entrega {Delivery} de {Template}", deliveryId, templateId);
            }
        }

        public async Task ReleasePendingAsync()
        {
            try
            {
                foreach (var claimId in _pending.Values)
                {
                    await ledger.ReleaseAsync(claimId).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                // No tapa el fallo original; la reserva caduca sola en unos minutos.
                logger.LogWarning(ex, "No se pudo liberar la entrega {Delivery}", deliveryId);
            }
        }
    }

    private static async Task<IResult> HandlePushAsync(
        HttpContext http,
        byte[] body,
        ITemplateLookup lookup,
        IInstanceLookup instanceLookup,
        IMediator mediator,
        DeliveryBatch deliveries,
        ILogger logger,
        CancellationToken ct)
    {
        GitHubPushPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<GitHubPushPayload>(body, JsonOptions);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Webhook payload no es JSON válido");
            return Results.BadRequest(new { error = "invalid_json" });
        }

        if (payload is null || payload.Branch is null || payload.Repository is null)
        {
            return Results.BadRequest(new { error = "missing_fields", detail = "ref/repository requeridos" });
        }

        var headSha = payload.HeadSha;
        if (string.IsNullOrWhiteSpace(headSha))
        {
            return Results.BadRequest(new { error = "missing_head_sha", detail = "after o head_commit.id requeridos" });
        }

        // 2. Lookup de Templates candidatos.
        var matchingTemplates = new List<TemplateForBuildView>();
        foreach (var url in payload.CandidateRepoUrls())
        {
            // F12.3 — el branch reportado por GitHub matchea contra Template.DefaultBranch
            // como filtro grueso; la decisión fina (TrackedRef) la hace BuildCompletedHandler.
            var templates = await lookup.FindByRepoAsync(url, payload.Branch, ct).ConfigureAwait(false);
            if (templates.Count > 0)
            {
                matchingTemplates.AddRange(templates);
                break;
            }
        }

        if (matchingTemplates.Count == 0)
        {
            logger.LogInformation("Webhook push para repo sin Templates registrados: {Repo} @ {Branch}",
                GitUrlRedactor.Redact(payload.Repository.CloneUrl ?? string.Empty), payload.Branch);
            // OT-012 (H3): la misma respuesta que una firma invalida. Antes era 200
            // {matched_templates:0} vs 401, un oraculo anonimo de que repo+rama tiene Template.
            return Results.Unauthorized();
        }

        // 3. Validar firma por Template: cada Template conserva su propio WebhookSecret.
        var signatureHeader = http.Request.Headers["X-Hub-Signature-256"].ToString();
        var authenticatedTemplates = WebhookTemplateAuthenticator.FilterAuthenticatedTemplates(
            matchingTemplates,
            signatureHeader,
            body);
        if (authenticatedTemplates.Count == 0)
        {
            logger.LogWarning("Webhook firma inválida desde {Ip}", http.Connection.RemoteIpAddress);
            return Results.Unauthorized();
        }

        // OT-012 (H3): firma valida != entrega nueva. La firma no cubre ningun nonce.
        (authenticatedTemplates, var duplicate) = await deliveries
            .KeepFreshAsync(authenticatedTemplates, http, ct).ConfigureAwait(false);
        if (duplicate is not null)
        {
            return duplicate;
        }

        // 4. Fan-out: por cada Template autenticado, evaluar WatchPaths y encolar Build.
        var affectedPaths = payload.AllAffectedPaths();
        var pusher = payload.Pusher?.Name ?? payload.Pusher?.Email;
        var triggered = new List<string>();
        var skipped = new List<string>();

        var nativeRedeploys = new List<string>();
        await foreach (var tpl in deliveries.ProcessEachAsync(authenticatedTemplates).ConfigureAwait(false))
        {
            if (!WatchPathMatcher.AnyMatches(affectedPaths, tpl.WatchPaths))
            {
                skipped.Add(tpl.TemplateId);
                continue;
            }

            // F13.1 — Template multi-servicio (Services): en vez del build single-container,
            // resolvemos las Instances que trackean esta rama y disparamos el deploy NATIVO
            // (build-from-git/registry por servicio). Una push genera deploy SOLO de los
            // ambientes cuyo branch coincide → "1 o 2 imágenes según a dónde se pusheó".
            if (tpl.Services is { Count: > 0 })
            {
                // ResolveTrackedRef devuelve el ref completo (refs/heads/<branch>), así que
                // matcheamos contra payload.Ref, no el branch corto.
                var affected = await instanceLookup
                    .FindByTrackedRefAsync(tpl.TemplateId, payload.Ref!, autoDeployOnly: false, ct)
                    .ConfigureAwait(false);
                foreach (var inst in affected)
                {
                    await mediator.Publish(
                        new NativeRedeployRequestedIntegrationEvent(inst.InstanceId, $"push {payload.Branch}@{headSha[..Math.Min(7, headSha.Length)]}"),
                        ct).ConfigureAwait(false);
                    nativeRedeploys.Add(inst.InstanceId);
                }
                triggered.Add(tpl.TemplateId);
                continue;
            }

            var cmd = new TriggerBuildCommand(
                TemplateId: tpl.TemplateId,
                GitSha: headSha,
                GitRef: payload.Ref!,
                Trigger: BuildTrigger.Webhook,
                TriggeredBy: pusher);

            var result = await mediator.Send(cmd, ct).ConfigureAwait(false);
            if (result.IsSuccess)
            {
                triggered.Add(tpl.TemplateId);
            }
            else
            {
                logger.LogWarning("No se pudo encolar build para template {Tpl}: {Code} {Msg}",
                    tpl.TemplateId, result.Error.Code, result.Error.Message);
            }
        }

        return Results.Ok(new
        {
            matched_templates = authenticatedTemplates.Count,
            triggered_template_ids = triggered,
            skipped_template_ids = skipped,
            native_redeploy_instance_ids = nativeRedeploys,
            head_sha = headSha,
        });
    }

    private static async Task<IResult> HandlePullRequestAsync(
        HttpContext http,
        byte[] body,
        ITemplateLookup lookup,
        IMediator mediator,
        IGitHubUserResolver gitHubUsers,
        IPreviewInstanceCoordinator coordinator,
        DeliveryBatch deliveries,
        ILogger logger,
        CancellationToken ct)
    {
        GitHubPullRequestPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<GitHubPullRequestPayload>(body, JsonOptions);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Webhook PR payload inválido");
            return Results.BadRequest(new { error = "invalid_json" });
        }
        if (payload is null
            || payload.Action is null
            || payload.PullRequest is null
            || payload.PullRequest.Head is null
            || payload.PullRequest.Number is null
            || payload.Repository is null)
        {
            return Results.BadRequest(new { error = "missing_fields" });
        }

        // 1. Match Templates por repo. NOTA: no filtramos por branch — un PR puede tener
        // base.ref diferente al DefaultBranch. Buscamos cualquier Template configurado al repo.
        var matchingTemplates = new List<TemplateForBuildView>();
        foreach (var url in payload.CandidateRepoUrls())
        {
            var templates = await lookup.FindAllByRepoAsync(url, ct).ConfigureAwait(false);
            if (templates.Count > 0)
            {
                matchingTemplates.AddRange(templates);
                break;
            }
        }
        if (matchingTemplates.Count == 0)
        {
            logger.LogInformation("PR webhook para repo sin Templates: {Repo}",
                GitUrlRedactor.Redact(payload.Repository.CloneUrl ?? string.Empty));
            // OT-012 (H3): misma respuesta que firma invalida (sin oraculo de Templates).
            return Results.Unauthorized();
        }

        // 2. Validar HMAC por Template, igual que push.
        var signatureHeader = http.Request.Headers["X-Hub-Signature-256"].ToString();
        var authenticatedTemplates = WebhookTemplateAuthenticator.FilterAuthenticatedTemplates(
            matchingTemplates,
            signatureHeader,
            body);
        if (authenticatedTemplates.Count == 0)
        {
            logger.LogWarning("PR webhook firma inválida desde {Ip}", http.Connection.RemoteIpAddress);
            return Results.Unauthorized();
        }

        (authenticatedTemplates, var duplicate) = await deliveries
            .KeepFreshAsync(authenticatedTemplates, http, ct).ConfigureAwait(false);
        if (duplicate is not null)
        {
            return duplicate;
        }

        var prNumber = payload.PullRequest.Number.Value;
        var headSha = payload.PullRequest.Head.Sha;
        var prRef = $"refs/pull/{prNumber}/head";

        // 3. Router por action.
        return payload.Action switch
        {
            "opened" or "reopened" => await OpenOrReopenAsync(
                payload, deliveries, authenticatedTemplates, prNumber, headSha, prRef,
                mediator, gitHubUsers, coordinator, logger, ct).ConfigureAwait(false),
            "synchronize" => await SynchronizeAsync(
                deliveries, authenticatedTemplates, prNumber, headSha, prRef, mediator, logger, ct).ConfigureAwait(false),
            "closed" => await ClosedAsync(deliveries, authenticatedTemplates, prNumber, coordinator, logger, ct).ConfigureAwait(false),
            _ => Results.Ok(new { action = payload.Action, handled = false }),
        };
    }

    private static async Task<IResult> OpenOrReopenAsync(
        GitHubPullRequestPayload payload,
        DeliveryBatch deliveries,
        IReadOnlyList<TemplateForBuildView> matchingTemplates,
        int prNumber,
        string? headSha,
        string prRef,
        IMediator mediator,
        IGitHubUserResolver gitHubUsers,
        IPreviewInstanceCoordinator coordinator,
        ILogger logger,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(headSha))
        {
            return Results.BadRequest(new { error = "missing_head_sha" });
        }
        var prAuthorLogin = payload.PullRequest?.User?.Login;
        var hasLabel = payload.PullRequest?.Labels.Any(l =>
            string.Equals(l.Name, PreviewLabel, StringComparison.OrdinalIgnoreCase)) ?? false;

        // Mapear PR author → User Aethra (puede ser null si no se configuró handle).
        string? createdByUserId = null;
        if (!string.IsNullOrWhiteSpace(prAuthorLogin))
        {
            createdByUserId = await gitHubUsers.FindByGitHubUsernameAsync(prAuthorLogin, ct).ConfigureAwait(false);
        }

        var processed = new List<object>();
        await foreach (var tpl in deliveries.ProcessEachAsync(matchingTemplates).ConfigureAwait(false))
        {
            // Filtro fino: opt-in del Template O label aethra-preview en el PR.
            var optIn = tpl.AutoPreviewPullRequests || hasLabel;
            if (!optIn)
            {
                processed.Add(new
                {
                    template_id = tpl.TemplateId,
                    action = "skipped",
                    reason = "auto_preview_disabled_and_no_label",
                });
                continue;
            }

            // Si el author no está mapeado, skip con razón clara — la UI puede leer el log.
            if (createdByUserId is null)
            {
                processed.Add(new
                {
                    template_id = tpl.TemplateId,
                    action = "skipped",
                    reason = "github_user_not_mapped",
                    github_login = prAuthorLogin,
                });
                continue;
            }

            // Provisioning de la Instance ephemeral (idempotente).
            var prov = await coordinator.EnsurePreviewAsync(tpl.TemplateId, prNumber, headSha, createdByUserId, ct)
                .ConfigureAwait(false);
            if (prov.Status is PreviewProvisioningStatus.QuotaExceeded)
            {
                processed.Add(new
                {
                    template_id = tpl.TemplateId,
                    action = "skipped",
                    reason = "quota_exceeded",
                    current = prov.QuotaActual,
                    max = prov.QuotaMax,
                });
                continue;
            }
            if (prov.Status is PreviewProvisioningStatus.NoVmAvailable)
            {
                processed.Add(new { template_id = tpl.TemplateId, action = "skipped", reason = "no_preview_vm_available" });
                continue;
            }
            if (prov.Status is PreviewProvisioningStatus.PreviewsDisabled)
            {
                processed.Add(new { template_id = tpl.TemplateId, action = "skipped", reason = "previews_disabled" });
                continue;
            }
            if (prov.Status is PreviewProvisioningStatus.TemplateNotFound)
            {
                processed.Add(new { template_id = tpl.TemplateId, action = "skipped", reason = "template_not_found" });
                continue;
            }

            // Disparar build sobre refs/pull/N/head — el fan-out de BuildCompletedHandler
            // filtra por TrackedRef y solo redeploya la Instance ephemeral creada.
            var cmd = new TriggerBuildCommand(
                TemplateId: tpl.TemplateId,
                GitSha: headSha,
                GitRef: prRef,
                Trigger: BuildTrigger.Webhook,
                TriggeredBy: prAuthorLogin);
            var buildResult = await mediator.Send(cmd, ct).ConfigureAwait(false);
            if (!buildResult.IsSuccess)
            {
                logger.LogWarning("Build PR no se pudo encolar para template {Tpl}: {Code} {Msg}",
                    tpl.TemplateId, buildResult.Error.Code, buildResult.Error.Message);
            }
            processed.Add(new
            {
                template_id = tpl.TemplateId,
                action = prov.Status == PreviewProvisioningStatus.Created ? "created" : "reused",
                instance_id = prov.InstanceId,
                hostname = prov.Hostname,
                build_queued = buildResult.IsSuccess,
            });
        }

        return Results.Ok(new
        {
            action = payload.Action,
            pr_number = prNumber,
            results = processed,
        });
    }

    private static async Task<IResult> SynchronizeAsync(
        DeliveryBatch deliveries,
        IReadOnlyList<TemplateForBuildView> matchingTemplates,
        int prNumber,
        string? headSha,
        string prRef,
        IMediator mediator,
        ILogger logger,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(headSha))
        {
            return Results.BadRequest(new { error = "missing_head_sha" });
        }
        var processed = new List<object>();
        await foreach (var tpl in deliveries.ProcessEachAsync(matchingTemplates).ConfigureAwait(false))
        {
            var cmd = new TriggerBuildCommand(
                TemplateId: tpl.TemplateId,
                GitSha: headSha,
                GitRef: prRef,
                Trigger: BuildTrigger.Webhook,
                TriggeredBy: null);
            var result = await mediator.Send(cmd, ct).ConfigureAwait(false);
            processed.Add(new
            {
                template_id = tpl.TemplateId,
                build_queued = result.IsSuccess,
                error = result.IsSuccess ? null : result.Error.Code,
            });
            if (!result.IsSuccess)
            {
                logger.LogWarning("Build PR sync no encolado {Tpl}: {Code}", tpl.TemplateId, result.Error.Code);
            }
        }
        return Results.Ok(new { action = "synchronize", pr_number = prNumber, results = processed });
    }

    private static async Task<IResult> ClosedAsync(
        DeliveryBatch deliveries,
        IReadOnlyList<TemplateForBuildView> matchingTemplates,
        int prNumber,
        IPreviewInstanceCoordinator coordinator,
        ILogger logger,
        CancellationToken ct)
    {
        var processed = new List<object>();
        await foreach (var tpl in deliveries.ProcessEachAsync(matchingTemplates).ConfigureAwait(false))
        {
            var teardown = await coordinator.TeardownPreviewAsync(tpl.TemplateId, prNumber, ct).ConfigureAwait(false);
            processed.Add(new
            {
                template_id = tpl.TemplateId,
                status = teardown.Status.ToString(),
                instance_id = teardown.InstanceId,
            });
            if (teardown.Status == PreviewTeardownStatus.Removed)
            {
                logger.LogInformation("Preview {Inst} (PR #{N}) eliminada", teardown.InstanceId, prNumber);
            }
        }
        return Results.Ok(new { action = "closed", pr_number = prNumber, results = processed });
    }
}
