using CodeNOW.Cli.Adapters.Kubernetes;
using CodeNOW.Cli.DataPlane.Models;
using Microsoft.Extensions.Logging;

namespace CodeNOW.Cli.DataPlane.Services.Provisioning;

/// <summary>
/// Defines bootstrap operations for data plane components and supporting infrastructure.
/// </summary>
public interface IBootstrapService
{
    /// <summary>
    /// Bootstraps or updates the data plane operator and its dependencies.
    /// </summary>
    /// <param name="config">
    /// Operator configuration, including namespace layout, SCM access, optional FluxCD integration,
    /// image versions, and storage settings.
    /// </param>
    /// <remarks>
    /// This operation provisions namespaces, RBAC, CRDs (when enabled), operator deployments,
    /// secrets, and Pulumi stack resources. It is safe to call multiple times to converge state.
    /// </remarks>
    Task BootstrapAsync(OperatorConfig config);
}

/// <summary>
/// Installs and configures the data plane operator and its dependencies.
/// </summary>
public class BootstrapService : IBootstrapService
{
    private readonly ILogger<BootstrapService> logger;
    private readonly IKubernetesClientFactory kubernetesClientFactory;
    private readonly KubernetesConnectionOptions connectionOptions;
    private readonly INamespaceProvisioner namespaceProvisioner;
    private readonly IFluxCDProvisioner fluxcdProvisioner;
    private readonly IPulumiOperatorProvisioner operatorProvisioner;
    private readonly IPulumiStackProvisioner stackProvisioner;

    /// <summary>
    /// Creates a bootstrap service.
    /// </summary>
    public BootstrapService(
        ILogger<BootstrapService> logger,
        IKubernetesClientFactory kubernetesClientFactory,
        KubernetesConnectionOptions connectionOptions,
        INamespaceProvisioner namespaceProvisioner,
        IFluxCDProvisioner fluxcdProvisioner,
        IPulumiOperatorProvisioner operatorProvisioner,
        IPulumiStackProvisioner stackProvisioner)
    {
        this.logger = logger;
        this.kubernetesClientFactory = kubernetesClientFactory;
        this.connectionOptions = connectionOptions;
        this.namespaceProvisioner = namespaceProvisioner;
        this.fluxcdProvisioner = fluxcdProvisioner;
        this.operatorProvisioner = operatorProvisioner;
        this.stackProvisioner = stackProvisioner;
    }

    /// <summary>
    /// Provisions namespaces, RBAC, CRDs (when enabled), FluxCD components, secrets,
    /// and the Pulumi stack resources needed for the data plane.
    /// </summary>
    /// <param name="config">Operator configuration used to drive provisioning decisions.</param>
    /// <remarks>
    /// This method is idempotent and can be called repeatedly to converge cluster state.
    /// It waits for readiness where required before proceeding to dependent steps.
    /// </remarks>
    public async Task BootstrapAsync(OperatorConfig config)
    {
        ScmConfigValidator.Validate(config);
        logger.LogInformation("Starting bootstrap...");

        var client = kubernetesClientFactory.Create(logger, connectionOptions);

        var namespaceTasks = BootstrapStep.Run("Data Plane namespaces and image pull secrets",
            () => namespaceProvisioner.StartNamespaceProvisioning(client, config));
        Task? crdTask = null;
        if (config.Pulumi.InstallCrds)
            crdTask = BootstrapStep.Run("Pulumi Kubernetes Operator CRDs",
                () => operatorProvisioner.ApplyCrdManifestsAsync(client));

        Task? fluxcdCrdTask = null;
        if (config.FluxCD?.Enabled == true && config.FluxCD.InstallCrds)
            fluxcdCrdTask = BootstrapStep.Run("FluxCD CRDs",
                () => fluxcdProvisioner.ApplyCrdManifestsAsync(client, config));

        await namespaceTasks.SystemNamespace;
        var serviceAccountName = DataPlaneConstants.ServiceAccountName;
        var workspaceInputsChanged = await BootstrapStep.Run("Pulumi workspace change detection",
            () => stackProvisioner.HasWorkspaceInputsChangedAsync(
                client,
                serviceAccountName,
                config));

        await BootstrapStep.Run("Data Plane configuration secret",
            () => operatorProvisioner.CreateDataPlaneConfigSecretAsync(client, config));

        if (config.FluxCD?.Enabled == true)
        {
            await (fluxcdCrdTask ?? Task.CompletedTask);
            await BootstrapStep.Run("FluxCD source-controller", async () =>
            {
                await fluxcdProvisioner.ApplySourceControllerAsync(
                    client,
                    config);
                await fluxcdProvisioner.WaitForSourceControllerReadyAsync(
                    client,
                    config.Kubernetes.Namespaces.System.Name,
                    TimeSpan.FromMinutes(5));
            });
        }
        var rbacTask = BootstrapStep.Run("Pulumi Kubernetes Operator RBAC",
            () => operatorProvisioner.ApplyRbacManifestsAsync(client, config.Kubernetes.Namespaces.System.Name));
        await Task.WhenAll(
            rbacTask,
            crdTask ?? Task.CompletedTask);
        var deploymentTask = BootstrapStep.Run("Pulumi Kubernetes Operator deployment",
            () => operatorProvisioner.ApplyOperatorDeploymentAsync(client, config));

        await Task.WhenAll(
            namespaceTasks.CniNamespace,
            namespaceTasks.CiPipelinesNamespace,
            deploymentTask);

        await BootstrapStep.Run("Pulumi Kubernetes Operator deployment",
            () => operatorProvisioner.WaitForOperatorReadyAsync(
                client,
                config.Kubernetes.Namespaces.System.Name,
                TimeSpan.FromMinutes(5)));

        var stackRbacTask = BootstrapStep.Run("Data Plane deployer service account and RBAC",
            () => stackProvisioner.ApplyPulumiStackRbacAsync(
                client,
                config.Kubernetes.Namespaces.System.Name,
                serviceAccountName,
                config,
                [
                    config.Kubernetes.Namespaces.System.Name,
                    config.Kubernetes.Namespaces.Cni.Name,
                    config.Kubernetes.Namespaces.CiPipelines.Name
                ]));
        var statePvcTask = BootstrapStep.Run("Pulumi state volume",
            () => stackProvisioner.CreatePulumiStatePvcAsync(client, config));

        await Task.WhenAll(stackRbacTask, statePvcTask);
        await BootstrapStep.Run("Data Plane Pulumi stack",
            () => stackProvisioner.ApplyPulumiStackAsync(client, serviceAccountName, config));
        if (workspaceInputsChanged)
            await BootstrapStep.Run("Pulumi workspace restart after configuration change",
                () => stackProvisioner.DeletePulumiWorkspaceAsync(client, config));

        logger.LogInformation("Bootstrap finished.");
    }
}
