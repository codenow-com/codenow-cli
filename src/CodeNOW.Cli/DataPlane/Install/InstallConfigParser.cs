using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeNOW.Cli.DataPlane.Install;

/// <summary>
/// Parses and validates the installation configuration against the published
/// <c>cn-data-plane-install.schema.json</c>. Error messages never contain input values.
/// </summary>
public static class InstallConfigParser
{
    private static readonly string[] RootProperties =
    [
        "$schema", "controlPlaneUrl", "authorizationToken", "imagePullSecret",
        "containerRegistryHostname", "containerRegistry", "httpProxy", "namespaceName"
    ];

    /// <summary>Reads and validates a configuration file.</summary>
    public static InstallConfig ParseFile(string path)
    {
        string json;
        try
        {
            json = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InstallException($"Cannot read the configuration file '{path}'.");
        }

        return Parse(json);
    }

    /// <summary>Validates configuration JSON text.</summary>
    public static InstallConfig Parse(string json)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            throw new InstallException("The configuration is not valid JSON.");
        }

        if (root is not JsonObject obj)
            throw new InstallException("The configuration must be a JSON object.");

        RejectUnknown(obj, RootProperties, "the configuration");

        if (obj.ContainsKey("$schema"))
            RequireString(obj, "$schema");

        var url = RequireString(obj, "controlPlaneUrl", required: true)!;
        ValidateControlPlaneUrl(url);

        var token = RequireString(obj, "authorizationToken", required: true)!;

        var hasSecret = obj.ContainsKey("imagePullSecret");
        var hasRegistry = obj.ContainsKey("containerRegistry");
        if (hasSecret == hasRegistry)
        {
            throw new InstallException(hasSecret
                ? "Specify exactly one of imagePullSecret or containerRegistry, not both."
                : "Specify exactly one of imagePullSecret or containerRegistry.");
        }

        string? pullSecret = null;
        RegistryCredentials? credentials = null;
        if (hasSecret)
        {
            pullSecret = RequireString(obj, "imagePullSecret", required: true)!;
            if (!IsDnsSubdomain(pullSecret))
                throw new InstallException("imagePullSecret is not a valid Kubernetes Secret name.");
        }
        else
        {
            credentials = ParseCredentials(obj["containerRegistry"]);
        }

        string? hostname = null;
        if (obj.ContainsKey("containerRegistryHostname"))
        {
            hostname = RequireString(obj, "containerRegistryHostname", required: true)!;
            if (!IsValidRegistryAddress(hostname))
            {
                throw new InstallException(
                    "containerRegistryHostname must be a DNS name, IPv4 address or bracketed IPv6 address " +
                    "with an optional port 1-65535, without scheme, path, whitespace, user information, query or fragment.");
            }
        }

        HttpProxyConfig? proxy = null;
        if (obj.ContainsKey("httpProxy"))
            proxy = ParseProxy(obj["httpProxy"]);

        var ns = InstallConstants.DefaultNamespace;
        if (obj.ContainsKey("namespaceName"))
        {
            ns = RequireString(obj, "namespaceName", required: true)!;
            if (!IsDnsLabel(ns))
                throw new InstallException("namespaceName must be a lowercase DNS label of at most 63 characters.");
        }

        return new InstallConfig(url, token, pullSecret, credentials, hostname, proxy, ns);
    }

    /// <summary>Checks the Control Plane URL: absolute HTTPS, no user information, query or fragment.</summary>
    public static void ValidateControlPlaneUrl(string url)
    {
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            throw new InstallException("controlPlaneUrl must use https; http is not accepted by the Installer.");

        const string invalid =
            "controlPlaneUrl must be an absolute https:// URL without user information, query or fragment.";

        if (!url.StartsWith("https://", StringComparison.Ordinal) || url.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            throw new InstallException(invalid);

        var rest = url["https://".Length..];
        var authorityEnd = rest.IndexOfAny(['/', '?', '#']);
        var authority = authorityEnd < 0 ? rest : rest[..authorityEnd];
        var tail = authorityEnd < 0 ? string.Empty : rest[authorityEnd..];

        if (authority.Length == 0 || authority.Contains('@') ||
            (tail.Length > 0 && tail[0] != '/') || tail.Contains('?') || tail.Contains('#'))
        {
            throw new InstallException(invalid);
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new InstallException(invalid);
        }
    }

    /// <summary>Lowercase DNS label of 1-63 characters (namespace names).</summary>
    public static bool IsDnsLabel(string value)
        => value.Length is >= 1 and <= 63 && IsLabelChars(value, allowUpper: false);

    /// <summary>Lowercase DNS subdomain of at most 253 characters (Secret names).</summary>
    public static bool IsDnsSubdomain(string value)
    {
        if (value.Length is < 1 or > 253)
            return false;
        return value.Split('.').All(label => label.Length is >= 1 and <= 63 && IsLabelChars(label, allowUpper: false));
    }

    /// <summary>DNS, IPv4 or bracketed IPv6 registry address with an optional port 1-65535.</summary>
    public static bool IsValidRegistryAddress(string value)
    {
        if (value.Length == 0 || value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            return false;

        string host;
        string? port = null;
        if (value[0] == '[')
        {
            var close = value.IndexOf(']');
            if (close < 0)
                return false;
            var inner = value[1..close];
            if (!IPAddress.TryParse(inner, out var ip) || ip.AddressFamily != AddressFamily.InterNetworkV6)
                return false;
            var rest = value[(close + 1)..];
            if (rest.Length > 0)
            {
                if (rest[0] != ':')
                    return false;
                port = rest[1..];
            }

            return port is null || IsPort(port);
        }

        var colon = value.IndexOf(':');
        if (colon >= 0)
        {
            if (value.IndexOf(':', colon + 1) >= 0)
                return false;
            host = value[..colon];
            port = value[(colon + 1)..];
            if (!IsPort(port))
                return false;
        }
        else
        {
            host = value;
        }

        return IsDnsOrIPv4Host(host);
    }

    private static bool IsDnsOrIPv4Host(string host)
    {
        if (host.Length is < 1 or > 253)
            return false;

        var labels = host.Split('.');
        if (labels.All(l => l.Length > 0 && l.All(char.IsAsciiDigit)) && labels.Length == 4)
            return labels.All(l => l.Length <= 3 && int.Parse(l) <= 255);

        return labels.All(label => label.Length is >= 1 and <= 63 && IsLabelChars(label, allowUpper: true));
    }

    private static bool IsLabelChars(string label, bool allowUpper)
    {
        if (!IsAlnum(label[0], allowUpper) || !IsAlnum(label[^1], allowUpper))
            return false;
        return label.All(c => IsAlnum(c, allowUpper) || c == '-');
    }

    private static bool IsAlnum(char c, bool allowUpper)
        => char.IsAsciiDigit(c) || (c is >= 'a' and <= 'z') || (allowUpper && c is >= 'A' and <= 'Z');

    private static bool IsPort(string text)
        => text.Length is >= 1 and <= 5 && text.All(char.IsAsciiDigit) && int.Parse(text) is >= 1 and <= 65535;

    private static RegistryCredentials ParseCredentials(JsonNode? node)
    {
        if (node is not JsonObject registry)
            throw new InstallException("containerRegistry must be an object with username and password.");

        RejectUnknown(registry, ["username", "password"], "containerRegistry");
        var username = RequireString(registry, "username", required: true, scope: "containerRegistry")!;
        var password = RequireString(registry, "password", required: true, scope: "containerRegistry")!;
        return new RegistryCredentials(username, password);
    }

    private static HttpProxyConfig ParseProxy(JsonNode? node)
    {
        if (node is not JsonObject proxy)
            throw new InstallException("httpProxy must be an object with hostname and port.");

        RejectUnknown(proxy, ["hostname", "port", "noProxyHostnames"], "httpProxy");
        var hostname = RequireString(proxy, "hostname", required: true, scope: "httpProxy")!;
        if (!IsValidProxyHost(hostname))
        {
            throw new InstallException(
                "httpProxy.hostname must be a DNS name or IP address without scheme or port.");
        }

        if (!proxy.ContainsKey("port"))
            throw new InstallException("httpProxy.port is required.");
        if (proxy["port"] is not JsonValue portValue || !portValue.TryGetValue<int>(out var port) || port is < 1 or > 65535)
            throw new InstallException("httpProxy.port must be an integer between 1 and 65535.");

        string? noProxy = null;
        if (proxy.ContainsKey("noProxyHostnames"))
        {
            noProxy = RequireString(proxy, "noProxyHostnames", required: false, scope: "httpProxy", allowEmpty: true);
            if (noProxy is not null && noProxy.Any(char.IsControl))
                throw new InstallException("httpProxy.noProxyHostnames must not contain control characters.");
        }

        return new HttpProxyConfig(hostname, port, noProxy);
    }

    private static bool IsValidProxyHost(string host)
    {
        if (host.Length == 0 || host.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            return false;

        var candidate = host;
        if (host[0] == '[')
        {
            if (host[^1] != ']')
                return false;
            candidate = host[1..^1];
            return IPAddress.TryParse(candidate, out var bracketed) && bracketed.AddressFamily == AddressFamily.InterNetworkV6;
        }

        if (host.Contains(':'))
            return IPAddress.TryParse(host, out var v6) && v6.AddressFamily == AddressFamily.InterNetworkV6;

        return IsDnsOrIPv4Host(host);
    }

    private static void RejectUnknown(JsonObject obj, string[] allowed, string scope)
    {
        foreach (var property in obj)
        {
            if (!allowed.Contains(property.Key, StringComparer.Ordinal))
                throw new InstallException($"Unknown property '{property.Key}' in {scope}.");
        }
    }

    private static string? RequireString(
        JsonObject obj,
        string name,
        bool required = false,
        string? scope = null,
        bool allowEmpty = false)
    {
        var label = scope is null ? name : $"{scope}.{name}";
        if (!obj.ContainsKey(name))
        {
            if (required)
                throw new InstallException($"{label} is required.");
            return null;
        }

        if (obj[name] is not JsonValue value || !value.TryGetValue<string>(out var text))
            throw new InstallException($"{label} must be a string.");

        if (text.Length == 0 && !allowEmpty)
            throw new InstallException($"{label} must not be empty.");

        return text;
    }
}
