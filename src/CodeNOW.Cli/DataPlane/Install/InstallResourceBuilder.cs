using System.Text;
using System.Text.Json.Nodes;
using k8s.Models;
using static CodeNOW.Cli.DataPlane.Install.InstallConstants;

namespace CodeNOW.Cli.DataPlane.Install;

/// <summary>
/// Builds the Kubernetes objects of one installation. Pure: no cluster access.
/// </summary>
public sealed class InstallResourceBuilder(string namespaceName, string clusterInstanceId)
{
    private const string Rbac = "rbac.authorization.k8s.io";

    /// <summary>Labels of Controller objects (CronJob, ServiceAccount, RBAC, configuration).</summary>
    public Dictionary<string, string> ControllerLabels() => new()
    {
        [ManagedByLabel] = ManagedByValue,
        [PartOfLabel] = PartOfValue,
        [InstanceLabel] = clusterInstanceId,
        [NameLabel] = ControllerName,
        [ComponentLabel] = ControllerComponent
    };

    /// <summary>Labels of shared installation objects: identity, authorization, Installer-created pull Secret.</summary>
    public Dictionary<string, string> SharedLabels() => new()
    {
        [ManagedByLabel] = ManagedByValue,
        [PartOfLabel] = PartOfValue,
        [InstanceLabel] = clusterInstanceId,
        [NameLabel] = SharedName
    };

    /// <summary>Labels of CronJob Job-template and Pod-template metadata.</summary>
    public Dictionary<string, string> TemplateLabels() => new()
    {
        [PartOfLabel] = PartOfValue,
        [InstanceLabel] = clusterInstanceId,
        [NameLabel] = ControllerName,
        [ComponentLabel] = ControllerComponent
    };

    public V1Namespace Namespace() => new()
    {
        ApiVersion = "v1",
        Kind = "Namespace",
        Metadata = new V1ObjectMeta { Name = namespaceName }
    };

    public V1ConfigMap Identity() => new()
    {
        ApiVersion = "v1",
        Kind = "ConfigMap",
        Metadata = Meta(IdentityConfigMapName, SharedLabels()),
        Data = new Dictionary<string, string> { [IdentityKey] = clusterInstanceId }
    };

    public V1ConfigMap ControllerConfig(InstallConfig config, string effectiveRegistryHostname, string installationRevision)
    {
        var json = new JsonObject
        {
            ["controlPlaneUrl"] = config.ControlPlaneUrl,
            ["imagePullSecret"] = config.EffectivePullSecretName,
            ["containerRegistryHostname"] = effectiveRegistryHostname,
            ["installationRevision"] = installationRevision
        };
        if (config.HttpProxy is { } proxy)
        {
            var proxyJson = new JsonObject { ["hostname"] = proxy.Hostname, ["port"] = proxy.Port };
            if (proxy.NoProxyHostnames is not null)
                proxyJson["noProxyHostnames"] = proxy.NoProxyHostnames;
            json["httpProxy"] = proxyJson;
        }

        return new V1ConfigMap
        {
            ApiVersion = "v1",
            Kind = "ConfigMap",
            Metadata = Meta(ConfigConfigMapName, ControllerLabels()),
            Data = new Dictionary<string, string> { [ConfigKey] = json.ToJsonString(new() { WriteIndented = true }) }
        };
    }

    public V1Secret Authorization(string token) => new()
    {
        ApiVersion = "v1",
        Kind = "Secret",
        Metadata = Meta(AuthorizationSecretName, SharedLabels()),
        Type = "Opaque",
        Data = new Dictionary<string, byte[]> { [TokenKey] = Encoding.UTF8.GetBytes(token) }
    };

    public V1Secret InstallerPullSecret(RegistryCredentials credentials, string registryHostname)
    {
        var auth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{credentials.Username}:{credentials.Password}"));
        var json = new JsonObject
        {
            ["auths"] = new JsonObject
            {
                [registryHostname] = new JsonObject
                {
                    ["username"] = credentials.Username,
                    ["password"] = credentials.Password,
                    ["auth"] = auth
                }
            }
        };

        return new V1Secret
        {
            ApiVersion = "v1",
            Kind = "Secret",
            Metadata = Meta(InstallerPullSecretName, SharedLabels()),
            Type = DockerConfigSecretType,
            Data = new Dictionary<string, byte[]> { [DockerConfigKey] = Encoding.UTF8.GetBytes(json.ToJsonString()) }
        };
    }

