using System.Text.Json.Nodes;
using CodeNOW.Cli.Adapters.Kubernetes;
using k8s;
using k8s.Models;

namespace CodeNOW.Cli.Tests.TestDoubles.Kubernetes;

/// <summary>
/// In-memory install client: stores objects, applies JSON merge patches and records every call.
/// </summary>
public sealed class FakeInstallKubernetesClient : IInstallKubernetesClient
{
    public sealed record Call(string Operation, InstallObjectKind Kind, string? Namespace, string Name);

    private readonly Dictionary<(InstallObjectKind, string, string), string> store = new();
    private readonly HashSet<(InstallObjectKind, string, string)> placeholders = new();
    private readonly Dictionary<(InstallObjectKind, string, string), IKubernetesObject<V1ObjectMeta>> racers = new();
    private readonly HashSet<InstallObjectKind> deniedReads = new();

    public List<Call> Calls { get; } = new();

    public IEnumerable<Call> Mutations => Calls.Where(c => c.Operation is "create" or "patch");

    /// <summary>Stores an object as already present in the cluster.</summary>
    public void Seed(IKubernetesObject<V1ObjectMeta> obj)
        => Write(Key(Kind(obj), obj.Metadata.NamespaceProperty, obj.Metadata.Name), JsonNode.Parse(KubernetesJson.Serialize(obj))!);

    private int resourceVersionCounter;

    /// <summary>
    /// Stores the document like the API server: a write that changes nothing keeps the stored
    /// <c>metadata.resourceVersion</c>; any other write assigns a new one.
    /// </summary>
    private void Write((InstallObjectKind, string, string) key, JsonNode incoming)
    {
        var node = incoming.AsObject();
        var metadata = node["metadata"]?.AsObject() ?? new JsonObject();
        node["metadata"] = metadata;
        metadata.Remove("resourceVersion");

        string? version = null;
        if (store.TryGetValue(key, out var existingJson))
        {
            var existing = JsonNode.Parse(existingJson)!.AsObject();
            version = existing["metadata"]?["resourceVersion"]?.GetValue<string>();
            existing["metadata"]?.AsObject().Remove("resourceVersion");
            if (!JsonNode.DeepEquals(existing, node))
                version = null;
        }

        metadata["resourceVersion"] = version ?? (++resourceVersionCounter).ToString();
        store[key] = node.ToJsonString();
    }

    /// <summary>The stored <c>metadata.resourceVersion</c> of an object.</summary>
    public string? ResourceVersion<T>(string? ns, string name) where T : class, IKubernetesObject<V1ObjectMeta>, new()
        => Stored<T>(ns, name)?.Metadata.ResourceVersion;

    /// <summary>Removes an object from the cluster.</summary>
    public void Remove(InstallObjectKind kind, string? ns, string name) => store.Remove(Key(kind, ns, name));

    /// <summary>Marks a kind without a typed model (Pulumi Stack) as present.</summary>
    public void SeedPlaceholder(InstallObjectKind kind, string? ns, string name)
        => placeholders.Add(Key(kind, ns, name));

    /// <summary>Simulates a concurrent installation: the next create of this object finds it already present.</summary>
    public void RaceOnCreate(IKubernetesObject<V1ObjectMeta> concurrent)
        => racers[Key(Kind(concurrent), concurrent.Metadata.NamespaceProperty, concurrent.Metadata.Name)] = concurrent;

    public void DenyReads(InstallObjectKind kind) => deniedReads.Add(kind);

    public T? Stored<T>(string? ns, string name) where T : class, IKubernetesObject<V1ObjectMeta>, new()
    {
        var kind = Kind(new T());
        return store.TryGetValue(Key(kind, ns, name), out var json) ? KubernetesJson.Deserialize<T>(json) : null;
    }

    public Task<IKubernetesObject<V1ObjectMeta>?> GetAsync(
        InstallObjectKind kind, string? namespaceName, string name, CancellationToken cancellationToken = default)
    {
        Calls.Add(new Call("get", kind, namespaceName, name));
        if (deniedReads.Contains(kind))
            throw new InstallAccessDeniedException(kind, name, "get");
        return Task.FromResult(Load(kind, namespaceName, name));
    }

