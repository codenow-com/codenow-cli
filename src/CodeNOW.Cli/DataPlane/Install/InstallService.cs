using System.Text.Json.Nodes;
using CodeNOW.Cli.Adapters.Kubernetes;
using k8s;
using k8s.Models;
using static CodeNOW.Cli.DataPlane.Install.InstallConstants;

namespace CodeNOW.Cli.DataPlane.Install;

/// <summary>Outcome of an installation run.</summary>
public sealed record InstallResult(string Namespace, string ClusterInstanceId, bool NewInstallation, bool Recovered);

/// <summary>
/// Installs or updates the Update Controller. Reads every fixed-name object and resolves conflicts
/// before the first create or patch, then creates prerequisites and enables the CronJob last.
/// </summary>
public sealed class InstallService(OperatorInstallationDetector operatorDetector)
{
    /// <summary>Runs an installation or an ordinary rerun; <paramref name="recover"/> also resets the CronJob image.</summary>
    public async Task<InstallResult> InstallAsync(
        IInstallKubernetesClient client,
        InstallConfig config,
        bool recover,
        CancellationToken cancellationToken = default)
    {
        var ns = config.NamespaceName;
        await operatorDetector.EnsureNoOperatorInstallationAsync(client, ns, cancellationToken);

        var state = await ReadStateAsync(client, config, cancellationToken);

        // Namespace: reused when present, never relabelled.
        if (state.Namespace is null)
            await CreateIgnoringExistingNamespaceAsync(client, new InstallResourceBuilder(ns, "-").Namespace(), cancellationToken);

        // Identity first: every later object carries its UUID.
        var uuid = state.Uuid ?? await CreateIdentityAsync(client, ns, cancellationToken);
        var builder = new InstallResourceBuilder(ns, uuid);
        var registry = ResolveRegistry(config, state.StoredRegistryHostname);

        // The pull Secret comes first: the installation revision needs its resourceVersion after the write.
        string pullSecretVersion;
        if (config.ContainerRegistry is { } credentials)
        {
            await ApplyAsync(client, SecretStep(builder.InstallerPullSecret(credentials, registry), state.PullSecret), uuid, config, cancellationToken);
            var written = await GetAsync<V1Secret>(client, InstallObjectKind.Secret, ns, InstallerPullSecretName, cancellationToken)
                          ?? throw new InstallException($"Secret '{InstallerPullSecretName}' changed concurrently; rerun the installation.");
            pullSecretVersion = written.Metadata.ResourceVersion;
        }
        else
        {
            pullSecretVersion = state.UserPullSecret!.Metadata.ResourceVersion;
        }

        var revision = InstallationRevision.Compute(registry, config.EffectivePullSecretName, pullSecretVersion, config.HttpProxy);
        await ApplyAsync(client, ConfigMapStep(builder.ControllerConfig(config, registry, revision), state.Config), uuid, config, cancellationToken);
        await ApplyAsync(client, SecretStep(builder.Authorization(config.AuthorizationToken), state.Authorization), uuid, config, cancellationToken);

        await ApplyAsync(client, new Step(builder.ServiceAccount(), state.ServiceAccount, builder.ServiceAccountLabelsPatch()), uuid, config, cancellationToken);
        await ApplyAsync(client, new Step(builder.Role(), state.Role, builder.Role()), uuid, config, cancellationToken);
        await ApplyAsync(client, new Step(builder.ClusterRole(), state.ClusterRole, builder.ClusterRole()), uuid, config, cancellationToken);
        await ApplyAsync(client, new Step(builder.RoleBinding(), state.RoleBinding, builder.RoleBindingLabelsPatch()), uuid, config, cancellationToken);
        await ApplyAsync(client, new Step(builder.ClusterRoleBinding(), state.ClusterRoleBinding, builder.ClusterRoleBindingLabelsPatch()), uuid, config, cancellationToken);

        var existingImage = ExistingImage(state.CronJob);
        var image = recover || existingImage is null
            ? InstallResourceBuilder.DefaultImage(registry)
            : MoveToRegistry(existingImage, config.ContainerRegistryHostname);
        var cronJob = builder.CronJob(config, image);
        await ApplyAsync(client, new Step(cronJob, state.CronJob, cronJob), uuid, config, cancellationToken);

        return new InstallResult(ns, uuid, state.CronJob is null && state.Uuid is null, recover);
    }

