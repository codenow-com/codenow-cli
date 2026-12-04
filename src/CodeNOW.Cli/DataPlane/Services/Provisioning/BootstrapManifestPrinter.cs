using System.Text;
using System.Text.Json;
using k8s;
using k8s.Models;

using CodeNOW.Cli.Adapters.Kubernetes;

namespace CodeNOW.Cli.DataPlane.Services.Provisioning;

/// <summary>
/// Serializes Kubernetes resource objects to multi-document YAML output.
/// </summary>
/// <summary>
/// Deployer ClusterRole with one explanatory note per rule (same order as <see cref="V1ClusterRole.Rules"/>).
/// </summary>
public sealed record DeployerClusterRole(V1ClusterRole Role, IReadOnlyList<string> RuleNotes);

public static class BootstrapManifestPrinter
{
    // Verbs that Kubernetes RBAC cannot restrict by resourceNames.
    private static readonly HashSet<string> UnscopableVerbs = new(StringComparer.Ordinal) { "create", "deletecollection" };

    /// <summary>
    /// Serializes a list of Kubernetes objects to a multi-document YAML string separated by "---".
    /// </summary>
    public static string ToYaml(IReadOnlyList<IKubernetesObject<V1ObjectMeta>> resources)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < resources.Count; i++)
        {
            if (i > 0)
                sb.AppendLine("---");

            var json = KubernetesJson.Serialize(resources[i]);
            var yaml = JsonToYaml(json);
            sb.Append(yaml);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Builds a ClusterRole that grants the minimum permissions needed to deploy the given resources.
    /// Rules are derived dynamically from recorded operations and applied objects.
    /// </summary>
    public static V1ClusterRole BuildDeployerClusterRole(
        string name,
        IReadOnlyList<RecordedOperation> operations,
        IReadOnlyList<IKubernetesObject<V1ObjectMeta>> appliedObjects)
        => BuildDeployerClusterRoleWithNotes(name, operations, appliedObjects).Role;

    /// <summary>
    /// Builds the deployer ClusterRole together with a note per rule explaining why bootstrap needs it.
    /// </summary>
    public static DeployerClusterRole BuildDeployerClusterRoleWithNotes(
        string name,
        IReadOnlyList<RecordedOperation> operations,
        IReadOnlyList<IKubernetesObject<V1ObjectMeta>> appliedObjects)
    {
        // Group operations by (apiGroup, resource) → verbs + resourceNames + steps
        var grouped = new Dictionary<(string ApiGroup, string Resource), (HashSet<string> Verbs, HashSet<string> ResourceNames, List<string> Steps)>();

        foreach (var op in operations)
        {
            var key = (op.ApiGroup, op.Resource);
            if (!grouped.TryGetValue(key, out var entry))
            {
                entry = (new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal), new List<string>());
                grouped[key] = entry;
            }

            entry.Verbs.Add(op.Verb);
            if (!string.IsNullOrWhiteSpace(op.ResourceName))
                entry.ResourceNames.Add(op.ResourceName);
            if (!string.IsNullOrWhiteSpace(op.Step) && !entry.Steps.Contains(op.Step))
                entry.Steps.Add(op.Step);
        }

        var rules = new List<V1PolicyRule>();
        var notes = new List<string>();
        void AddRule(V1PolicyRule rule, string note)
        {
            rules.Add(rule);
            notes.Add(note);
        }

        foreach (var ((apiGroup, resource), (verbs, resourceNames, steps)) in grouped
                     .OrderBy(r => r.Key.ApiGroup, StringComparer.Ordinal)
                     .ThenBy(r => r.Key.Resource, StringComparer.Ordinal))
        {
            var sortedVerbs = verbs.OrderBy(v => v, StringComparer.Ordinal).ToList();
            var sortedNames = resourceNames.OrderBy(n => n, StringComparer.Ordinal).ToList();
            var usedBy = UsedByNote(steps);

            if (apiGroup == "rbac.authorization.k8s.io")
            {
                // RBAC needs list/watch (unscoped) + scoped verbs with escalate/bind/delete
                continue; // handled below
            }

            if (resource == "secrets")
            {
                // Secrets: scoped get/patch/update + unscoped create
                // Add well-known managed secrets
                if (!resourceNames.Contains("cn-system-secrets"))
                    sortedNames.Add("cn-system-secrets");
                if (!resourceNames.Contains("cn-tenant-secrets"))
                    sortedNames.Add("cn-tenant-secrets");
                sortedNames.Sort(StringComparer.Ordinal);

                AddRule(new V1PolicyRule
                {
                    ApiGroups = [apiGroup],
                    Resources = [resource],
                    ResourceNames = sortedNames,
                    Verbs = ["get", "patch", "update"]
                }, usedBy);
                AddRule(new V1PolicyRule
                {
                    ApiGroups = [apiGroup],
                    Resources = [resource],
                    Verbs = ["create"]
                }, usedBy + " " + UnscopedCreateNote);
            }
            else if (sortedNames.Count == 0)
            {
                AddRule(new V1PolicyRule
                {
                    ApiGroups = [apiGroup],
                    Resources = [resource],
                    Verbs = sortedVerbs
                }, usedBy);
            }
            else
            {
                // Kubernetes ignores resourceNames for create/deletecollection,
                // so those verbs must go into a separate unscoped rule.
                var scopedVerbs = sortedVerbs.Where(v => !UnscopableVerbs.Contains(v)).ToList();
                var unscopedVerbs = sortedVerbs.Where(UnscopableVerbs.Contains).ToList();
                if (scopedVerbs.Count > 0)
                {
                    AddRule(new V1PolicyRule
                    {
                        ApiGroups = [apiGroup],
                        Resources = [resource],
                        ResourceNames = sortedNames,
                        Verbs = scopedVerbs
                    }, usedBy);
                }
                if (unscopedVerbs.Count > 0)
                {
                    AddRule(new V1PolicyRule
                    {
                        ApiGroups = [apiGroup],
                        Resources = [resource],
                        Verbs = unscopedVerbs
                    }, usedBy + " " + UnscopedCreateNote);
                }
            }
        }

        // Pods (not created by bootstrap but needed for monitoring/exec)
        AddRule(new V1PolicyRule
        {
            ApiGroups = [""],
            Resources = ["pods", "pods/log"],
            Verbs = ["get", "list", "delete", "watch"]
        }, "Following the deployment: read Pulumi Kubernetes Operator and workspace pod status and logs, and restart the workspace pod.");
        AddRule(new V1PolicyRule
        {
            ApiGroups = [""],
            Resources = ["pods/exec"],
            ResourceNames = [DataPlaneConstants.WorkspaceName + "-0"],
            Verbs = ["*"]
        }, "Troubleshooting the deployment: exec into the Pulumi workspace pod only.");

        // RBAC rules
        var rbacEntries = grouped
            .Where(r => r.Key.ApiGroup == "rbac.authorization.k8s.io")
            .ToList();
        if (rbacEntries.Count > 0)
        {
            var allRbacNames = new HashSet<string>(StringComparer.Ordinal);
            var rbacSteps = new List<string>();
            foreach (var (_, (_, names, steps)) in rbacEntries)
            {
                foreach (var n in names)
                    allRbacNames.Add(n);
                foreach (var s in steps)
                    if (!rbacSteps.Contains(s))
                        rbacSteps.Add(s);
            }
            var rbacUsedBy = UsedByNote(rbacSteps);

            AddRule(new V1PolicyRule
            {
                ApiGroups = ["rbac.authorization.k8s.io"],
                Resources = ["clusterroles", "clusterrolebindings", "roles", "rolebindings"],
                Verbs = ["create", "list", "watch"]
            }, rbacUsedBy + " " + UnscopedCreateNote);
            AddRule(new V1PolicyRule
            {
                ApiGroups = ["rbac.authorization.k8s.io"],
                Resources = ["clusterroles", "clusterrolebindings", "roles", "rolebindings"],
                ResourceNames = allRbacNames.OrderBy(n => n, StringComparer.Ordinal).ToList(),
                Verbs = ["get", "patch", "update", "delete", "escalate", "bind"]
            }, rbacUsedBy + " Limited to the roles and bindings bootstrap manages; escalate/bind allow updating and binding them.");
        }

        // Escalation rules: Kubernetes only allows creating a ClusterRole whose permissions the creator holds.
        foreach (var obj in appliedObjects)
        {
            if (obj is V1ClusterRole clusterRole && clusterRole.Rules is not null)
            {
                foreach (var rule in clusterRole.Rules)
                    AddRule(rule,
                        $"Required because bootstrap creates ClusterRole \"{clusterRole.Metadata?.Name}\", which grants this permission. " +
                        "Kubernetes only allows creating a role whose permissions the creator already holds.");
            }
        }

        return new DeployerClusterRole(
            new V1ClusterRole
            {
                ApiVersion = "rbac.authorization.k8s.io/v1",
                Kind = "ClusterRole",
                Metadata = new V1ObjectMeta { Name = name },
                Rules = rules
            },
            notes);
    }

    /// <summary>
    /// Serializes the deployer ClusterRole to YAML with a header and a comment above each rule.
    /// </summary>
    public static string ToYaml(DeployerClusterRole deployerRole)
    {
        var role = deployerRole.Role;
        var sb = new StringBuilder();
        AppendComment(sb, 0, DeployerRoleHeader);

        var roleWithoutRules = new V1ClusterRole
        {
            ApiVersion = role.ApiVersion,
            Kind = role.Kind,
            Metadata = role.Metadata
        };
        sb.Append(JsonToYaml(KubernetesJson.Serialize(roleWithoutRules)));
        sb.AppendLine("rules: ");

        for (var i = 0; i < role.Rules.Count; i++)
        {
            if (i < deployerRole.RuleNotes.Count && !string.IsNullOrWhiteSpace(deployerRole.RuleNotes[i]))
                AppendComment(sb, 2, deployerRole.RuleNotes[i]);

            using var doc = JsonDocument.Parse(KubernetesJson.Serialize(role.Rules[i]));
            sb.Append("  - ");
            WriteElement(sb, doc.RootElement, 4, true);
        }
        return sb.ToString();
    }

    private const string UnscopedCreateNote =
        "Separate rule without resourceNames: Kubernetes RBAC cannot restrict create or deletecollection by resource name.";

    private const string DeployerRoleHeader =
        "Minimum permissions to bootstrap (install or upgrade) the CodeNOW Data Plane.\n" +
        "Generated from the Kubernetes API calls bootstrap makes; each rule notes the bootstrap step that needs it.\n" +
        "\n" +
        "Privilege note: bootstrap creates ClusterRoles for the Data Plane deployer and the Pulumi Kubernetes Operator. " +
        "Kubernetes only allows creating a role whose permissions the creator already holds, " +
        "so the permissions of those roles are repeated at the end of this role and marked as such.";

    private static string UsedByNote(IReadOnlyCollection<string> steps) =>
        steps.Count == 0 ? "Used by bootstrap." : "Used by bootstrap: " + string.Join("; ", steps) + ".";

    private static void AppendComment(StringBuilder sb, int indent, string text, int width = 80)
    {
        var prefix = new string(' ', indent) + "# ";
        foreach (var paragraph in text.Split('\n'))
        {
            var line = new StringBuilder();
            foreach (var word in paragraph.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.Length > 0 && prefix.Length + line.Length + 1 + word.Length > width)
                {
                    sb.Append(prefix).AppendLine(line.ToString());
                    line.Clear();
                }
                if (line.Length > 0)
                    line.Append(' ');
                line.Append(word);
            }
            sb.Append(prefix.TrimEnd()).Append(line.Length > 0 ? " " + line : "").AppendLine();
        }
    }

    private static string JsonToYaml(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var sb = new StringBuilder();
        WriteElement(sb, doc.RootElement, 0, false);
        return sb.ToString();
    }

    private static void WriteElement(StringBuilder sb, JsonElement element, int indent, bool isArrayItem)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var first = true;
                foreach (var prop in element.EnumerateObject())
                {
                    if (isArrayItem && first)
                    {
                        sb.Append($"{prop.Name}: ");
                        first = false;
                        WriteInlineOrBlock(sb, prop.Value, indent + 2);
                    }
                    else
                    {
                        sb.Append(new string(' ', indent));
                        sb.Append($"{prop.Name}: ");
                        first = false;
                        WriteInlineOrBlock(sb, prop.Value, indent + 2);
                    }
                }
                break;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    sb.Append(new string(' ', indent));
                    sb.Append("- ");
                    WriteElement(sb, item, indent + 2, true);
                }
                break;

            case JsonValueKind.String:
                var str = element.GetString() ?? "";
                if (str.Contains(':') || str.Contains('#') || str.Contains('{') || str.Contains('}') ||
                    str.Contains('[') || str.Contains(']') || str.Contains(',') || str.Contains('&') ||
                    str.Contains('*') || str.Contains('?') || str.Contains('|') || str.Contains('-') ||
                    str.Contains('<') || str.Contains('>') || str.Contains('=') || str.Contains('!') ||
                    str.Contains('%') || str.Contains('@') || str.Contains('`') || str.Length == 0 ||
                    str == "true" || str == "false" || str == "null" ||
                    double.TryParse(str, out _))
                    sb.AppendLine($"\"{EscapeYamlString(str)}\"");
                else
                    sb.AppendLine(str);
                break;

            case JsonValueKind.Number:
                sb.AppendLine(element.GetRawText());
                break;

            case JsonValueKind.True:
                sb.AppendLine("true");
                break;

            case JsonValueKind.False:
                sb.AppendLine("false");
                break;

            case JsonValueKind.Null:
                sb.AppendLine("null");
                break;
        }
    }

    private static void WriteInlineOrBlock(StringBuilder sb, JsonElement value, int indent)
    {
        if (value.ValueKind == JsonValueKind.Object || value.ValueKind == JsonValueKind.Array)
        {
            sb.AppendLine();
            WriteElement(sb, value, indent, false);
        }
        else
        {
            WriteElement(sb, value, indent, false);
        }
    }

    private static string EscapeYamlString(string s)
    {
        return s.Replace("\\", "\\\\").Replace("\"", "\\\"");
    }
}
