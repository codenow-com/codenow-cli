using System.Text.Json;
using CodeNOW.Cli.DataPlane.Models;
using CodeNOW.Cli.DataPlane.Serialization;
using Xunit;

namespace CodeNOW.Cli.Tests.DataPlane.Models;

public class OperatorConfigStateBackendTests
{
    [Theory]
    [InlineData(false, null, PulumiStateBackend.Local)]
    [InlineData(false, "\"S3\"", PulumiStateBackend.Local)]
    [InlineData(true, null, PulumiStateBackend.S3)]
    [InlineData(true, "\"S3\"", PulumiStateBackend.S3)]
    [InlineData(true, "\"Local\"", PulumiStateBackend.Local)]
    public void EffectivePulumiStateBackend_ResolvesFromJson(bool s3Enabled, string? stateBackendJson, PulumiStateBackend expected)
    {
        var stateBackend = stateBackendJson is null ? "" : $", \"StateBackend\": {stateBackendJson}";
        var json = $"{{\"S3\": {{\"Enabled\": {(s3Enabled ? "true" : "false")}}}, \"Pulumi\": {{\"Passphrase\": \"p\"{stateBackend}}}}}";

        var config = JsonSerializer.Deserialize(json, OperatorConfigJsonContext.Default.OperatorConfig)!;

        Assert.Equal(expected, config.EffectivePulumiStateBackend);
    }

    [Fact]
    public void Serialize_WritesStateBackendAsStringAndOmitsWhenNull()
    {
        var config = new OperatorConfig { Pulumi = { StateBackend = PulumiStateBackend.Local } };
        var json = JsonSerializer.Serialize(config, OperatorConfigJsonContext.Default.OperatorConfig);
        Assert.Contains("\"StateBackend\":\"Local\"", json);
        Assert.DoesNotContain("EffectivePulumiStateBackend", json);

        config.Pulumi.StateBackend = null;
        json = JsonSerializer.Serialize(config, OperatorConfigJsonContext.Default.OperatorConfig);
        Assert.DoesNotContain("StateBackend", json);
    }
}