    private static string ResolveRegistry(InstallConfig config, string? stored)
        => config.ContainerRegistryHostname ?? stored ?? DefaultRegistryHostname;

    /// <summary>
    /// Replaces only the host and optional port of <paramref name="image"/> when a different registry is supplied;
    /// the repository and the digest or tag stay.
    /// </summary>
    internal static string MoveToRegistry(string image, string? suppliedRegistry)
    {
        var slash = image.IndexOf('/');
        if (suppliedRegistry is null || slash <= 0 || image[..slash] == suppliedRegistry)
            return image;
        return suppliedRegistry + image[slash..];
    }

    private static string? ExistingImage(V1CronJob? cronJob)
        => cronJob?.Spec?.JobTemplate?.Spec?.Template?.Spec?.Containers?
            .FirstOrDefault(c => c.Name == ControllerContainerName)?.Image is { Length: > 0 } image
            ? image
            : null;

    // ---- read phase -------------------------------------------------------------------------

    private sealed class State
    {
        public V1Namespace? Namespace;
        public string? Uuid;
        public string? StoredRegistryHostname;
        public V1ConfigMap? Config;
        public V1Secret? Authorization;
        public V1Secret? PullSecret;
        public V1Secret? UserPullSecret;
        public V1ServiceAccount? ServiceAccount;
        public V1Role? Role;
        public V1ClusterRole? ClusterRole;
        public V1RoleBinding? RoleBinding;
        public V1ClusterRoleBinding? ClusterRoleBinding;
        public V1CronJob? CronJob;
    }

    private static async Task<State> ReadStateAsync(IInstallKubernetesClient client, InstallConfig config, CancellationToken ct)
    {
        var ns = config.NamespaceName;
        var state = new State
        {
            Namespace = await GetAsync<V1Namespace>(client, InstallObjectKind.Namespace, null, ns, ct)
        };

        var identity = await GetAsync<V1ConfigMap>(client, InstallObjectKind.ConfigMap, ns, IdentityConfigMapName, ct);
        if (identity is not null)
            state.Uuid = ValidateIdentity(identity);

        state.Config = await GetAsync<V1ConfigMap>(client, InstallObjectKind.ConfigMap, ns, ConfigConfigMapName, ct);
        state.Authorization = await GetAsync<V1Secret>(client, InstallObjectKind.Secret, ns, AuthorizationSecretName, ct);
        if (config.ContainerRegistry is not null)
            state.PullSecret = await GetAsync<V1Secret>(client, InstallObjectKind.Secret, ns, InstallerPullSecretName, ct);
        else
        {
            state.UserPullSecret = await GetAsync<V1Secret>(client, InstallObjectKind.Secret, ns, config.ImagePullSecret!, ct);
            ValidateUserPullSecret(state.UserPullSecret, config.ImagePullSecret!, ns);
        }

        state.ServiceAccount = await GetAsync<V1ServiceAccount>(client, InstallObjectKind.ServiceAccount, ns, ControllerName, ct);
        state.Role = await GetAsync<V1Role>(client, InstallObjectKind.Role, ns, ControllerName, ct);
        state.ClusterRole = await GetAsync<V1ClusterRole>(client, InstallObjectKind.ClusterRole, null, ControllerName, ct);
        state.RoleBinding = await GetAsync<V1RoleBinding>(client, InstallObjectKind.RoleBinding, ns, ControllerName, ct);
        state.ClusterRoleBinding = await GetAsync<V1ClusterRoleBinding>(client, InstallObjectKind.ClusterRoleBinding, null, ControllerName, ct);
        state.CronJob = await GetAsync<V1CronJob>(client, InstallObjectKind.CronJob, ns, ControllerName, ct);

        var uuid = state.Uuid;
        Check(state.Config, uuid, ns);
        Check(state.Authorization, uuid, ns);
        Check(state.PullSecret, uuid, ns);
        Check(state.ServiceAccount, uuid, ns);
        Check(state.Role, uuid, ns);
        Check(state.ClusterRole, uuid, ns);
        Check(state.RoleBinding, uuid, ns);
        Check(state.ClusterRoleBinding, uuid, ns);
        Check(state.CronJob, uuid, ns);

        state.StoredRegistryHostname = ReadStoredRegistry(state.Config);
        return state;
    }

