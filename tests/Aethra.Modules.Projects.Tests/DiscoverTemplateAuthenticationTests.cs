using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Aethra.Modules.Projects.UseCases.Templates.Queries;
using Aethra.Shared.Infrastructure.Http;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Aethra.Modules.Projects.Tests;

/// <summary>#135: discovery con la credencial en la URL, contra un git real y un servidor local.</summary>
public sealed class DiscoverTemplateAuthenticationTests
{
    [Theory]
    [InlineData(HttpStatusCode.Forbidden, null, "template.discover_auth_failed")]
    [InlineData(HttpStatusCode.Unauthorized, null, "template.discover_auth_failed")]
    [InlineData(HttpStatusCode.Forbidden, "main", "template.discover_auth_failed")]
    [InlineData(HttpStatusCode.NotFound, null, "template.discover_clone_failed")]
    [InlineData(HttpStatusCode.NotFound, "main", "template.branch_not_found")]
    public async Task Rejected_credentials_have_their_own_error_and_travel_as_a_header(
        HttpStatusCode status, string? branch, string expectedCode)
    {
        var authorizations = new ConcurrentQueue<string?>();
        using var server = StartServer(status, authorizations, out var port);
        var handler = new DiscoverTemplateHandler(NullLogger<DiscoverTemplateHandler>.Instance, new AllowAll());

        var result = await handler.Handle(
            new DiscoverTemplateQuery($"http://bob:s3cr3t@127.0.0.1:{port}/acme/app.git", branch), CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.Error.Code.Should().Be(expectedCode);
        result.Error.Message.Should().NotContain("s3cr3t");
        // Con la credencial en la URL git no la manda hasta recibir un 401: que llegue ya en la PRIMERA
        // petición demuestra que viaja como cabecera por entorno y no en argv.
        authorizations.Should().NotBeEmpty().And.OnlyContain(
            a => a == "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("bob:s3cr3t")));
    }

    private static HttpListener StartServer(HttpStatusCode status, ConcurrentQueue<string?> authorizations, out int port)
    {
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var ctx = await listener.GetContextAsync();
                    authorizations.Enqueue(ctx.Request.Headers["Authorization"]);
                    ctx.Response.StatusCode = (int)status;
                    if (status == HttpStatusCode.Unauthorized)
                    {
                        ctx.Response.AddHeader("WWW-Authenticate", "Basic realm=\"git\"");
                    }
                    ctx.Response.Close();
                }
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
            {
                // Fin de la prueba.
            }
        });
        return listener;
    }

    private sealed class AllowAll : IOutboundDestinationGuard
    {
        private static readonly DestinationVerdict Allowed = new(true, null);

        public Task<DestinationVerdict> CheckAsync(Uri uri, CancellationToken ct) => Task.FromResult(Allowed);
        public Task<DestinationVerdict> CheckHostAsync(string host, CancellationToken ct) => Task.FromResult(Allowed);
        public DestinationVerdict CheckResolvedAddress(IPAddress address, string host) => Allowed;
    }
}