    public V1ServiceAccount ServiceAccount() => new()
    {
        ApiVersion = "v1",
        Kind = "ServiceAccount",
        Metadata = Meta(ControllerName, ControllerLabels())
    };

    /// <summary>Namespaced operational rules of the Controller access matrix.</summary>
    public V1Role Role() => new()
    {
        ApiVersion = $"{Rbac}/v1",
        Kind = "Role",
        Metadata = Meta(ControllerName, ControllerLabels()),
        Rules = RoleRules()
    };

    /// <summary>Cluster-scoped Deployer RBAC provisioning rules plus every rule of the Deployer profile.</summary>
    public V1ClusterRole ClusterRole() => new()
    {
        ApiVersion = $"{Rbac}/v1",
        Kind = "ClusterRole",
        Metadata = new V1ObjectMeta { Name = ControllerName, Labels = ControllerLabels() },
        Rules = ClusterRoleRules()
    };

    public V1RoleBinding RoleBinding() => new()
    {
        ApiVersion = $"{Rbac}/v1",
        Kind = "RoleBinding",
        Metadata = Meta(ControllerName, ControllerLabels()),
        RoleRef = new V1RoleRef { ApiGroup = Rbac, Kind = "Role", Name = ControllerName },
        Subjects = [ControllerSubject()]
    };

    public V1ClusterRoleBinding ClusterRoleBinding() => new()
    {
        ApiVersion = $"{Rbac}/v1",
        Kind = "ClusterRoleBinding",
        Metadata = new V1ObjectMeta { Name = ControllerName, Labels = ControllerLabels() },
        RoleRef = new V1RoleRef { ApiGroup = Rbac, Kind = "ClusterRole", Name = ControllerName },
        Subjects = [ControllerSubject()]
    };

    /// <summary>A body that merge-patches only the labels of an existing RoleBinding.</summary>
    public V1RoleBinding RoleBindingLabelsPatch() => new()
    {
        ApiVersion = $"{Rbac}/v1",
        Kind = "RoleBinding",
        Metadata = Meta(ControllerName, ControllerLabels())
    };

    /// <summary>A body that merge-patches only the labels of an existing ClusterRoleBinding.</summary>
    public V1ClusterRoleBinding ClusterRoleBindingLabelsPatch() => new()
    {
        ApiVersion = $"{Rbac}/v1",
        Kind = "ClusterRoleBinding",
        Metadata = new V1ObjectMeta { Name = ControllerName, Labels = ControllerLabels() }
    };

    /// <summary>A body that merge-patches only the labels of an existing ServiceAccount.</summary>
    public V1ServiceAccount ServiceAccountLabelsPatch() => ServiceAccount();

