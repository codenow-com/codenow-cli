using System.Net;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Microsoft.Extensions.Logging;
using K8sClient = k8s.Kubernetes;

namespace CodeNOW.Cli.Adapters.Kubernetes;

/// <summary>
/// Creates a single shared <see cref="InstallKubernetesClientAdapter"/>.
/// </summary>
public sealed class InstallKubernetesClientFactory : IInstallKubernetesClientFactory
{
    private readonly object sync = new();
    private IInstallKubernetesClient? cached;

    /// <inheritdoc />
    public IInstallKubernetesClient Create(ILogger logger, KubernetesConnectionOptions options)
    {
        lock (sync)
        {
            return cached ??= new InstallKubernetesClientAdapter(KubernetesClientFactory.Create(logger, options));
        }
    }
}

/// <summary>
/// Maps the install client surface onto the concrete Kubernetes client.
/// </summary>
public sealed class InstallKubernetesClientAdapter(K8sClient client) : IInstallKubernetesClient
{
    /// <inheritdoc />
    public async Task<IKubernetesObject<V1ObjectMeta>?> GetAsync(
        InstallObjectKind kind,
        string? namespaceName,
        string name,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return kind switch
            {
                InstallObjectKind.Namespace => await client.CoreV1.ReadNamespaceAsync(name, cancellationToken: cancellationToken),
                InstallObjectKind.ConfigMap => await client.CoreV1.ReadNamespacedConfigMapAsync(name, namespaceName, cancellationToken: cancellationToken),
                InstallObjectKind.Secret => await client.CoreV1.ReadNamespacedSecretAsync(name, namespaceName, cancellationToken: cancellationToken),
                InstallObjectKind.ServiceAccount => await client.CoreV1.ReadNamespacedServiceAccountAsync(name, namespaceName, cancellationToken: cancellationToken),
                InstallObjectKind.Role => await client.RbacAuthorizationV1.ReadNamespacedRoleAsync(name, namespaceName, cancellationToken: cancellationToken),
                InstallObjectKind.RoleBinding => await client.RbacAuthorizationV1.ReadNamespacedRoleBindingAsync(name, namespaceName, cancellationToken: cancellationToken),
                InstallObjectKind.ClusterRole => await client.RbacAuthorizationV1.ReadClusterRoleAsync(name, cancellationToken: cancellationToken),
                InstallObjectKind.ClusterRoleBinding => await client.RbacAuthorizationV1.ReadClusterRoleBindingAsync(name, cancellationToken: cancellationToken),
                InstallObjectKind.CronJob => await client.BatchV1.ReadNamespacedCronJobAsync(name, namespaceName, cancellationToken: cancellationToken),
                InstallObjectKind.Deployment => await client.AppsV1.ReadNamespacedDeploymentAsync(name, namespaceName, cancellationToken: cancellationToken),
                _ => throw new NotSupportedException($"GetAsync is not supported for {kind}.")
            };
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Forbidden)
        {
            throw new InstallAccessDeniedException(kind, name, "get");
        }
    }

    /// <inheritdoc />
    public async Task<bool> ExistsAsync(
        InstallObjectKind kind,
        string? namespaceName,
        string name,
        CancellationToken cancellationToken = default)
    {
        if (kind != InstallObjectKind.PulumiStack)
            return await GetAsync(kind, namespaceName, name, cancellationToken) is not null;

        try
        {
            await client.CustomObjects.GetNamespacedCustomObjectAsync(
                "pulumi.com", "v1", namespaceName, "stacks", name, cancellationToken: cancellationToken);
            return true;
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Forbidden)
        {
            throw new InstallAccessDeniedException(kind, name, "get");
        }
    }

    /// <inheritdoc />
    public async Task CreateAsync(IKubernetesObject<V1ObjectMeta> obj, CancellationToken cancellationToken = default)
    {
        var ns = obj.Metadata.NamespaceProperty;
        try
        {
            switch (obj)
            {
                case V1Namespace o: await client.CoreV1.CreateNamespaceAsync(o, cancellationToken: cancellationToken); break;
                case V1ConfigMap o: await client.CoreV1.CreateNamespacedConfigMapAsync(o, ns, cancellationToken: cancellationToken); break;
                case V1Secret o: await client.CoreV1.CreateNamespacedSecretAsync(o, ns, cancellationToken: cancellationToken); break;
                case V1ServiceAccount o: await client.CoreV1.CreateNamespacedServiceAccountAsync(o, ns, cancellationToken: cancellationToken); break;
                case V1Role o: await client.RbacAuthorizationV1.CreateNamespacedRoleAsync(o, ns, cancellationToken: cancellationToken); break;
                case V1RoleBinding o: await client.RbacAuthorizationV1.CreateNamespacedRoleBindingAsync(o, ns, cancellationToken: cancellationToken); break;
                case V1ClusterRole o: await client.RbacAuthorizationV1.CreateClusterRoleAsync(o, cancellationToken: cancellationToken); break;
                case V1ClusterRoleBinding o: await client.RbacAuthorizationV1.CreateClusterRoleBindingAsync(o, cancellationToken: cancellationToken); break;
                case V1CronJob o: await client.BatchV1.CreateNamespacedCronJobAsync(o, ns, cancellationToken: cancellationToken); break;
                default: throw new NotSupportedException($"CreateAsync is not supported for {obj.GetType().Name}.");
            }
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Conflict)
        {
            throw new InstallObjectAlreadyExistsException(KindOf(obj), obj.Metadata.Name);
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Forbidden)
        {
            throw new InstallAccessDeniedException(KindOf(obj), obj.Metadata.Name, "create");
        }
    }

    /// <inheritdoc />
    public async Task PatchAsync(IKubernetesObject<V1ObjectMeta> patchBody, CancellationToken cancellationToken = default)
    {
        var name = patchBody.Metadata.Name;
        var ns = patchBody.Metadata.NamespaceProperty;
        var patch = new V1Patch(KubernetesJson.Serialize(patchBody), V1Patch.PatchType.MergePatch);
        try
        {
            switch (patchBody)
            {
                case V1ConfigMap: await client.CoreV1.PatchNamespacedConfigMapAsync(patch, name, ns, cancellationToken: cancellationToken); break;
                case V1Secret: await client.CoreV1.PatchNamespacedSecretAsync(patch, name, ns, cancellationToken: cancellationToken); break;
                case V1ServiceAccount: await client.CoreV1.PatchNamespacedServiceAccountAsync(patch, name, ns, cancellationToken: cancellationToken); break;
                case V1Role: await client.RbacAuthorizationV1.PatchNamespacedRoleAsync(patch, name, ns, cancellationToken: cancellationToken); break;
                case V1RoleBinding: await client.RbacAuthorizationV1.PatchNamespacedRoleBindingAsync(patch, name, ns, cancellationToken: cancellationToken); break;
                case V1ClusterRole: await client.RbacAuthorizationV1.PatchClusterRoleAsync(patch, name, cancellationToken: cancellationToken); break;
                case V1ClusterRoleBinding: await client.RbacAuthorizationV1.PatchClusterRoleBindingAsync(patch, name, cancellationToken: cancellationToken); break;
                case V1CronJob: await client.BatchV1.PatchNamespacedCronJobAsync(patch, name, ns, cancellationToken: cancellationToken); break;
                default: throw new NotSupportedException($"PatchAsync is not supported for {patchBody.GetType().Name}.");
            }
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Forbidden)
        {
            throw new InstallAccessDeniedException(KindOf(patchBody), name, "patch");
        }
    }

    /// <summary>Maps an object to its install kind.</summary>
    public static InstallObjectKind KindOf(IKubernetesObject<V1ObjectMeta> obj) => obj switch
    {
        V1Namespace => InstallObjectKind.Namespace,
        V1ConfigMap => InstallObjectKind.ConfigMap,
        V1Secret => InstallObjectKind.Secret,
        V1ServiceAccount => InstallObjectKind.ServiceAccount,
        V1Role => InstallObjectKind.Role,
        V1RoleBinding => InstallObjectKind.RoleBinding,
        V1ClusterRole => InstallObjectKind.ClusterRole,
        V1ClusterRoleBinding => InstallObjectKind.ClusterRoleBinding,
        V1CronJob => InstallObjectKind.CronJob,
        _ => throw new NotSupportedException($"Unsupported object type {obj.GetType().Name}.")
    };
}
