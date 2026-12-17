using System.Text.Json.Nodes;
using CodeNOW.Cli.DataPlane.Install;

namespace CodeNOW.Cli.Tests.DataPlane.Install;

public class InstallConfigParserTests
{
    internal static string Json(Action<JsonObject>? tweak = null)
    {
        var obj = new JsonObject
        {
            ["controlPlaneUrl"] = "https://cloud.codenow.com",
            ["authorizationToken"] = "token-1",
            ["containerRegistry"] = new JsonObject { ["username"] = "user", ["password"] = "pass" }
        };
        tweak?.Invoke(obj);
        return obj.ToJsonString();
    }

    private static InstallException Rejects(string json)
        => Assert.Throws<InstallException>(() => InstallConfigParser.Parse(json));

    [Fact]
    public void Minimal_configuration_with_registry_credentials_is_accepted_with_defaults()
    {
        var config = InstallConfigParser.Parse(Json());

        Assert.Equal("https://cloud.codenow.com", config.ControlPlaneUrl);
        Assert.Equal("token-1", config.AuthorizationToken);
        Assert.Equal("user", config.ContainerRegistry!.Username);
        Assert.Null(config.ImagePullSecret);
        Assert.Null(config.ContainerRegistryHostname);
        Assert.Equal("cn-data-plane-system", config.NamespaceName);
    }

    [Fact]
    public void Minimal_configuration_with_existing_pull_secret_is_accepted()
    {
        var config = InstallConfigParser.Parse(Json(o =>
        {
            o.Remove("containerRegistry");
            o["imagePullSecret"] = "my-pull-secret";
        }));

        Assert.Equal("my-pull-secret", config.ImagePullSecret);
        Assert.Null(config.ContainerRegistry);
    }

    [Fact]
    public void Editor_schema_reference_is_accepted()
    {
        var config = InstallConfigParser.Parse(Json(o => o["$schema"] = "https://example.com/x.json"));
        Assert.Equal("cn-data-plane-system", config.NamespaceName);
    }

    [Fact]
    public void Supplied_namespace_is_used()
    {
        var config = InstallConfigParser.Parse(Json(o => o["namespaceName"] = "my-ns"));
        Assert.Equal("my-ns", config.NamespaceName);
    }

    [Theory]
    [InlineData("Upper")]
    [InlineData("-lead")]
    [InlineData("trail-")]
    [InlineData("under_score")]
    [InlineData("")]
    [InlineData("a.b")]
    public void Invalid_namespace_is_rejected(string name)
        => Rejects(Json(o => o["namespaceName"] = name));

    [Fact]
    public void Namespace_longer_than_63_characters_is_rejected()
    {
        Assert.Equal(63, InstallConfigParser.Parse(Json(o => o["namespaceName"] = new string('a', 63))).NamespaceName.Length);
        Rejects(Json(o => o["namespaceName"] = new string('a', 64)));
    }

    [Theory]
    [InlineData("http://cloud.codenow.com")]
    [InlineData("HTTP://cloud.codenow.com")]
    [InlineData("ftp://cloud.codenow.com")]
    [InlineData("cloud.codenow.com")]
    [InlineData("/relative/path")]
    [InlineData("https://")]
    [InlineData("https://user@cloud.codenow.com")]
    [InlineData("https://user:pw@cloud.codenow.com")]
    [InlineData("https://cloud.codenow.com?x=1")]
    [InlineData("https://cloud.codenow.com/p?x=1")]
    [InlineData("https://cloud.codenow.com#frag")]
    [InlineData("https://cloud.codenow.com/p#frag")]
    [InlineData("https://cloud .codenow.com")]
    [InlineData("https://cloud.codenow.com:notaport")]
    public void Invalid_control_plane_url_is_rejected(string url)
        => Rejects(Json(o => o["controlPlaneUrl"] = url));

    [Theory]
    [InlineData("https://cloud.codenow.com")]
    [InlineData("https://cloud.codenow.com/")]
    [InlineData("https://cloud.codenow.com:8443/prefix/api")]
    [InlineData("https://127.0.0.1:9000")]
    public void Absolute_https_control_plane_url_is_accepted_and_kept_verbatim(string url)
        => Assert.Equal(url, InstallConfigParser.Parse(Json(o => o["controlPlaneUrl"] = url)).ControlPlaneUrl);

    [Fact]
    public void Error_for_a_rejected_url_does_not_echo_user_information()
    {
        var ex = Rejects(Json(o => o["controlPlaneUrl"] = "https://admin:s3cret@cloud.codenow.com"));
        Assert.DoesNotContain("s3cret", ex.Message);
    }

