using System.Net;
using System.Security.Cryptography;
using System.Text;
using Aethra.Modules.Deployments.Webhooks;
using Aethra.Shared.Contracts.Deployments;
using Aethra.Shared.Contracts.Projects;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Xunit;

namespace Aethra.Api.Tests;

/// <summary>
/// OT-012 (H3 de OT-011) contra el endpoint real <c>POST /webhooks/git</c>: sin oraculo de
/// Templates (401 uniforme) y sin replay de un cuerpo firmado.
/// </summary>
public sealed class GitWebhookTests(GitWebhookTests.Factory factory) : IClassFixture<GitWebhookTests.Factory>
{
    private const string Secret = "s3cret-ot012";
    private const string KnownRepo = "https://github.com/acme/known.git";
    private const string TwinRepo = "https://github.com/acme/twin.git";
    private const string SecretB = "otro-secreto-ot012";

    private const string NativeRepo = "https://github.com/acme/native.git";
    private const string PreviewRepo = "https://github.com/acme/preview.git";

    public sealed class Factory : AethraApiFactory
    {
        public RedeployRecorder Redeploys { get; } = new();
        public IPreviewInstanceCoordinator Previews { get; } = Substitute.For<IPreviewInstanceCoordinator>();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                var lookup = Substitute.For<ITemplateLookup>();
                lookup.FindByRepoAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                    .Returns(ci => Task.FromResult<IReadOnlyList<TemplateForBuildView>>(
                        ci.ArgAt<string>(0) switch
                        {
                            KnownRepo => [Template()],
                            // Dos Templates del mismo repo+rama, cada uno con su webhook y su secreto.
                            TwinRepo => [Template("tpl_twin_a", TwinRepo, Secret), Template("tpl_twin_b", TwinRepo, SecretB)],
                            // Multi-servicio y sin WatchPaths: cada push lanza redeploys nativos.
                            NativeRepo => [NativeTemplate("tpl_native_a"), NativeTemplate("tpl_native_b")],
                            _ => [],
                        }));
                lookup.FindAllByRepoAsync(PreviewRepo, Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult<IReadOnlyList<TemplateForBuildView>>([Template("tpl_preview", PreviewRepo)]));
                services.RemoveAll<ITemplateLookup>();
                services.AddSingleton(lookup);

                // Sin BD: la durabilidad del registro se prueba contra PostgreSQL en Deployments.Tests.
                services.RemoveAll<IWebhookDeliveryLedger>();
                services.AddSingleton<IWebhookDeliveryLedger, InMemoryLedger>();

                var instances = Substitute.For<IInstanceLookup>();
                instances.FindByTrackedRefAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                    .Returns(ci => Task.FromResult<IReadOnlyList<InstanceForDeployView>>([Instance(ci.ArgAt<string>(0))]));
                services.RemoveAll<IInstanceLookup>();
                services.AddSingleton(instances);

                services.RemoveAll<INotificationHandler<NativeRedeployRequestedIntegrationEvent>>();
                services.AddSingleton<INotificationHandler<NativeRedeployRequestedIntegrationEvent>>(Redeploys);

