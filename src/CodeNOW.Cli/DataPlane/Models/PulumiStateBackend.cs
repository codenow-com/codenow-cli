using System.Text.Json.Serialization;

namespace CodeNOW.Cli.DataPlane.Models;

/// <summary>
/// Supported Pulumi state backends.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<PulumiStateBackend>))]
public enum PulumiStateBackend
{
    /// <summary>
    /// State stored on the local state PVC.
    /// </summary>
    Local,
    /// <summary>
    /// State stored in the configured S3 bucket.
    /// </summary>
    S3
}
