using CodeNOW.Cli.Adapters.Kubernetes;
using Microsoft.Extensions.Logging;
using static CodeNOW.Cli.DataPlane.Install.InstallConstants;

namespace CodeNOW.Cli.DataPlane.Install;

/// <summary>
/// Detects an operator-managed installation in the target namespace. Reads only three fixed-name
/// objects there: Deployment <c>cn-pulumi-controller-manager</c>, Pulumi Stack <c>cn-data-plane</c>
/// and Secret <c>cn-data-plane-config</c>.
/// </summary>
public sealed class OperatorInstallationDetector
{
    /// <summary>Throws when the namespace holds an operator-managed installation.</summary>
    public async Task EnsureNoOperatorInstallationAsync(
        IInstallKubernetesClient client,
        string namespaceName,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (await client.ExistsAsync(InstallObjectKind.Deployment, namespaceName, LegacyOperatorDeploymentName, cancellationToken))
                throw new InstallException(InstallGuidance.OperatorInstallationFound(
                    namespaceName, $"Deployment '{LegacyOperatorDeploymentName}'"));

            if (await client.ExistsAsync(InstallObjectKind.PulumiStack, namespaceName, LegacyStackName, cancellationToken))
                throw new InstallException(InstallGuidance.OperatorInstallationFound(
                    namespaceName, $"Pulumi Stack '{LegacyStackName}'"));

            if (await client.ExistsAsync(InstallObjectKind.Secret, namespaceName, LegacyConfigSecretName, cancellationToken))
                throw new InstallException(InstallGuidance.OperatorInstallationFound(
                    namespaceName, $"Secret '{LegacyConfigSecretName}'"));
        }
        catch (InstallAccessDeniedException ex)
        {
            throw new InstallException(
                $"Operator detection needs read access and was denied ({ex.Message}). " +
                "Grant 'get' on Deployments (apps), Stacks (pulumi.com) and Secrets in the target namespace, nothing was changed.");
        }
    }
}

/// <summary>The installation model found in a namespace.</summary>
public enum InstallationModel
{
    /// <summary>No Controller-managed installation in the namespace; the legacy dashboard applies.</summary>
    Legacy,

    /// <summary>The namespace holds a Controller-managed installation.</summary>
    ControllerManaged
}

/// <summary>
/// Decides which installation model the targeted namespace holds, for the dashboard. An installation
/// elsewhere in the cluster never matters.
/// </summary>
public sealed class DashboardModelDetector(
    IInstallKubernetesClientFactory clientFactory,
    KubernetesConnectionOptions connectionOptions,
    ILogger<DashboardModelDetector> logger)
{
    /// <summary>Detects the model using the configured cluster connection.</summary>
    public Task<InstallationModel> DetectAsync(string namespaceName, CancellationToken cancellationToken = default)
        => DetectAsync(clientFactory.Create(logger, connectionOptions), namespaceName, cancellationToken);

    /// <summary>
    /// Controller-managed when CronJob <c>cn-dp-update-controller</c> or ConfigMap <c>cn-dp-identity</c> exists in
    /// <paramref name="namespaceName"/>. When the reads are denied the model stays legacy, so the legacy dashboard
    /// keeps working for identities that cannot read CronJobs.
    /// </summary>
    public static async Task<InstallationModel> DetectAsync(
        IInstallKubernetesClient client,
        string namespaceName,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (await client.ExistsAsync(InstallObjectKind.CronJob, namespaceName, ControllerName, cancellationToken) ||
                await client.ExistsAsync(InstallObjectKind.ConfigMap, namespaceName, IdentityConfigMapName, cancellationToken))
            {
                return InstallationModel.ControllerManaged;
            }
        }
        catch (InstallAccessDeniedException)
        {
            return InstallationModel.Legacy;
        }

        return InstallationModel.Legacy;
    }
}