    public Task<bool> ExistsAsync(
        InstallObjectKind kind, string? namespaceName, string name, CancellationToken cancellationToken = default)
    {
        Calls.Add(new Call("get", kind, namespaceName, name));
        if (deniedReads.Contains(kind))
            throw new InstallAccessDeniedException(kind, name, "get");
        var key = Key(kind, namespaceName, name);
        return Task.FromResult(store.ContainsKey(key) || placeholders.Contains(key));
    }

    public Task CreateAsync(IKubernetesObject<V1ObjectMeta> obj, CancellationToken cancellationToken = default)
    {
        var kind = Kind(obj);
        var ns = obj.Metadata.NamespaceProperty;
        var key = Key(kind, ns, obj.Metadata.Name);
        Calls.Add(new Call("create", kind, ns, obj.Metadata.Name));
        if (racers.Remove(key, out var racer))
        {
            Seed(racer);
            throw new InstallObjectAlreadyExistsException(kind, obj.Metadata.Name);
        }

        if (store.ContainsKey(key))
            throw new InstallObjectAlreadyExistsException(kind, obj.Metadata.Name);

        Write(key, JsonNode.Parse(KubernetesJson.Serialize(obj))!);
        return Task.CompletedTask;
    }

    public Task PatchAsync(IKubernetesObject<V1ObjectMeta> patchBody, CancellationToken cancellationToken = default)
    {
        var kind = Kind(patchBody);
        var ns = patchBody.Metadata.NamespaceProperty;
        Calls.Add(new Call("patch", kind, ns, patchBody.Metadata.Name));
        var key = Key(kind, ns, patchBody.Metadata.Name);
        if (!store.TryGetValue(key, out var existing))
            throw new InvalidOperationException($"Patch of missing {kind} '{patchBody.Metadata.Name}'.");

        var merged = Merge(JsonNode.Parse(existing), JsonNode.Parse(KubernetesJson.Serialize(patchBody))!);
        Write(key, merged!);
        return Task.CompletedTask;
    }

    private IKubernetesObject<V1ObjectMeta>? Load(InstallObjectKind kind, string? ns, string name)
    {
        if (!store.TryGetValue(Key(kind, ns, name), out var json))
            return null;
        return kind switch
        {
            InstallObjectKind.Namespace => KubernetesJson.Deserialize<V1Namespace>(json),
            InstallObjectKind.ConfigMap => KubernetesJson.Deserialize<V1ConfigMap>(json),
            InstallObjectKind.Secret => KubernetesJson.Deserialize<V1Secret>(json),
            InstallObjectKind.ServiceAccount => KubernetesJson.Deserialize<V1ServiceAccount>(json),
            InstallObjectKind.Role => KubernetesJson.Deserialize<V1Role>(json),
            InstallObjectKind.RoleBinding => KubernetesJson.Deserialize<V1RoleBinding>(json),
            InstallObjectKind.ClusterRole => KubernetesJson.Deserialize<V1ClusterRole>(json),
            InstallObjectKind.ClusterRoleBinding => KubernetesJson.Deserialize<V1ClusterRoleBinding>(json),
            InstallObjectKind.CronJob => KubernetesJson.Deserialize<V1CronJob>(json),
            _ => throw new NotSupportedException(kind.ToString())
        };
    }

    private static JsonNode? Merge(JsonNode? target, JsonNode patch)
    {
        if (patch is not JsonObject patchObject)
            return patch.DeepClone();

        var result = target as JsonObject ?? new JsonObject();
        foreach (var (key, value) in patchObject)
        {
            if (value is null)
                result.Remove(key);
            else
            {
                var current = result[key];
                result.Remove(key);
                result[key] = Merge(current, value);
            }
        }

        return result;
    }

    private static (InstallObjectKind, string, string) Key(InstallObjectKind kind, string? ns, string name)
        => (kind, kind is InstallObjectKind.Namespace or InstallObjectKind.ClusterRole or InstallObjectKind.ClusterRoleBinding ? "" : ns ?? "", name);

    private static InstallObjectKind Kind(IKubernetesObject<V1ObjectMeta> obj) => InstallKubernetesClientAdapter.KindOf(obj);
}