                Previews.TeardownPreviewAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                    .Returns(async _ =>
                    {
                        await Task.Delay(50);
                        return new PreviewTeardownResult(PreviewTeardownStatus.Removed, "ins_preview");
                    });
                services.RemoveAll<IPreviewInstanceCoordinator>();
                services.AddSingleton(Previews);
            });
        }

        // WatchPaths que nunca casa: la entrega autentica se acepta y no dispara builds (sin BD).
        private static TemplateForBuildView Template(
            string id = "tpl_1", string repo = KnownRepo, string secret = Secret) => new(
            TemplateId: id, ProjectId: "prj_1", Slug: id, Name: id,
            GitRepoUrl: repo, Branch: "main", WebhookSecret: secret, BaseDirectory: ".",
            WatchPaths: ["never/**"], BuildType: "dockerfile", DockerfilePath: "Dockerfile");

        private static TemplateForBuildView NativeTemplate(string id) => Template(id, NativeRepo) with
        {
            WatchPaths = [],
            Services = [new TemplateServiceView("api", "acme/api:latest", 8080, ["/"], [])],
        };

        private static InstanceForDeployView Instance(string templateId) => new(
            InstanceId: $"ins_of_{templateId}", TemplateId: templateId, ClientId: "cli_1", ProjectId: "prj_1",
            Slug: "acme", Environment: "production", TargetVmId: "vm_1", ContainerName: "acme",
            AutoDeployOnNewBuild: true, CustomDomain: null, AutoHostname: null, PrimaryContainerPort: null);
    }

    /// <summary>Cuenta los redeploys lanzados y puede hacer fallar el de una instancia una vez.</summary>
    public sealed class RedeployRecorder : INotificationHandler<NativeRedeployRequestedIntegrationEvent>
    {
        private readonly List<(string Instance, string Reason)> _seen = [];
        private string? _failOnce;

        public void FailOnceFor(string instanceId) => _failOnce = instanceId;

        public string[] For(string sha)
        {
            lock (_seen)
            {
                return [.. _seen.Where(s => s.Reason.EndsWith("@" + sha, StringComparison.Ordinal)).Select(s => s.Instance)];
            }
        }

        public async Task Handle(NativeRedeployRequestedIntegrationEvent notification, CancellationToken cancellationToken)
        {
            // Ensancha la ventana para que las peticiones simultaneas se solapen de verdad.
            await Task.Delay(50, cancellationToken);
            if (_failOnce == notification.InstanceId)
            {
                _failOnce = null;
                throw new InvalidOperationException("fallo simulado al despachar");
            }
            lock (_seen)
            {
                _seen.Add((notification.InstanceId, notification.Reason));
            }
        }
    }

    private sealed class InMemoryLedger : IWebhookDeliveryLedger
    {
        private readonly Dictionary<string, Guid> _claims = new(StringComparer.Ordinal);

        public Task<WebhookDeliveryClaim> ClaimAsync(string templateId, string? deliveryId, byte[] body, CancellationToken ct)
        {
            string[] keys = [$"{templateId}|{deliveryId}", $"{templateId}|{Convert.ToHexString(SHA256.HashData(body))}"];
            var id = Guid.NewGuid();
            lock (_claims)
            {
                var owners = keys.Where(_claims.ContainsKey).Select(k => _claims[k]).ToList();
                if (owners.Count > 0)
                {
                    var same = owners.Count == 2 && owners[0] == owners[1];
                    return Task.FromResult(new WebhookDeliveryClaim(
                        id, same ? WebhookDeliveryStatus.AlreadyReceived : WebhookDeliveryStatus.Replay));
                }
                foreach (var key in keys)
                {
                    _claims[key] = id;
                }
            }
            return Task.FromResult(new WebhookDeliveryClaim(id, WebhookDeliveryStatus.Fresh));
        }

        public Task CompleteAsync(Guid claimId) => Task.CompletedTask;

        public Task ReleaseAsync(Guid claimId)
        {
            lock (_claims)
            {
                foreach (var key in _claims.Where(c => c.Value == claimId).Select(c => c.Key).ToList())
                {
                    _claims.Remove(key);
                }
            }
            return Task.CompletedTask;
        }
    }

    private static byte[] PushBody(string repo, string sha) => Encoding.UTF8.GetBytes(
        $$$"""{"ref":"refs/heads/main","after":"{{{sha}}}","commits":[],"repository":{"clone_url":"{{{repo}}}"}}""");

    private static string Sign(byte[] body, string secret)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        return "sha256=" + Convert.ToHexStringLower(hmac.ComputeHash(body));
    }

    private async Task<(HttpStatusCode Status, string Body)> PostAsync(
        byte[] body, string? signature, string delivery, string eventName = "push")
    {
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        using var req = new HttpRequestMessage(HttpMethod.Post, "/webhooks/git")
        {
            Content = new ByteArrayContent(body),
        };
        req.Content.Headers.ContentType = new("application/json");
        req.Headers.Host = AethraApiFactory.PanelHost;
        req.Headers.Add("X-GitHub-Event", eventName);
        req.Headers.Add("X-GitHub-Delivery", delivery);
        if (signature is not null)
        {
            req.Headers.Add("X-Hub-Signature-256", signature);
        }
        using var res = await client.SendAsync(req);
        return (res.StatusCode, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Unknown_repo_and_bad_signature_get_the_same_answer()
    {
        var unknown = await PostAsync(PushBody("https://github.com/acme/unknown.git", "a1"), "sha256=00", "d-u");
        var badSig = await PostAsync(PushBody(KnownRepo, "a2"), "sha256=00", "d-b");

        unknown.Status.Should().Be(HttpStatusCode.Unauthorized, "antes: 200 {matched_templates:0}, un oraculo");
        badSig.Status.Should().Be(HttpStatusCode.Unauthorized);
        // Mismo cuerpo salvo el traceId (unico por peticion).
        static string SinTrace(string b) => System.Text.RegularExpressions.Regex.Replace(b, "\"traceId\":\"[^\"]*\"", string.Empty);
        SinTrace(unknown.Body).Should().Be(SinTrace(badSig.Body));
    }

    [Fact]
    public async Task Signed_delivery_is_accepted_once_and_its_replay_is_rejected()
    {
        var body = PushBody(KnownRepo, "b1");
        var sig = Sign(body, Secret);

        (await PostAsync(body, sig, "d-1")).Status.Should().Be(HttpStatusCode.OK);
        var again = await PostAsync(body, sig, "d-1");
        again.Status.Should().Be(HttpStatusCode.OK, "la misma entrega otra vez no es un error (#96)");
        again.Body.Should().Contain("\"duplicate\":true").And.NotContain("matched_templates");
        (await PostAsync(body, sig, "d-1-forged")).Status.Should().Be(HttpStatusCode.Conflict,
            "la cabecera de entrega no esta firmada: cambiarla no convierte el replay en entrega nueva");
    }

    [Fact]
    public async Task A_new_push_with_a_new_body_is_accepted()
    {
        var first = PushBody(KnownRepo, "c1");
        var second = PushBody(KnownRepo, "c2");

        (await PostAsync(first, Sign(first, Secret), "d-c1")).Status.Should().Be(HttpStatusCode.OK);
        (await PostAsync(second, Sign(second, Secret), "d-c2")).Status.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task An_unauthenticated_post_cannot_burn_a_real_delivery_id()
    {
        // El registro se hace solo tras validar la firma: un anonimo que adivine/copie el id de
        // una entrega no puede hacer que la legitima se rechace como replay.
        var body = PushBody(KnownRepo, "e1");
        (await PostAsync(body, "sha256=00", "d-e1")).Status.Should().Be(HttpStatusCode.Unauthorized);

        (await PostAsync(body, Sign(body, Secret), "d-e1")).Status.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Two_templates_on_the_same_repo_and_branch_both_get_their_delivery()
    {
        // G2 de OT-012 (ALTO): GitHub manda el MISMO cuerpo por los dos webhooks (distinto secreto
        // y distinto X-GitHub-Delivery). Con la clave global por cuerpo, el segundo recibia 409.
        var body = PushBody(TwinRepo, "f1");

        (await PostAsync(body, Sign(body, Secret), "d-twin-a")).Status.Should().Be(HttpStatusCode.OK);
        (await PostAsync(body, Sign(body, SecretB), "d-twin-b")).Status.Should().Be(HttpStatusCode.OK);

        (await PostAsync(body, Sign(body, SecretB), "d-twin-b")).Body.Should().Contain("\"duplicate\":true");
        (await PostAsync(body, Sign(body, SecretB), "d-twin-forged")).Status.Should().Be(HttpStatusCode.Conflict,
            "el replay de cada webhook sigue rechazado");
    }

    [Fact]
    public async Task Concurrent_and_repeated_push_deliveries_redeploy_each_instance_once()
    {
        const string sha = "1111111";
        var body = PushBody(NativeRepo, sha);
        var sig = Sign(body, Secret);

        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => PostAsync(body, sig, "d-native")));
        await PostAsync(body, sig, "d-native");

        responses.Should().OnlyContain(r => r.Status == HttpStatusCode.OK);
        factory.Redeploys.For(sha).Should().BeEquivalentTo("ins_of_tpl_native_a", "ins_of_tpl_native_b");
    }

    [Fact]
    public async Task A_new_push_redeploys_again()
    {
        foreach (var sha in new[] { "2222222", "3333333" })
        {
            var body = PushBody(NativeRepo, sha);
            await PostAsync(body, Sign(body, Secret), "d-" + sha);
            factory.Redeploys.For(sha).Should().HaveCount(2);
        }
    }

    [Fact]
    public async Task Redelivering_after_a_partial_failure_only_processes_what_was_left()
    {
        const string sha = "4444444";
        var body = PushBody(NativeRepo, sha);
        var sig = Sign(body, Secret);
        factory.Redeploys.FailOnceFor("ins_of_tpl_native_b");

        (await PostAsync(body, sig, "d-partial")).Status.Should().Be(HttpStatusCode.InternalServerError);
        factory.Redeploys.For(sha).Should().Equal("ins_of_tpl_native_a");

        (await PostAsync(body, sig, "d-partial")).Status.Should().Be(HttpStatusCode.OK);
        factory.Redeploys.For(sha).Should().Equal("ins_of_tpl_native_a", "ins_of_tpl_native_b");
    }

    [Fact]
    public async Task Concurrent_and_repeated_pull_request_deliveries_have_one_set_of_effects()
    {
        var body = Encoding.UTF8.GetBytes(
            $$$"""{"action":"closed","number":7,"pull_request":{"number":7,"head":{"ref":"x","sha":"5555555"}},"repository":{"clone_url":"{{{PreviewRepo}}}"}}""");
        var sig = Sign(body, Secret);

        var responses = await Task.WhenAll(
            Enumerable.Range(0, 6).Select(_ => PostAsync(body, sig, "d-pr", "pull_request")));
        await PostAsync(body, sig, "d-pr", "pull_request");

        responses.Should().OnlyContain(r => r.Status == HttpStatusCode.OK);
        await factory.Previews.Received(1).TeardownPreviewAsync("tpl_preview", 7, Arg.Any<CancellationToken>());
    }
}
