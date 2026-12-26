using System.Text.Json;
using Aethra.Modules.Cloudflare.Application.Dtos;
using Aethra.Modules.Cloudflare.UseCases.DnsRecords.Commands;
using Aethra.Modules.Cloudflare.UseCases.DnsRecords.Queries;
using Aethra.Modules.Cloudflare.UseCases.Tunnels.Commands;
using Aethra.Modules.Cloudflare.UseCases.Zones.Queries;
using Aethra.Modules.Identity.Infrastructure.Authentication;
using Aethra.Modules.Identity.UseCases.Commands;
using Aethra.Modules.Identity.UseCases.Dtos;
using Aethra.Modules.Identity.UseCases.Queries;
using Aethra.Modules.Mcp.Security;
using Aethra.Modules.Mcp.Tools;
using Aethra.Modules.Notifications.UseCases.Commands;
using Aethra.Modules.Notifications.UseCases.Dtos;
using Aethra.Modules.Notifications.UseCases.Queries;
using Aethra.Modules.Projects.UseCases.EnvVars.Queries;
using Aethra.Modules.Services.UseCases.Backups;
using Aethra.Modules.Services.UseCases.Dtos;
using Aethra.Modules.Vms.UseCases.Dtos;
using Aethra.Modules.Vms.UseCases.Vms.Commands;
using Aethra.Modules.Vms.UseCases.Vms.Queries;
using Aethra.Shared.Contracts.Projects;
using Aethra.Shared.Kernel.Errors;
using Aethra.Shared.Kernel.Results;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Aethra.Api.Tests;