    /// <summary>The Controller CronJob; <paramref name="image"/> is the full image reference.</summary>
    public V1CronJob CronJob(InstallConfig config, string image)
    {
        var env = new List<V1EnvVar>();
        if (config.HttpProxy is { } proxy)
        {
            var url = proxy.ToUrl();
            env.Add(new V1EnvVar { Name = "HTTP_PROXY", Value = url });
            env.Add(new V1EnvVar { Name = "HTTPS_PROXY", Value = url });
            env.Add(new V1EnvVar { Name = "NO_PROXY", Value = proxy.NoProxyHostnames ?? string.Empty });
        }

        return new V1CronJob
        {
            ApiVersion = "batch/v1",
            Kind = "CronJob",
            Metadata = Meta(ControllerName, ControllerLabels()),
            Spec = new V1CronJobSpec
            {
                Schedule = Schedule,
                ConcurrencyPolicy = "Forbid",
                SuccessfulJobsHistoryLimit = 1,
                FailedJobsHistoryLimit = 3,
                JobTemplate = new V1JobTemplateSpec
                {
                    Metadata = new V1ObjectMeta { Labels = TemplateLabels() },
                    Spec = new V1JobSpec
                    {
                        BackoffLimit = 0,
                        ActiveDeadlineSeconds = ActiveDeadlineSeconds,
                        Template = new V1PodTemplateSpec
                        {
                            Metadata = new V1ObjectMeta { Labels = TemplateLabels() },
                            Spec = new V1PodSpec
                            {
                                RestartPolicy = "Never",
                                ServiceAccountName = ControllerName,
                                TerminationGracePeriodSeconds = TerminationGracePeriodSeconds,
                                ImagePullSecrets = [new V1LocalObjectReference { Name = config.EffectivePullSecretName }],
                                SecurityContext = new V1PodSecurityContext
                                {
                                    RunAsUser = RunAsId,
                                    RunAsGroup = RunAsId,
                                    FsGroup = RunAsId,
                                    RunAsNonRoot = true,
                                    SeccompProfile = new V1SeccompProfile { Type = "RuntimeDefault" }
                                },
                                Containers =
                                [
                                    new V1Container
                                    {
                                        Name = ControllerContainerName,
                                        Image = image,
                                        ImagePullPolicy = "Always",
                                        Env = env.Count == 0 ? null : env,
                                        SecurityContext = new V1SecurityContext
                                        {
                                            AllowPrivilegeEscalation = false,
                                            RunAsNonRoot = true,
                                            Capabilities = new V1Capabilities { Drop = ["ALL"] },
                                            SeccompProfile = new V1SeccompProfile { Type = "RuntimeDefault" }
                                        },
                                        Resources = new V1ResourceRequirements
                                        {
                                            Requests = new Dictionary<string, ResourceQuantity>
                                            {
                                                ["cpu"] = new("100m"),
                                                ["memory"] = new("128Mi")
                                            },
                                            Limits = new Dictionary<string, ResourceQuantity>
                                            {
                                                ["cpu"] = new("500m"),
                                                ["memory"] = new("256Mi")
                                            }
                                        }
                                    }
                                ]
                            }
                        }
                    }
                }
            }
        };
    }

    /// <summary>The default Controller image reference for a registry hostname.</summary>
    public static string DefaultImage(string registryHostname)
        => $"{registryHostname}/{ControllerImageRepository}:{ControllerImageTag}";

    private V1ObjectMeta Meta(string name, Dictionary<string, string> labels)
        => new() { Name = name, NamespaceProperty = namespaceName, Labels = labels };

    private Rbacv1Subject ControllerSubject() => new()
    {
        Kind = "ServiceAccount",
        Name = ControllerName,
        NamespaceProperty = namespaceName
    };

    private static List<V1PolicyRule> RoleRules() =>
    [
        Rule(["batch"], ["cronjobs"], ["get", "patch"], [ControllerName]),
        Rule(["batch"], ["jobs"], ["get", "list", "watch", "create", "delete"]),
        Rule([""], ["pods"], ["list", "watch"]),
        Rule([""], ["configmaps"], ["get", "list", "watch", "create", "patch", "delete"]),
        Rule([""], ["persistentvolumeclaims"], ["get"], [PulumiStatePvcName]),
        Rule([""], ["persistentvolumeclaims"], ["create"]),
        Rule([""], ["secrets"], ["get"],
            [AuthorizationSecretName, PassphraseSecretName, DeployerSecretsName, MigratedSnapshotSecretName]),
        Rule([""], ["secrets"], ["patch"], [DeployerSecretsName, MigratedSnapshotSecretName]),
        Rule([""], ["secrets"], ["create"]),
        Rule([""], ["serviceaccounts"], ["get", "patch"], [DeployerName]),
        Rule([""], ["serviceaccounts"], ["create"]),
        Rule([Rbac], ["roles", "rolebindings"], ["get", "list", "create", "patch", "delete"])
    ];

    private static List<V1PolicyRule> ClusterRoleRules()
    {
        var rules = new List<V1PolicyRule>
        {
            Rule([Rbac], ["clusterroles", "clusterrolebindings"], ["get", "patch"], [DeployerName]),
            Rule([Rbac], ["clusterroles", "clusterrolebindings"], ["create"])
        };
        rules.AddRange(DeployerRbacProfile.LoadRules());
        return rules;
    }

    private static V1PolicyRule Rule(string[] groups, string[] resources, string[] verbs, string[]? names = null) => new()
    {
        ApiGroups = groups,
        Resources = resources,
        Verbs = verbs,
        ResourceNames = names
    };
}