    [Fact]
    public void Both_authentication_options_are_rejected()
        => Rejects(Json(o => o["imagePullSecret"] = "s"));

    [Fact]
    public void Neither_authentication_option_is_rejected()
        => Rejects(Json(o => o.Remove("containerRegistry")));

    [Theory]
    [InlineData("username")]
    [InlineData("password")]
    public void Partial_registry_credentials_are_rejected(string missing)
        => Rejects(Json(o => ((JsonObject)o["containerRegistry"]!).Remove(missing)));

    [Theory]
    [InlineData("controlPlaneUrl")]
    [InlineData("authorizationToken")]
    public void Missing_required_property_is_rejected(string property)
        => Rejects(Json(o => o.Remove(property)));

    [Theory]
    [InlineData("controlPlaneUrl")]
    [InlineData("authorizationToken")]
    [InlineData("containerRegistryHostname")]
    public void Empty_string_is_rejected(string property)
        => Rejects(Json(o => o[property] = ""));

    [Fact]
    public void Empty_registry_username_or_password_is_rejected()
    {
        Rejects(Json(o => ((JsonObject)o["containerRegistry"]!)["username"] = ""));
        Rejects(Json(o => ((JsonObject)o["containerRegistry"]!)["password"] = ""));
    }

    [Fact]
    public void Empty_pull_secret_name_is_rejected()
        => Rejects(Json(o =>
        {
            o.Remove("containerRegistry");
            o["imagePullSecret"] = "";
        }));

    [Theory]
    [InlineData("Upper")]
    [InlineData("under_score")]
    [InlineData("-x")]
    [InlineData("a..b")]
    public void Invalid_pull_secret_name_is_rejected(string name)
        => Rejects(Json(o =>
        {
            o.Remove("containerRegistry");
            o["imagePullSecret"] = name;
        }));

    [Fact]
    public void Unknown_properties_are_rejected_at_every_level()
    {
        Rejects(Json(o => o["extra"] = 1));
        Rejects(Json(o => ((JsonObject)o["containerRegistry"]!)["extra"] = "x"));
        Rejects(Json(o => o["httpProxy"] = new JsonObject { ["hostname"] = "p", ["port"] = 1, ["extra"] = 1 }));
    }