    private static async Task<T?> GetAsync<T>(
        IInstallKubernetesClient client,
        InstallObjectKind kind,
        string? ns,
        string name,
        CancellationToken ct) where T : class
    {
        try
        {
            return (T?)await client.GetAsync(kind, ns, name, ct);
        }
        catch (InstallAccessDeniedException ex)
        {
            throw new InstallException($"{ex.Message} Nothing was changed.");
        }
    }

    // ---- conflict rules ---------------------------------------------------------------------

    /// <summary>The ownership test: managed-by cn-cli and instance equal to the identity UUID.</summary>
    public static bool IsOwned(IMetadata<V1ObjectMeta> obj, string? uuid)
        => uuid is not null &&
           obj.Metadata?.Labels is { } labels &&
           labels.TryGetValue(ManagedByLabel, out var managedBy) && managedBy == ManagedByValue &&
           labels.TryGetValue(InstanceLabel, out var instance) && instance == uuid;

    private static string ValidateIdentity(V1ConfigMap identity)
    {
        var ns = identity.Metadata.NamespaceProperty;
        if (identity.Data is null || !identity.Data.TryGetValue(IdentityKey, out var value) ||
            !Guid.TryParseExact(value, "D", out _))
        {
            throw new InstallConflictException("ConfigMap", IdentityConfigMapName,
                $"in namespace '{ns}' has no valid UUID in key '{IdentityKey}'");
        }

        if (!IsOwned(identity, value))
        {
            throw new InstallConflictException("ConfigMap", IdentityConfigMapName,
                $"in namespace '{ns}' is not owned by this installation ({ManagedByLabel} and {InstanceLabel} must match its UUID)");
        }

        return value;
    }

    private static void ValidateUserPullSecret(V1Secret? secret, string name, string ns)
    {
        if (secret is null)
            throw new InstallConflictException("Secret", name, $"in namespace '{ns}' does not exist");
        if (secret.Type != DockerConfigSecretType)
            throw new InstallConflictException("Secret", name, $"in namespace '{ns}' is not of type {DockerConfigSecretType}");
        if (secret.Data is null || !secret.Data.ContainsKey(DockerConfigKey))
            throw new InstallConflictException("Secret", name, $"in namespace '{ns}' has no key '{DockerConfigKey}'");
    }

    private static void Check(IKubernetesObject<V1ObjectMeta>? obj, string? uuid, string ns)
    {
        if (obj is null)
            return;

        var kind = obj.Kind ?? obj.GetType().Name.TrimStart('V', '1');
        var name = obj.Metadata.Name;
        var where = obj.Metadata.NamespaceProperty is null ? "(cluster-scoped)" : $"in namespace '{ns}'";

        if (uuid is null)
        {
            throw new InstallConflictException(kind, name,
                $"{where} already exists but the namespace holds no installation identity '{IdentityConfigMapName}'");
        }

        if (!IsOwned(obj, uuid))
        {
            throw new InstallConflictException(kind, name,
                $"{where} is not owned by this installation ({ManagedByLabel} and {InstanceLabel} must match its UUID)");
        }

        switch (obj)
        {
            case V1Secret secret when secret.Metadata.Name == InstallerPullSecretName && secret.Type != DockerConfigSecretType:
                throw new InstallConflictException(kind, name, $"{where} is not of type {DockerConfigSecretType}");

            case V1RoleBinding rb:
                if (rb.RoleRef?.Kind != "Role" || rb.RoleRef.Name != ControllerName)
                    throw new InstallConflictException(kind, name, $"{where} does not reference Role '{ControllerName}'");
                if (rb.Subjects is not { Count: 1 } subjects || !IsControllerSubject(subjects[0], ns))
                    throw new InstallConflictException(kind, name,
                        $"{where} has subjects other than ServiceAccount '{ControllerName}' of namespace '{ns}'");
                break;

            case V1ClusterRoleBinding crb:
                if (crb.RoleRef?.Kind != "ClusterRole" || crb.RoleRef.Name != ControllerName)
                    throw new InstallConflictException(kind, name, $"{where} does not reference ClusterRole '{ControllerName}'");
                if (crb.Subjects?.Any(s => s.Kind == "ServiceAccount" && s.NamespaceProperty != ns) == true)
                    throw new InstallConflictException(kind, name,
                        $"{where} binds a ServiceAccount of another namespace");
                break;
        }
    }

