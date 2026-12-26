using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Aethra.Api.Bootstrap;
using Aethra.Modules.Identity.UseCases.Totp;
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
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Aethra.Api.Tests;

/// <summary>
/// GH #134 — <c>/disable</c> y <c>/regenerate-recovery-codes</c> verifican recovery codes (Argon2id):
/// cupo propio por usuario (aqui 2 por ventana), sin pisar el rechazo del login.
/// </summary>
public sealed class TotpRateLimitTests
{
    private const string Disable = "/api/identity/me/totp/disable";
    private const string Regenerate = "/api/identity/me/totp/regenerate-recovery-codes";

    [Theory]
    [InlineData(Disable)]
    [InlineData(Regenerate)]
    public async Task Exceeding_the_budget_returns_429_with_retry_after_only_for_that_user(string path)
    {
        using var factory = new TotpRateLimitFactory();
        using var client = factory.CreateClient();

        for (var i = 0; i < TotpRateLimitFactory.PermitLimit; i++)
        {
            using var allowed = await PostAsync(client, path, "usr_a", "203.0.113.10");
            allowed.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity, "dentro del cupo responde el comando");
        }

        // Cambiar de IP no estrena cupo: la particion es el usuario.
        using var limited = await PostAsync(client, path, "usr_a", "203.0.113.11");
        limited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        limited.Headers.RetryAfter.Should().NotBeNull();
        limited.Headers.RetryAfter!.Delta!.Value.Should().BePositive();

        // Otro usuario desde la MISMA IP conserva el suyo.
        using var other = await PostAsync(client, path, "usr_b", "203.0.113.10");
        other.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);

        factory.Logs.Should().ContainSingle(l =>
            l.Category == "Aethra.Auth.TotpRateLimit" && l.EventId == TotpRateLimiting.RejectedEventId.Id);
        factory.Logs.Should().NotContain(l => l.Category == "Aethra.Auth.RateLimit");
    }

    [Fact]
    public async Task Both_endpoints_share_the_same_budget()
    {
        using var factory = new TotpRateLimitFactory();
        using var client = factory.CreateClient();

        using var first = await PostAsync(client, Disable, "usr_a", "203.0.113.10");
        using var second = await PostAsync(client, Regenerate, "usr_a", "203.0.113.10");
        using var third = await PostAsync(client, Disable, "usr_a", "203.0.113.10");

        first.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        second.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        third.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Login_rejection_keeps_its_own_log()
    {
        using var factory = new TotpRateLimitFactory();
        using var client = factory.CreateClient();

        HttpStatusCode last = default;
        for (var i = 0; i < 4; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/auth/login/totp")
            {
                Content = JsonContent.Create(new { totp_token = "x", code = "000000" }),
            };
            req.Headers.Host = AethraApiFactory.PanelHost;
            req.Headers.Add(AethraApiFactory.PeerHeader, "198.51.100.60");
            using var res = await client.SendAsync(req);
            last = res.StatusCode;
        }

        last.Should().Be(HttpStatusCode.TooManyRequests);
        factory.Logs.Should().Contain(l => l.Category == "Aethra.Auth.RateLimit");
        factory.Logs.Should().NotContain(l => l.Category == "Aethra.Auth.TotpRateLimit");
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, string user, string ip)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(new { code = "ABCD2345" }),
        };
        req.Headers.Host = AethraApiFactory.PanelHost;
        req.Headers.Add(AethraApiFactory.PeerHeader, AethraApiFactory.BridgeGateway);
        req.Headers.Add("CF-Connecting-IP", ip);
        req.Headers.Add(TotpRateLimitFactory.UserHeader, user);
        return await client.SendAsync(req);
    }

    private sealed record LogEntry(string Category, int EventId);

    private sealed class TotpRateLimitFactory : AethraApiFactory
    {
        public const int PermitLimit = 2;
        public const string UserHeader = "X-Test-User";

        public ConcurrentQueue<LogEntry> Logs { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            // UseSetting (no ConfigureAppConfiguration): Program lee el cupo antes de Build().
            builder.UseSetting("Panel:TotpRateLimit:PermitLimit", PermitLimit.ToString(System.Globalization.CultureInfo.InvariantCulture));
            builder.UseSetting("Panel:TotpRateLimit:WindowSeconds", "600");
            builder.ConfigureTestServices(services =>
            {
                var mediator = Substitute.For<IMediator>();
                var invalid = Error.Validation("totp.invalid_code", "invalid");
                mediator.Send(Arg.Any<DisableTotpCommand>(), Arg.Any<CancellationToken>())
                    .Returns(Result.Failure(invalid));
                mediator.Send(Arg.Any<RegenerateRecoveryCodesCommand>(), Arg.Any<CancellationToken>())
                    .Returns(Result<RegenerateRecoveryCodesResultDto>.Failure(invalid));
                services.RemoveAll<IMediator>();
                services.AddSingleton(mediator);

                services.RemoveAll<IAuthenticationService>();
                services.AddScoped<IAuthenticationService, UserHeaderAuthenticationService>();

                services.RemoveAll<ILoggerFactory>();
                services.AddSingleton<ILoggerFactory>(
                    _ => LoggerFactory.Create(logging => logging.AddProvider(new QueueLoggerProvider(Logs))));
            });
        }
    }

    private sealed class UserHeaderAuthenticationService : IAuthenticationService
    {
        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme)
        {
            var user = context.Request.Headers[TotpRateLimitFactory.UserHeader].ToString();
            var requested = scheme ?? AuthSchemes.Cookie;
            if (string.IsNullOrEmpty(user) || requested != AuthSchemes.Cookie)
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user)], requested);
            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(new ClaimsPrincipal(identity), requested)));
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
            HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties)
            => throw new NotSupportedException();

        public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties)
            => throw new NotSupportedException();
    }

    private sealed class QueueLoggerProvider(ConcurrentQueue<LogEntry> entries) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new QueueLogger(categoryName, entries);

        public void Dispose()
        {
        }

        private sealed class QueueLogger(string category, ConcurrentQueue<LogEntry> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                {
                    entries.Enqueue(new LogEntry(category, eventId.Id));
                }
            }
        }
    }
}
