using System.Text.Json.Nodes;
using k8s.Models;

namespace CodeNOW.Cli.DataPlane.Install;

/// <summary>
/// The Controller's packaged Deployer RBAC profile, read from the embedded copy at run time.
/// </summary>
public static class DeployerRbacProfile
{
    internal const string ResourceName = "DataPlane/Manifests/UpdateController/DeployerRbacProfile.json";
    internal const string SourceResourceName = "DataPlane/Manifests/UpdateController/DeployerRbacProfile.source.txt";

    /// <summary>Loads every rule of the embedded profile, <c>resourceNames</c> included.</summary>
    public static IList<V1PolicyRule> LoadRules()
    {
        var root = JsonNode.Parse(ReadResource(ResourceName)) as JsonObject
                   ?? throw new InvalidOperationException("The embedded Deployer RBAC profile is not a JSON object.");
        var rules = root["rules"] as JsonArray
                    ?? throw new InvalidOperationException("The embedded Deployer RBAC profile has no rules array.");

        var result = new List<V1PolicyRule>();
        foreach (var node in rules)
        {
            var rule = node as JsonObject
                       ?? throw new InvalidOperationException("A Deployer RBAC profile rule is not an object.");
            result.Add(new V1PolicyRule
            {
                ApiGroups = Strings(rule, "apiGroups"),
                Resources = Strings(rule, "resources"),
                ResourceNames = Strings(rule, "resourceNames"),
                NonResourceURLs = Strings(rule, "nonResourceURLs"),
                Verbs = Strings(rule, "verbs") ?? []
            });
        }

        return result;
    }

    /// <summary>Text recording the Data Plane version and commit the profile was taken from.</summary>
    public static string ReadSource() => ReadResource(SourceResourceName);

    private static List<string>? Strings(JsonObject rule, string name)
        => rule[name] is JsonArray array ? array.Select(item => item!.GetValue<string>()).ToList() : null;

    private static string ReadResource(string name)
    {
        using var stream = typeof(DeployerRbacProfile).Assembly.GetManifestResourceStream(name)
                           ?? throw new InvalidOperationException($"Embedded resource '{name}' is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