    private static bool IsControllerSubject(Rbacv1Subject subject, string ns)
        => subject.Kind == "ServiceAccount" && subject.Name == ControllerName && subject.NamespaceProperty == ns;

    private static string? ReadStoredRegistry(V1ConfigMap? config)
    {
        if (config?.Data is null || !config.Data.TryGetValue(ConfigKey, out var json))
            return null;
        try
        {
            return (JsonNode.Parse(json) as JsonObject)?["containerRegistryHostname"] is JsonValue value &&
                   value.TryGetValue<string>(out var hostname) && hostname.Length > 0
                ? hostname
                : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    // ---- mutation phase ---------------------------------------------------------------------

    private sealed record Step(IKubernetesObject<V1ObjectMeta> Create, IKubernetesObject<V1ObjectMeta>? Existing, IKubernetesObject<V1ObjectMeta> Patch);

    private static Step ConfigMapStep(V1ConfigMap desired, V1ConfigMap? existing) => new(desired, existing, desired);

    private static Step SecretStep(V1Secret desired, V1Secret? existing) => new(desired, existing, desired);

    private static async Task ApplyAsync(
        IInstallKubernetesClient client,
        Step step,
        string uuid,
        InstallConfig config,
        CancellationToken ct)
    {
        if (step.Existing is null)
        {
            try
            {
                await Guard(() => client.CreateAsync(step.Create, ct));
                return;
            }
            catch (InstallObjectAlreadyExistsException ex)
            {
                // Created concurrently: re-read and apply the same rules.
                var reread = await client.GetAsync(ex.Kind, step.Create.Metadata.NamespaceProperty, step.Create.Metadata.Name, ct)
                             ?? throw new InstallException(
                                 $"{ex.Kind} '{ex.ObjectName}' changed concurrently; rerun the installation.");
                Check(reread, uuid, config.NamespaceName);
            }
        }

        await Guard(() => client.PatchAsync(step.Patch, ct));
    }

    private static async Task Guard(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (InstallAccessDeniedException ex)
        {
            throw new InstallException(ex.Message);
        }
    }

    private static async Task CreateIgnoringExistingNamespaceAsync(
        IInstallKubernetesClient client, V1Namespace ns, CancellationToken ct)
    {
        try
        {
            await Guard(() => client.CreateAsync(ns, ct));
        }
        catch (InstallObjectAlreadyExistsException)
        {
            // A shared namespace is reused.
        }
    }

    private static async Task<string> CreateIdentityAsync(IInstallKubernetesClient client, string ns, CancellationToken ct)
    {
        var generated = Guid.NewGuid().ToString("D");
        var identity = new InstallResourceBuilder(ns, generated).Identity();
        try
        {
            await Guard(() => client.CreateAsync(identity, ct));
            return generated;
        }
        catch (InstallObjectAlreadyExistsException)
        {
            // Interrupted or concurrent installation: reuse a valid stored UUID.
            var existing = await client.GetAsync(InstallObjectKind.ConfigMap, ns, IdentityConfigMapName, ct) as V1ConfigMap
                           ?? throw new InstallException($"ConfigMap '{IdentityConfigMapName}' changed concurrently; rerun the installation.");
            return ValidateIdentity(existing);
        }
    }
}
