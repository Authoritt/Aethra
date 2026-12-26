using System.Text.Json;
using Aethra.Api.Bootstrap;
using FluentAssertions;
using Xunit;

namespace Aethra.Api.Tests;

/// <summary>
/// Forma de la respuesta HTTP del deploy nativo: un deploy correcto con avisos tiene que enseñarlos,
/// y sin avisos devuelve una lista vacía (nunca <c>null</c> ni el campo ausente).
/// </summary>
public sealed class NativeDeployEndpointResponseTests
{
    [Fact]
    public void Successful_deploy_with_warnings_exposes_warnings_in_response()
    {
        var json = SerializeResponse(SuccessfulDeploy(["monitor creation failed"]));

        json.GetProperty("instanceId").GetString().Should().Be("ins_1");
        json.GetProperty("hostname").GetString().Should().Be("app.example.test");
        json.GetProperty("healthy").GetBoolean().Should().BeTrue();
        json.GetProperty("services").EnumerateArray().Select(x => x.GetString())
            .Should().Equal("web (registry) -> image:v1");
        json.GetProperty("routes").EnumerateArray().Select(x => x.GetString())
            .Should().Equal("app.example.test -> web");
        json.GetProperty("warnings").EnumerateArray().Select(x => x.GetString())
            .Should().Equal("monitor creation failed");
    }

    [Fact]
    public void Successful_deploy_without_warnings_exposes_empty_warnings_list()
        => AssertEmptyWarnings(SuccessfulDeploy([]));

    private static void AssertEmptyWarnings(NativeDeployResult result)
    {
        var warnings = SerializeResponse(result).GetProperty("warnings");

        warnings.ValueKind.Should().Be(JsonValueKind.Array);
        warnings.GetArrayLength().Should().Be(0);
    }

    private static NativeDeployResult SuccessfulDeploy(IReadOnlyList<string> warnings)
        => new(
            Success: true,
            Error: null,
            Hostname: "app.example.test",
            Healthy: true,
            Services: ["web (registry) -> image:v1"],
            Routes: ["app.example.test -> web"],
            Warnings: warnings);

    private static JsonElement SerializeResponse(NativeDeployResult result)
        => JsonSerializer.SerializeToElement(NativeDeployEndpoints.CreateDeployNativeResponse("ins_1", result));
}
