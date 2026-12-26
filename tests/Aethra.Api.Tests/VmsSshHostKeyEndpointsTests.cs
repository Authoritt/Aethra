using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Aethra.Modules.Mcp.Security;
using Aethra.Modules.Mcp.Tools;
using Aethra.Modules.Vms.Domain;
using Aethra.Modules.Vms.Presentation;
using Aethra.Modules.Vms.UseCases.Dtos;
using Aethra.Modules.Vms.UseCases.Vms.Commands;
using Aethra.Modules.Vms.UseCases.Vms.Queries;
using Aethra.Shared.Contracts.Authentication;
using Aethra.Shared.Kernel.Errors;
using Aethra.Shared.Kernel.Results;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Xunit;

namespace Aethra.Api.Tests;

public sealed class VmsSshHostKeyEndpointsTests(VmsSshHostKeyApiFactory factory)
    : IClassFixture<VmsSshHostKeyApiFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    public const string ValidFingerprint = "SHA256:OwJWE9o9Sh2G6lT66MH5qOLhtBQbNdw3G/jbDjDLG+8";

    [Fact]
    public async Task ProbeSshHostKey_without_auth_returns_unauthorized()
    {
        var response = await _client.PostAsJsonAsync("/api/vms/ssh/probe", new { host = "10.0.0.5", port = 22 });
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task RotateVmHostKey_without_auth_returns_unauthorized()
    {
        var response = await _client.PostAsJsonAsync("/api/vms/vm_01JTESTVM00000000000000/ssh/rotate-host-key",
            new { newFingerprint = ValidFingerprint });
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ProbeSshHostKey_with_read_scope_returns_forbidden()
    {
        // B1: sondear un host libre exige vms:write; un visualizador (vms:read) recibe 403.
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/vms/ssh/probe")
        {
            Content = JsonContent.Create(new { host = "10.0.0.5", port = 22 }),
        };
        req.Headers.Add(VmsSshHostKeyApiFactory.CallerHeader, "read-caller");

        var response = await _client.SendAsync(req);
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ProbeSshHostKey_with_write_scope_returns_ok_probe_result()
    {
        factory.Mediator.Send(Arg.Any<ProbeVmHostKeyQuery>(), Arg.Any<CancellationToken>())
            .Returns(Result<ProbeVmHostKeyResult>.Success(new ProbeVmHostKeyResult(
                Port: 22,
                HostKeyType: "ssh-ed25519",
                Fingerprint: ValidFingerprint,
                MatchesPinned: true,
                PinnedFingerprint: ValidFingerprint,
                Success: true)));

        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/vms/ssh/probe")
        {
            Content = JsonContent.Create(new { host = "10.0.0.5", port = 22 }),
        };
        req.Headers.Add(VmsSshHostKeyApiFactory.CallerHeader, "write-caller");

        var response = await _client.SendAsync(req);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadFromJsonAsync<ProbeVmHostKeyResult>();
        body.Should().NotBeNull();
        body!.Fingerprint.Should().Be(ValidFingerprint);
        body.MatchesPinned.Should().BeTrue();
    }

    [Fact]
    public async Task ProbeSshHostKey_is_rate_limited_per_real_client_ip()
    {
        // B1: el sondeo libre tiene cupo propio (10 por 60 s por defecto) por IP real tras el tunel,
        // separado del cupo del login.
        factory.Mediator.Send(Arg.Any<ProbeVmHostKeyQuery>(), Arg.Any<CancellationToken>())
            .Returns(Result<ProbeVmHostKeyResult>.Success(new ProbeVmHostKeyResult(
                Port: 22,
                HostKeyType: "ssh-ed25519",
                Fingerprint: ValidFingerprint,
                MatchesPinned: false,
                PinnedFingerprint: null,
                Success: true)));

        async Task<HttpStatusCode> ProbeAsync()
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/vms/ssh/probe")
            {
                Content = JsonContent.Create(new { host = "10.0.0.5", port = 22 }),
            };
            req.Headers.Add(VmsSshHostKeyApiFactory.CallerHeader, "write-caller");
            req.Headers.Add(AethraApiFactory.PeerHeader, AethraApiFactory.BridgeGateway);
            req.Headers.Add("CF-Connecting-IP", "203.0.113.77");
            using var res = await _client.SendAsync(req);
            return res.StatusCode;
        }

        for (var i = 0; i < 10; i++)
        {
            (await ProbeAsync()).Should().Be(HttpStatusCode.OK);
        }
        (await ProbeAsync()).Should().Be((HttpStatusCode)429);
    }

    [Fact]
    public async Task ProbeVmSshHostKey_with_read_scope_returns_ok()
    {
        factory.Mediator.Send(Arg.Any<ProbeVmHostKeyQuery>(), Arg.Any<CancellationToken>())
            .Returns(Result<ProbeVmHostKeyResult>.Success(new ProbeVmHostKeyResult(
                Port: 22,
                HostKeyType: "ssh-ed25519",
                Fingerprint: ValidFingerprint,
                MatchesPinned: true,
                PinnedFingerprint: ValidFingerprint,
                Success: true)));

        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/vms/vm_01JTESTVM00000000000000/ssh/probe");
        req.Headers.Add(VmsSshHostKeyApiFactory.CallerHeader, "read-caller");

        var response = await _client.SendAsync(req);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadFromJsonAsync<ProbeVmHostKeyResult>();
        body.Should().NotBeNull();
        body!.Fingerprint.Should().Be(ValidFingerprint);
    }

    [Fact]
    public async Task RotateVmHostKey_with_read_scope_returns_forbidden()
    {
        // N7: el rol de solo lectura no puede rotar huellas.
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/vms/vm_01JTESTVM00000000000000/ssh/rotate-host-key")
        {
            Content = JsonContent.Create(new { newFingerprint = ValidFingerprint }),
        };
        req.Headers.Add(VmsSshHostKeyApiFactory.CallerHeader, "read-caller");

        var response = await _client.SendAsync(req);
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task RotateVmHostKey_with_only_write_scope_returns_forbidden()
    {
        // GH-137: vms:write instala, pero no puede volver a declarar de confianza un host distinto.
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/vms/vm_01JTESTVM00000000000000/ssh/rotate-host-key")
        {
            Content = JsonContent.Create(new { newFingerprint = ValidFingerprint }),
        };
        req.Headers.Add(VmsSshHostKeyApiFactory.CallerHeader, "write-caller");

        var response = await _client.SendAsync(req);
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("write-caller", true, HttpStatusCode.Forbidden)]
    [InlineData("write-caller", false, HttpStatusCode.Accepted)]
    [InlineData("rotate-caller", true, HttpStatusCode.Accepted)]
    public async Task AutoInstall_only_rotates_the_host_key_with_the_rotate_scope(
        string caller, bool rotateHostKey, HttpStatusCode expected)
    {
        var vmId = $"vm_{Guid.NewGuid():N}";
        factory.Mediator.Send(Arg.Is<AutoInstallSatelliteCommand>(c => c.VmId == vmId), Arg.Any<CancellationToken>())
            .Returns(Result<AutoInstallSatelliteResult>.Success(
                new AutoInstallSatelliteResult(vmId, "Installing", "/status", "/hub")));

        using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/vms/{vmId}/install/auto")
        {
            Content = JsonContent.Create(new VmsEndpoints.AutoInstallRequest(
                Ssh: null, InstallContainerRuntime: false, ContainerRuntime: "docker", DryRun: false,
                ExpectedHostKeyFingerprint: ValidFingerprint, RotateHostKey: rotateHostKey)),
        };
        req.Headers.Add(VmsSshHostKeyApiFactory.CallerHeader, caller);

        var response = await _client.SendAsync(req);
        response.StatusCode.Should().Be(expected);

        var origin = rotateHostKey ? new HostKeyRotationOrigin("api_key", "apk_test", "install") : null;
        await factory.Mediator.Received(expected == HttpStatusCode.Accepted ? 1 : 0).Send(
            Arg.Is<AutoInstallSatelliteCommand>(c => c.VmId == vmId && c.HostKeyRotation == origin),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("vms:write", false)]
    [InlineData("vms:host-key:rotate", true)]
    [InlineData("*", true)]
    public async Task Mcp_rotate_tool_requires_the_rotate_scope(string scope, bool allowed)
    {
        var mediator = Substitute.For<IMediator>();
        mediator.Send(Arg.Any<RotateVmHostKeyCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result<VmDto>.Failure(Error.NotFound("vm.not_found", "no existe")));
        var caller = Substitute.For<IMcpCallerContext>();
        caller.HasScope(Arg.Any<string>()).Returns(c => scope == "*" || scope == c.Arg<string>());
        caller.ApiKeyId.Returns("apk_test");

        var response = await new VmInstallTools(mediator, caller).RotateHostKeyAsync(
            "vm_1", ValidFingerprint, CancellationToken.None);

        JsonSerializer.Serialize(response).Contains("insufficient_scope").Should().Be(!allowed);
        await mediator.Received(allowed ? 1 : 0).Send(
            Arg.Is<RotateVmHostKeyCommand>(c => c.Origin == new HostKeyRotationOrigin("api_key", "apk_test", "mcp")),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RotateVmHostKey_with_rotate_scope_returns_ok_and_passes_the_actor()
    {
        factory.Mediator.Send(Arg.Any<RotateVmHostKeyCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result<VmDto>.Success(new VmDto(
                Id: "vm_01JTESTVM00000000000000",
                Slug: "test-vm",
                Name: "Test VM",
                PublicIp: "10.0.0.5",
                PrivateIp: null,
                Description: null,
                Status: "Pending",
                CreatedAt: DateTimeOffset.UtcNow,
                UpdatedAt: DateTimeOffset.UtcNow,
                LastConnectedAt: null,
                LastDisconnectedAt: null,
                Hostname: null,
                KernelVersion: null,
                CpuModel: null,
                CpuCores: null,
                TotalMemoryBytes: null,
                AgentVersion: null,
                AcceptsPreviews: true,
                SshHostKeyFingerprint: ValidFingerprint)));

        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/vms/vm_01JTESTVM00000000000000/ssh/rotate-host-key")
        {
            Content = JsonContent.Create(new { newFingerprint = ValidFingerprint }),
        };
        req.Headers.Add(VmsSshHostKeyApiFactory.CallerHeader, "rotate-caller");

        var response = await _client.SendAsync(req);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await factory.Mediator.Received(1).Send(
            Arg.Is<RotateVmHostKeyCommand>(c => c.Origin == new HostKeyRotationOrigin("api_key", "apk_test", "http")),
            Arg.Any<CancellationToken>());

        var body = await response.Content.ReadFromJsonAsync<VmDto>();
        body.Should().NotBeNull();
        body!.SshHostKeyFingerprint.Should().Be(ValidFingerprint);
    }

    [Fact]
    public async Task AutoInstall_with_mismatched_key_returns_conflict()
    {
        factory.Mediator.Send(Arg.Any<AutoInstallSatelliteCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result<AutoInstallSatelliteResult>.Failure(
                Error.Conflict("ssh.host_key_mismatch", "La huella esperada no coincide con la registrada")));

        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/vms/vm_01JTESTVM00000000000000/install/auto")
        {
            Content = JsonContent.Create(new VmsEndpoints.AutoInstallRequest(
                Ssh: new VmsEndpoints.SshBlock("10.0.0.5", 22, "root", "password", "pass", "SHA256:BADKEY"),
                InstallContainerRuntime: false,
                ContainerRuntime: "docker",
                DryRun: false,
                ExpectedHostKeyFingerprint: "SHA256:BADKEY",
                RotateHostKey: false)),
        };
        req.Headers.Add(VmsSshHostKeyApiFactory.CallerHeader, "write-caller");

        var response = await _client.SendAsync(req);
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }
}

public sealed class VmsSshHostKeyApiFactory : AethraApiFactory
{
    public const string CallerHeader = "X-Test-Vms-Caller";
    public IMediator Mediator { get; } = Substitute.For<IMediator>();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IMediator>();
            services.AddSingleton(Mediator);

            services.RemoveAll<IAuthenticationService>();
            services.AddScoped<IAuthenticationService, HeaderAuthenticationService>();
        });
    }

    private sealed class HeaderAuthenticationService : IAuthenticationService
    {
        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme)
        {
            var caller = context.Request.Headers[CallerHeader].ToString();
            var requestedScheme = scheme ?? ApiKeyAuthSchemes.CookieScheme;
            if (string.IsNullOrEmpty(caller))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, "test-user"),
                new(ApiKeyAuthSchemes.ApiKeyIdClaim, "apk_test"),
            };

            if (caller == "read-caller")
            {
                claims.Add(new(ApiKeyAuthSchemes.ScopeClaim, "vms:read"));
            }
            else if (caller == "write-caller")
            {
                claims.Add(new(ApiKeyAuthSchemes.ScopeClaim, "vms:read"));
                claims.Add(new(ApiKeyAuthSchemes.ScopeClaim, "vms:write"));
            }
            else if (caller == "rotate-caller")
            {
                claims.Add(new(ApiKeyAuthSchemes.ScopeClaim, "vms:write"));
                claims.Add(new(ApiKeyAuthSchemes.ScopeClaim, "vms:host-key:rotate"));
            }

            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, requestedScheme));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, requestedScheme)));
        }

        public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        }

        public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        }

        public Task SignInAsync(
            HttpContext context,
            string? scheme,
            ClaimsPrincipal principal,
            AuthenticationProperties? properties) => throw new NotSupportedException();

        public Task SignOutAsync(
            HttpContext context,
            string? scheme,
            AuthenticationProperties? properties) => throw new NotSupportedException();
    }
}