/// <summary>
/// #27 — un setter MCP devuelve lo que quedó guardado, no lo que se le pidió. En cada caso el comando
/// termina bien y la lectura devuelve OTRO valor (recorte o escritura concurrente): si la respuesta
/// repitiera el argumento, el test lo vería.
/// </summary>
public sealed class McpPersistedStateTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly IMediator _mediator = Substitute.For<IMediator>();
    private readonly IMcpCallerContext _caller = Substitute.For<IMcpCallerContext>();

    public McpPersistedStateTests()
    {
        _caller.HasScope(Arg.Any<string>()).Returns(true);
        _caller.AuditSource.Returns("mcp:apikey:k1");
        _caller.Scopes.Returns(new HashSet<string> { "*" });
    }

    [Fact]
    public async Task Update_returns_the_value_a_concurrent_write_left_behind()
    {
        Responde<UpdateVmCommand>(Result.Success());
        Responde<GetVmByIdQuery, VmDto>(Vm("vm_1", name: "from-another-writer"));

        var json = await ActualizarVm("requested-name");

        json.GetProperty("evidence").GetString().Should().Be("persisted_state");
        var data = json.GetProperty("data");
        data.GetProperty("name").GetString().Should().Be("from-another-writer");
        data.GetProperty("state_confirmed").GetBoolean().Should().BeTrue();
        json.GetRawText().Should().NotContain("requested-name");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_unreadable_state_is_reported_as_unconfirmed_without_echoing_the_request(bool throws)
    {
        Responde<UpdateVmCommand>(Result.Success());
        if (throws)
        {
            _mediator.Send(Arg.Any<GetVmByIdQuery>(), Arg.Any<CancellationToken>()).ThrowsAsync(new TimeoutException("db"));
        }
        else
        {
            Responde<GetVmByIdQuery, VmDto>(Error.Failure("db.down", "db"));
        }

        var json = await ActualizarVm("requested-name");

        json.GetProperty("ok").GetBoolean().Should().BeTrue("the write did commit; an error would invite a retry");
        json.GetProperty("evidence").GetString().Should().Be("command_receipt");
        var data = json.GetProperty("data");
        data.GetProperty("vm_id").GetString().Should().Be("vm_1");
        data.GetProperty("state_confirmed").GetBoolean().Should().BeFalse();
        data.GetProperty("readback_error").GetString().Should().Be(throws ? nameof(TimeoutException) : "read_failed");
        json.GetRawText().Should().NotContain("requested-name");
    }

    [Fact]
    public async Task Cancelling_during_the_read_back_is_not_an_unconfirmed_write()
    {
        Responde<UpdateVmCommand>(Result.Success());
        _mediator.Send(Arg.Any<GetVmByIdQuery>(), Arg.Any<CancellationToken>()).ThrowsAsync(new OperationCanceledException());

        var act = () => ActualizarVm("requested-name");

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_rejected_command_is_never_read_back()
    {
        Responde<UpdateVmCommand>(Result.Failure(Error.Validation("vm.invalid", "no")));

        var json = await ActualizarVm("requested-name");

        json.GetProperty("ok").GetBoolean().Should().BeFalse();
        json.TryGetProperty("evidence", out _).Should().BeFalse();
        await _mediator.DidNotReceive().Send(Arg.Any<GetVmByIdQuery>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Backup_policy_returns_the_clamped_retention()
    {
        Responde<SetBackupPolicyCommand>(Result.Success());
        Responde<GetBackupPolicyQuery, BackupPolicyDto?>(new BackupPolicyDto("0 3 * * *", 30, "local"));

        var json = Json(await new BackupsTools(_mediator, _caller)
            .SetBackupPolicyAsync("svc_1", "0 3 * * *", 9999, "local", CancellationToken.None));

        json.GetProperty("data").GetProperty("retention").GetInt32().Should().Be(30);
        json.GetProperty("data").GetProperty("policy_active").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Backup_policy_is_active_only_if_one_is_stored()
    {
        Responde<SetBackupPolicyCommand>(Result.Success());
        Responde<GetBackupPolicyQuery, BackupPolicyDto?>(Result<BackupPolicyDto?>.Success(null));

        var json = Json(await new BackupsTools(_mediator, _caller)
            .SetBackupPolicyAsync("svc_1", "0 3 * * *", 7, "local", CancellationToken.None));

        json.GetProperty("data").GetProperty("policy_active").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Env_vars_report_what_is_stored_and_flag_differences_without_leaking_values()
    {
        Responde<ListEnvVarsQuery, IReadOnlyList<EnvVarDto>>(Result.Success<IReadOnlyList<EnvVarDto>>(
        [
            Var("SAME", "secret-same"),
            Var("CHANGED", "secret-concurrent"),
            Var("UNRELATED", "secret-unrelated"),
        ]));

        var json = Json(await new EnvVarsTools(Substitute.For<IEnvVarWriter>(), _mediator, _caller).SetEnvVarsAsync(
            "instance", "ins_1",
            [
                new(" SAME ", "secret-same", false, true),
                new("CHANGED", "secret-requested", false, true),
                new("MISSING", "secret-missing", false, true),
            ],
            CancellationToken.None));

        json.GetProperty("evidence").GetString().Should().Be("persisted_state");
        var data = json.GetProperty("data");
        data.GetProperty("count").GetInt32().Should().Be(2);
        Textos(data.GetProperty("mismatched_keys")).Should().Equal("CHANGED", "MISSING");
        json.GetRawText().Should().NotContain("secret-").And.NotContain("UNRELATED");
    }

    [Fact]
    public async Task Patching_a_channel_returns_the_fields_the_caller_did_not_send()
    {
        Responde<PatchChannelCommand>(Result.Success());
        Responde<ListChannelsQuery, IReadOnlyList<NotificationChannelDto>>(Result.Success<IReadOnlyList<NotificationChannelDto>>(
            [new("nch_1", "ops", "Slack", true, ["deployment.failed"], null, Now, Now, null)]));

        var json = Json(await new NotificationsTools(_mediator, _caller)
            .UpdateChannelAsync("nch_1", isActive: null, config: null, eventFilters: null, CancellationToken.None));

        json.GetProperty("data").GetProperty("is_active").GetBoolean().Should().BeTrue();
        Textos(json.GetProperty("data").GetProperty("event_filters")).Should().Equal("deployment.failed");
    }

    [Fact]
    public async Task Revoking_a_user_that_is_still_active_says_so()
    {
        Responde<DeactivateUserCommand>(Result.Success());
        Responde<ListUsersQuery, IReadOnlyList<UserSummaryDto>>(Result.Success<IReadOnlyList<UserSummaryDto>>(
            [new("usr_1", "u@example.com", null, [], true, null, Now, Now)]));

        var json = Json(await Identidad().RevokeUserAsync("usr_1", dryRun: false, CancellationToken.None));

        json.GetProperty("data").GetProperty("is_active").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task An_object_missing_from_the_listing_is_unconfirmed()
    {
        Responde<DeactivateUserCommand>(Result.Success());
        Responde<ListUsersQuery, IReadOnlyList<UserSummaryDto>>(Result.Success<IReadOnlyList<UserSummaryDto>>([]));

        var json = Json(await Identidad().RevokeUserAsync("usr_1", dryRun: false, CancellationToken.None));

        json.GetProperty("data").GetProperty("state_confirmed").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task A_delete_is_a_receipt_not_verified_state()
    {
        Responde<DeleteVmCommand>(Result.Success());

        var json = Json(await Admin().DeleteVmAsync("vm_1", false, false, CancellationToken.None));

        json.GetProperty("evidence").GetString().Should().Be("command_receipt");
        json.GetProperty("data").GetProperty("deleted").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Ensuring_a_tunnel_hostname_does_not_claim_the_ingress_rule_exists()
    {
        // El comando también devuelve éxito, sin escribir nada, cuando no hay túnel gestionado.
        Responde<EnsureTunnelHostnameCommand>(Result.Success());
        Responde<ListZonesQuery, IReadOnlyList<CloudflareZoneDto>>(Result.Success<IReadOnlyList<CloudflareZoneDto>>(
            [new("zon_1", "ext", "example.com", "active", "acc", 0, Now, Now, null)]));
        Responde<ListDnsRecordsQuery, IReadOnlyList<DnsRecordDto>>(Result.Success<IReadOnlyList<DnsRecordDto>>([]));
        Responde<CreateDnsRecordCommand, DnsRecordDto>(Result<DnsRecordDto>.Success(null!));
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["NativeDeploy:TunnelCname"] = "t.cfargotunnel.com" })
            .Build();

        var json = Json(await new CloudflareTools(_mediator, _caller, configuration)
            .EnsureTunnelHostnameAsync("app.example.com", null, null, null, CancellationToken.None));

        json.GetProperty("evidence").GetString().Should().Be("command_receipt");
        json.GetProperty("data").GetProperty("ingress").GetString().Should().Be("accepted");
        json.GetProperty("next_actions")[0].GetProperty("Tool").GetString().Should().Be("aethra_get_tunnel");
    }

    private AdminCrudTools Admin() => new(_mediator, _caller, Substitute.For<ICurrentPrincipalAccessor>());

    private IdentityTools Identidad() => new(_mediator, _caller, Substitute.For<ICurrentPrincipalAccessor>());

    private async Task<JsonElement> ActualizarVm(string name)
        => Json(await Admin().UpdateVmAsync("vm_1", name, null, null, null, CancellationToken.None));

    private void Responde<TCommand>(Result result)
        where TCommand : IRequest<Result>
        => _mediator.Send(Arg.Any<TCommand>(), Arg.Any<CancellationToken>()).Returns(result);

    private void Responde<TRequest, TValue>(Result<TValue> result)
        where TRequest : IRequest<Result<TValue>>
        => _mediator.Send(Arg.Any<TRequest>(), Arg.Any<CancellationToken>()).Returns(result);

    private static JsonElement Json(object respuesta) => JsonSerializer.SerializeToElement(respuesta);

    private static List<string?> Textos(JsonElement lista) => lista.EnumerateArray().Select(e => e.GetString()).ToList();

    private static VmDto Vm(string id, string name)
        => new(id, "vm-1", name, null, null, null, "Online", Now, Now, null, null, null, null, null, null, null, null);

    private static EnvVarDto Var(string key, string value)
        => new(key, value, IsBuildTime: false, IsRuntime: true, IsLiteral: false, IsMultiline: false,
            Source: "mcp:apikey:k1", ScopeType: "Instance", ScopeId: "ins_1", CreatedAt: Now, UpdatedAt: Now);
}
