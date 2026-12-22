using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace CodeNOW.Cli.DataPlane.Install;

/// <summary>
/// The <c>installationRevision</c> of the Controller configuration: SHA-256 over the length-prefixed
/// registry hostname, pull Secret name and resourceVersion, and proxy hostname, port and bypass list.
/// </summary>
public static class InstallationRevision
{
    /// <summary>Computes <c>sha256:&lt;lowercase hex&gt;</c>; an absent proxy value is an empty string.</summary>
    public static string Compute(string registryHostname, string pullSecretName, string pullSecretResourceVersion, HttpProxyConfig? proxy)
    {
        using var buffer = new MemoryStream();
        Encode(buffer, registryHostname);
        Encode(buffer, pullSecretName);
        Encode(buffer, pullSecretResourceVersion);
        Encode(buffer, proxy?.Hostname);
        Encode(buffer, proxy?.Port.ToString(CultureInfo.InvariantCulture));
        Encode(buffer, proxy?.NoProxyHostnames);
        return "sha256:" + Convert.ToHexString(SHA256.HashData(buffer.ToArray())).ToLowerInvariant();
    }

    /// <summary>UInt32 big-endian byte length followed by the UTF-8 bytes.</summary>
    private static void Encode(Stream stream, string? value)
    {
        var bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)bytes.Length);
        stream.Write(length);
        stream.Write(bytes);
    }
}