    [Fact]
    public void Non_string_values_are_rejected()
        => Rejects(Json(o => o["authorizationToken"] = 5));

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("null")]
    public void Malformed_or_non_object_documents_are_rejected(string json)
        => Rejects(json);

    [Theory]
    [InlineData("registry.example")]
    [InlineData("registry.example:5000")]
    [InlineData("REGISTRY.Example:1")]
    [InlineData("localhost")]
    [InlineData("10.0.0.5")]
    [InlineData("10.0.0.5:65535")]
    [InlineData("[::1]")]
    [InlineData("[fd00::1]:5000")]
    [InlineData("[2001:db8::1]:443")]
    public void Valid_registry_address_is_accepted_and_persisted_verbatim(string host)
        => Assert.Equal(host, InstallConfigParser.Parse(Json(o => o["containerRegistryHostname"] = host)).ContainerRegistryHostname);

    [Theory]
    [InlineData("https://registry.example")]
    [InlineData("oci://registry.example")]
    [InlineData("registry.example/path")]
    [InlineData("registry.example/")]
    [InlineData("reg istry.example")]
    [InlineData(" registry.example")]
    [InlineData("user@registry.example")]
    [InlineData("registry.example?x=1")]
    [InlineData("registry.example#f")]
    [InlineData("registry.example:0")]
    [InlineData("registry.example:65536")]
    [InlineData("registry.example:abc")]
    [InlineData("registry.example:")]
    [InlineData("::1")]
    [InlineData("[::1")]
    [InlineData("[::1]5000")]
    [InlineData("[not-ip]")]
    [InlineData("[10.0.0.1]")]
    [InlineData("999.1.1.1")]
    [InlineData("-bad.example")]
    [InlineData("under_score.example")]
    public void Invalid_registry_address_is_rejected(string host)
        => Rejects(Json(o => o["containerRegistryHostname"] = host));

    [Fact]
    public void Proxy_with_hostname_port_and_bypass_list_is_accepted()
    {
        var config = InstallConfigParser.Parse(Json(o => o["httpProxy"] = new JsonObject
        {
            ["hostname"] = "proxy.corp",
            ["port"] = 3128,
            ["noProxyHostnames"] = "localhost,.svc"
        }));

        Assert.Equal("proxy.corp", config.HttpProxy!.Hostname);
        Assert.Equal(3128, config.HttpProxy.Port);
        Assert.Equal("localhost,.svc", config.HttpProxy.NoProxyHostnames);
    }

    [Fact]
    public void Proxy_without_bypass_list_is_accepted()
    {
        var config = InstallConfigParser.Parse(Json(o => o["httpProxy"] = new JsonObject { ["hostname"] = "10.1.1.1", ["port"] = 1 }));
        Assert.Null(config.HttpProxy!.NoProxyHostnames);
    }

    [Theory]
    [InlineData("http://proxy.corp")]
    [InlineData("proxy.corp:3128")]
    [InlineData("proxy corp")]
    [InlineData("proxy.corp/path")]
    [InlineData("")]
    public void Proxy_hostname_with_scheme_port_or_junk_is_rejected(string host)
        => Rejects(Json(o => o["httpProxy"] = new JsonObject { ["hostname"] = host, ["port"] = 3128 }));

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    [InlineData(-1)]
    public void Proxy_port_out_of_range_is_rejected(int port)
        => Rejects(Json(o => o["httpProxy"] = new JsonObject { ["hostname"] = "proxy.corp", ["port"] = port }));

    [Fact]
    public void Proxy_port_must_be_an_integer()
    {
        Rejects(Json(o => o["httpProxy"] = new JsonObject { ["hostname"] = "p", ["port"] = "3128" }));
        Rejects(Json(o => o["httpProxy"] = new JsonObject { ["hostname"] = "p", ["port"] = 80.5 }));
    }

    [Fact]
    public void Proxy_requires_hostname_and_port()
    {
        Rejects(Json(o => o["httpProxy"] = new JsonObject { ["port"] = 80 }));
        Rejects(Json(o => o["httpProxy"] = new JsonObject { ["hostname"] = "p" }));
    }

    [Fact]
    public void Ipv6_proxy_endpoint_is_bracketed()
    {
        var bare = InstallConfigParser.Parse(Json(o => o["httpProxy"] = new JsonObject { ["hostname"] = "fd00::1", ["port"] = 3128 }));
        var bracketed = InstallConfigParser.Parse(Json(o => o["httpProxy"] = new JsonObject { ["hostname"] = "[fd00::1]", ["port"] = 3128 }));

        Assert.Equal("http://[fd00::1]:3128", bare.HttpProxy!.ToUrl());
        Assert.Equal("http://[fd00::1]:3128", bracketed.HttpProxy!.ToUrl());
        Assert.Equal("http://proxy.corp:3128", new HttpProxyConfig("proxy.corp", 3128, null).ToUrl());
    }

    [Fact]
    public void Published_schema_defines_the_specified_contract()
    {
        var schema = JsonNode.Parse(File.ReadAllText(SchemaPath()))!.AsObject();

        Assert.Equal("https://json-schema.org/draft/2020-12/schema", schema["$schema"]!.GetValue<string>());
        Assert.False(schema["additionalProperties"]!.GetValue<bool>());
        Assert.Equal(["controlPlaneUrl", "authorizationToken"], schema["required"]!.AsArray().Select(n => n!.GetValue<string>()));

        var properties = schema["properties"]!.AsObject();
        Assert.Equal(
            ["$schema", "controlPlaneUrl", "authorizationToken", "imagePullSecret", "containerRegistryHostname", "containerRegistry", "httpProxy", "namespaceName"],
            properties.Select(p => p.Key));
        Assert.Equal("^https://[^/?#@]+(/[^?#]*)?$", properties["controlPlaneUrl"]!["pattern"]!.GetValue<string>());
        Assert.Equal("cn-data-plane-system", properties["namespaceName"]!["default"]!.GetValue<string>());
        Assert.Equal(63, properties["namespaceName"]!["maxLength"]!.GetValue<int>());
        Assert.Equal("^[a-z0-9]([-a-z0-9]*[a-z0-9])?$", properties["namespaceName"]!["pattern"]!.GetValue<string>());
        Assert.False(properties["containerRegistry"]!["additionalProperties"]!.GetValue<bool>());
        Assert.False(properties["httpProxy"]!["additionalProperties"]!.GetValue<bool>());
        Assert.Equal(1, properties["httpProxy"]!["properties"]!["port"]!["minimum"]!.GetValue<int>());
        Assert.Equal(65535, properties["httpProxy"]!["properties"]!["port"]!["maximum"]!.GetValue<int>());
        Assert.Equal(2, schema["oneOf"]!.AsArray().Count);
    }

    private static string SchemaPath()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "schemas", "cn-data-plane-install.schema.json");
            if (File.Exists(candidate))
                return candidate;
            directory = directory.Parent;
        }

        throw new FileNotFoundException("schemas/cn-data-plane-install.schema.json not found above the test binary.");
    }
}
