namespace CodeNOW.Cli.DataPlane.Install;

/// <summary>Fixed names, labels and defaults of the Controller-managed installation.</summary>
public static class InstallConstants
{
    public const string DefaultNamespace = "cn-data-plane-system";
    public const string DefaultRegistryHostname = "codenow-codenow-releases.jfrog.io";
    public const string ControllerImageRepository = "codenow/data-plane-update-controller";
    public const string DeployerImageRepository = "codenow/data-plane-deployer";
    public const string ControllerImageTag = "latest";

    public const string ControllerName = "cn-dp-update-controller";
    public const string ControllerContainerName = "update-controller";
    public const string DeployerName = "cn-dp-deployer";
    public const string SharedName = "cn-data-plane";
    public const string ControllerComponent = "update-controller";

    public const string IdentityConfigMapName = "cn-dp-identity";
    public const string ConfigConfigMapName = "cn-dp-update-controller-config";
    public const string AuthorizationSecretName = "cn-dp-authorization";
    public const string PassphraseSecretName = "cn-dp-pulumi-passphrase";
    public const string DeployerSecretsName = "cn-dp-deployer-secrets";
    public const string MigratedSnapshotSecretName = "cn-dp-migrated-snapshot";
    public const string PulumiStatePvcName = "cn-dp-pulumi-state";
    public const string InstallerPullSecretName = "cn-system-image-pull-secret";

    public const string IdentityKey = "clusterInstanceId";
    public const string ConfigKey = "config.json";
    public const string TokenKey = "token";
    public const string DockerConfigKey = ".dockerconfigjson";
    public const string DockerConfigSecretType = "kubernetes.io/dockerconfigjson";

    public const string ManagedByLabel = "app.kubernetes.io/managed-by";
    public const string ManagedByValue = "cn-cli";
    public const string InstanceLabel = "app.kubernetes.io/instance";
    public const string PartOfLabel = "app.kubernetes.io/part-of";
    public const string PartOfValue = "codenow-data-plane";
    public const string NameLabel = "app.kubernetes.io/name";
    public const string ComponentLabel = "app.kubernetes.io/component";

    public const string Schedule = "*/5 * * * *";
    public const long ActiveDeadlineSeconds = 900;
    public const long TerminationGracePeriodSeconds = 30;
    public const long RunAsId = 1000;

    /// <summary>Legacy (operator model) resource names read by operator detection.</summary>
    public const string LegacyOperatorDeploymentName = "cn-pulumi-controller-manager";
    public const string LegacyStackName = DataPlaneConstants.StackName;
    public const string LegacyConfigSecretName = DataPlaneConstants.OperatorConfigSecretName;
}

/// <summary>Registry credentials supplied to create the image pull Secret.</summary>
public sealed record RegistryCredentials(string Username, string Password)
{
    /// <summary>Never prints credentials.</summary>
    public override string ToString() => "RegistryCredentials { ... }";
}

/// <summary>Optional outbound HTTP proxy.</summary>
public sealed record HttpProxyConfig(string Hostname, int Port, string? NoProxyHostnames)
{
    /// <summary>The proxy endpoint, with IPv6 hosts in brackets.</summary>
    public string ToUrl() => $"http://{BracketedHost()}:{Port}";

    /// <summary>The host with IPv6 literals in brackets.</summary>
    public string BracketedHost()
    {
        var host = Hostname;
        if (host.StartsWith('[')) return host;
        return host.Contains(':') ? $"[{host}]" : host;
    }
}

/// <summary>Validated installation input.</summary>
public sealed record InstallConfig(
    string ControlPlaneUrl,
    string AuthorizationToken,
    string? ImagePullSecret,
    RegistryCredentials? ContainerRegistry,
    string? ContainerRegistryHostname,
    HttpProxyConfig? HttpProxy,
    string NamespaceName)
{
    /// <summary>Never prints the token.</summary>
    public override string ToString() => "InstallConfig { ... }";

    /// <summary>Name of the image pull Secret the Controller and Deployment Jobs reference.</summary>
    public string EffectivePullSecretName => ImagePullSecret ?? InstallConstants.InstallerPullSecretName;
}

/// <summary>An installation failure with an actionable, non-sensitive message.</summary>
public class InstallException(string message) : Exception(message);

/// <summary>A fixed-name object conflicts with the installation.</summary>
public sealed class InstallConflictException(string kind, string name, string reason)
    : InstallException($"Conflict: {kind} '{name}' {reason}.");
