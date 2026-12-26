using Aethra.Modules.Deployments.Rollout;
using Aethra.Shared.Contracts.Containers;
using FluentAssertions;
using Xunit;

namespace Aethra.Modules.Deployments.Tests;

/// <summary><c>gh#51</c> — qué healthcheck se ejecuta, en qué contenedor y cuánto se espera.</summary>
public sealed class ReadinessRulesTests
{
    private static readonly TimeSpan Minimum = TimeSpan.FromSeconds(30);

    private static HealthcheckSpec Check(params string[] test) => new(test, 10, 3, 5, 20);

    [Fact]
    public void The_only_service_gets_the_instance_healthcheck_even_without_a_primary_port()
    {
        var assignment = ReadinessRules.Assign(Check("CMD", "true"), null, [new("web", 8080)]);

        assignment.For("web").Should().NotBeNull();
        assignment.Warning.Should().BeNull();
    }

    [Fact]
    public void With_several_services_only_the_one_on_the_primary_port_gets_it()
    {
        var assignment = ReadinessRules.Assign(
            Check("CMD", "true"), 8080, [new("worker", 9000), new("web", 8080)]);

        assignment.For("web").Should().NotBeNull();
        assignment.For("worker").Should().BeNull();
        assignment.Warning.Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1234)]
    [InlineData(80)]
    public void A_healthcheck_that_cannot_be_assigned_is_reported_and_not_silently_dropped(int? primaryPort)
    {
        var assignment = ReadinessRules.Assign(
            Check("CMD", "true"), primaryPort, [new("a", 80), new("b", 80), new("c", 9000)]);

        assignment.Healthcheck.Should().BeNull();
        assignment.Warning.Should().Contain("NO se aplica");
    }

    [Fact]
    public void Without_a_configured_healthcheck_there_is_nothing_to_assign_nor_to_warn_about()
        => ReadinessRules.Assign(null, null, [new("a", 80), new("b", 80)])
            .Should().Be(new ReadinessAssignment(null, null, null));

    [Theory]
    [InlineData("CMD~curl~-f~http://x", "CMD~curl~-f~http://x")]
    [InlineData("CMD-SHELL~curl -f http://x || exit 1", "CMD-SHELL~curl -f http://x || exit 1")]
    // En CMD-SHELL el runtime solo interpreta el primer argumento: "curl" a secas siempre fallaría.
    [InlineData("CMD-SHELL~curl~-f~http://x", "CMD-SHELL~curl -f http://x")]
    // Sin prefijo Docker no ejecuta nada y el contenedor se queda en "health: starting".
    [InlineData("curl -f http://x", "CMD-SHELL~curl -f http://x")]
    [InlineData("curl~-f~http://x", "CMD~curl~-f~http://x")]
    [InlineData("NONE", "NONE")]
    public void The_command_is_normalized_to_what_the_runtime_executes(string stored, string expected)
        => ReadinessRules.Normalize(Check(stored.Split('~')))!.Test.Should().Equal(expected.Split('~'));

    [Fact]
    public void The_window_covers_the_time_the_runtime_needs_to_reach_a_verdict()
    {
        // gracia 20 + 3 × (10 + 5) + 10 de margen.
        ReadinessRules.WindowFor([Check("CMD", "true")], Minimum)
            .Limit.Should().Be(TimeSpan.FromSeconds(75));
        ReadinessRules.WindowFor([new HealthcheckSpec(["CMD", "true"], 1, 1, 1, null)], Minimum)
            .Limit.Should().Be(Minimum);
    }

    [Fact]
    public void The_window_is_bounded_whatever_the_configuration_says()
        => ReadinessRules.WindowFor(
                [new HealthcheckSpec(["CMD", "true"], int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue)], Minimum)
            .Limit.Should().Be(ReadinessRules.MaximumWait);

    [Theory]
    [InlineData("CMD~sh~-c~test \"a b\" = \"a b\"")]
    public void The_exec_form_keeps_its_argument_boundaries_in_the_cli(string stored)
    {
        var argv = stored.Split('~');
        var cli = Check(argv).ToCliHealthCommand();

        System.Text.Json.JsonSerializer.Deserialize<string[]>(cli).Should().Equal(argv.Skip(1));
        Check("CMD-SHELL", "curl -f http://x || exit 1").ToCliHealthCommand().Should().Be("curl -f http://x || exit 1");
        Check("NONE").ToCliHealthCommand().Should().Be("none");
    }

    [Fact]
    public async Task The_gate_waits_past_the_minimum_while_the_check_has_no_verdict()
    {
        var (verdict, waited) = await WaitAsync(t => t < 60 ? "Up 1 second (health: starting)" : "Up 1 minute (healthy)");

        verdict.AllHealthy.Should().BeTrue();
        waited.Should().Be(60);
    }

    [Theory]
    // Con veredicto en contra no se agota la ventana larga: basta el mínimo.
    [InlineData("Up 1 minute (unhealthy)", 30)]
    [InlineData("Restarting (1) 2 seconds ago", 30)]
    // Sin veredicto nunca: se agota el tope y se rechaza.
    [InlineData("Up 1 minute (health: starting)", 76)]
    public async Task The_gate_rejects_an_Up_container_that_never_passes_its_check(string status, int expectedWait)
    {
        var (verdict, waited) = await WaitAsync(_ => status);

        verdict.AllHealthy.Should().BeFalse();
        verdict.Blockers.Should().ContainSingle().Which.Should().Contain(status);
        waited.Should().Be(expectedWait);
    }

    private static async Task<(RolloutHealthVerdict Verdict, double WaitedSeconds)> WaitAsync(Func<double, string> statusAt)
    {
        var elapsed = TimeSpan.Zero;
        var verdict = await ReadinessGate.WaitAsync(
            ["web"],
            ReadinessRules.WindowFor([Check("CMD", "true")], Minimum),
            TimeSpan.FromSeconds(2),
            _ => Task.FromResult<IReadOnlyList<ContainerInfo>>(
                [new ContainerInfo("id", "web", "img", statusAt(elapsed.TotalSeconds), [])]),
            (d, _) => { elapsed += d; return Task.CompletedTask; },
            CancellationToken.None);
        return (verdict, elapsed.TotalSeconds);
    }
}
