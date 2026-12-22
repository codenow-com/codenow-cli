using k8s;
using k8s.Models;
using Microsoft.Extensions.Logging;

namespace CodeNOW.Cli.Adapters.Kubernetes;

/// <summary>
/// Kinds of Kubernetes objects the Installer and the dashboard model detection access.
/// </summary>
public enum InstallObjectKind
{
    Namespace,
    ConfigMap,
    Secret,
    ServiceAccount,
    Role,
    RoleBinding,
    ClusterRole,
    ClusterRoleBinding,
    CronJob,
    Deployment,
    PulumiStack
}

/// <summary>
/// Kubernetes API surface of <c>cn dp install</c>: get, create and merge patch of fixed-name objects.
/// </summary>
public interface IInstallKubernetesClient
{
    /// <summary>Reads one object; returns null when it does not exist.</summary>
    /// <remarks>Not supported for <see cref="InstallObjectKind.PulumiStack"/>; use <see cref="ExistsAsync"/>.</remarks>
    Task<IKubernetesObject<V1ObjectMeta>?> GetAsync(
        InstallObjectKind kind,
        string? namespaceName,
        string name,
        CancellationToken cancellationToken = default);

    /// <summary>Returns whether one object exists.</summary>
    Task<bool> ExistsAsync(
        InstallObjectKind kind,
        string? namespaceName,
        string name,
        CancellationToken cancellationToken = default);

    /// <summary>Creates an object; throws <see cref="InstallObjectAlreadyExistsException"/> when it exists.</summary>
    Task CreateAsync(IKubernetesObject<V1ObjectMeta> obj, CancellationToken cancellationToken = default);

    /// <summary>Applies the given object as a JSON merge patch to the existing object of the same name.</summary>
    Task PatchAsync(IKubernetesObject<V1ObjectMeta> patchBody, CancellationToken cancellationToken = default);
}

/// <summary>Creates install clients.</summary>
public interface IInstallKubernetesClientFactory
{
    /// <summary>Creates a client for the configured cluster connection.</summary>
    IInstallKubernetesClient Create(ILogger logger, KubernetesConnectionOptions options);
}

/// <summary>Raised when a create finds the object already present.</summary>
public sealed class InstallObjectAlreadyExistsException(InstallObjectKind kind, string name)
    : Exception($"{kind} '{name}' already exists.")
{
    public InstallObjectKind Kind { get; } = kind;
    public string ObjectName { get; } = name;
}

/// <summary>Raised when the Kubernetes API denies an access (HTTP 403).</summary>
public sealed class InstallAccessDeniedException(InstallObjectKind kind, string name, string verb)
    : Exception($"Access denied: the kubeconfig identity may not {verb} {kind} '{name}'.")
{
    public InstallObjectKind Kind { get; } = kind;
    public string ObjectName { get; } = name;
    public string Verb { get; } = verb;
}
