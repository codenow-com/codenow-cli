using System.Text;
using System.Text.Json.Nodes;
using CodeNOW.Cli.Adapters.Kubernetes;
using CodeNOW.Cli.DataPlane.Install;
using CodeNOW.Cli.Tests.TestDoubles.Kubernetes;
using k8s.Models;

namespace CodeNOW.Cli.Tests.DataPlane.Install;

public class InstallServiceTests
{
    private const string Ns = "cn-data-plane-system";
    private const string Controller = "cn-dp-update-controller";

    private readonly FakeInstallKubernetesClient fake = new();
    private readonly InstallService service = new(new OperatorInstallationDetector());

    private static InstallConfig Config(Action<JsonObject>? tweak = null)
        => InstallConfigParser.Parse(InstallConfigParserTests.Json(tweak));

    private Task<InstallResult> Install(InstallConfig? config = null, bool recover = false)
        => service.InstallAsync(fake, config ?? Config(), recover);

    private static string Decode(byte[] data) => Encoding.UTF8.GetString(data);

    private V1CronJob CronJob(string ns = Ns) => fake.Stored<V1CronJob>(ns, Controller)!;

    private static V1Container ControllerContainer(V1CronJob cronJob)
        => cronJob.Spec.JobTemplate.Spec.Template.Spec.Containers.Single();

    private JsonObject StoredConfigJson(string ns = Ns)
        => JsonNode.Parse(fake.Stored<V1ConfigMap>(ns, "cn-dp-update-controller-config")!.Data["config.json"])!.AsObject();

    // ---- fresh installation ------------------------------------------------------------------

    [Fact]
    public async Task Fresh_install_uses_default_namespace_and_registry_and_enables_the_cronjob_with_latest()
    {
        var result = await Install();

        Assert.Equal(Ns, result.Namespace);
        var container = ControllerContainer(CronJob());
        Assert.Equal("codenow-codenow-releases.jfrog.io/codenow/data-plane-update-controller:latest", container.Image);
        Assert.Equal("Always", container.ImagePullPolicy);
        Assert.Equal("codenow-codenow-releases.jfrog.io", StoredConfigJson()["containerRegistryHostname"]!.GetValue<string>());
    }

    [Fact]
    public async Task Fresh_install_creates_the_namespace_then_cn_dp_identity_before_any_other_resource()
    {
        await Install();

        var creates = fake.Calls.Where(c => c.Operation == "create").ToList();
        Assert.Equal(InstallObjectKind.Namespace, creates[0].Kind);
        Assert.Equal("cn-dp-identity", creates[1].Name);
        Assert.Equal(InstallObjectKind.ConfigMap, creates[1].Kind);
    }

    [Fact]
    public async Task The_cronjob_is_created_after_all_prerequisites()
    {
        await Install();

        var mutations = fake.Mutations.ToList();
        Assert.Equal(InstallObjectKind.CronJob, mutations[^1].Kind);
        foreach (var kind in new[]
                 {
                     InstallObjectKind.ServiceAccount, InstallObjectKind.Role, InstallObjectKind.ClusterRole,
                     InstallObjectKind.RoleBinding, InstallObjectKind.ClusterRoleBinding
                 })
        {
            Assert.Contains(mutations.Take(mutations.Count - 1), c => c.Kind == kind);
        }

        Assert.Contains(mutations.Take(mutations.Count - 1), c => c.Name == "cn-dp-authorization");
        Assert.Contains(mutations.Take(mutations.Count - 1), c => c.Name == "cn-dp-update-controller-config");
        Assert.Contains(mutations.Take(mutations.Count - 1), c => c.Name == "cn-system-image-pull-secret");
    }

    [Fact]
    public async Task Exactly_one_cronjob_is_created_and_no_other_workload()
    {
        await Install();

        Assert.Single(fake.Calls, c => c.Operation == "create" && c.Kind == InstallObjectKind.CronJob);
        Assert.DoesNotContain(fake.Calls, c => c.Operation == "create" && c.Kind == InstallObjectKind.Deployment);
    }

    [Fact]
    public async Task Supplied_namespace_holds_every_namespaced_resource_and_the_cluster_rolebinding_targets_it()
    {
        await Install(Config(o => o["namespaceName"] = "custom-ns"));

        foreach (var call in fake.Mutations.Where(c => c.Kind is not (InstallObjectKind.Namespace or InstallObjectKind.ClusterRole or InstallObjectKind.ClusterRoleBinding)))
            Assert.Equal("custom-ns", call.Namespace);

        Assert.Contains(fake.Calls, c => c.Operation == "create" && c.Kind == InstallObjectKind.Namespace && c.Name == "custom-ns");
        var crb = fake.Stored<V1ClusterRoleBinding>(null, Controller)!;
        Assert.Equal("custom-ns", crb.Subjects.Single().NamespaceProperty);
        Assert.Equal(Controller, crb.Subjects.Single().Name);
        Assert.Equal("ServiceAccount", crb.Subjects.Single().Kind);
    }

    [Fact]
    public async Task An_existing_namespace_is_reused_without_create_or_relabelling()
    {
        fake.Seed(new V1Namespace
        {
            ApiVersion = "v1", Kind = "Namespace",
            Metadata = new V1ObjectMeta { Name = Ns, Labels = new Dictionary<string, string> { ["team"] = "x" } }
        });

        await Install();

        Assert.DoesNotContain(fake.Mutations, c => c.Kind == InstallObjectKind.Namespace);
        Assert.Equal(["team"], fake.Stored<V1Namespace>(null, Ns)!.Metadata.Labels.Keys);
    }

    [Fact]
    public async Task Installation_never_touches_kube_system_or_resources_owned_by_the_controller()
    {
        await Install();

        Assert.DoesNotContain(fake.Calls, c => c.Namespace == "kube-system" || c.Name == "kube-system");
        var names = new[] { "cn-dp-status", "cn-dp-pulumi-state", "cn-dp-pulumi-passphrase", "cn-dp-deployer", "cn-dp-npmrc", "cn-dp-deployer-secrets" };
        Assert.DoesNotContain(fake.Calls, c => names.Contains(c.Name));
    }

    [Fact]
    public async Task Installation_makes_no_extra_job_or_registry_or_control_plane_interaction()
    {
        await Install();

        // The install client has no Job, registry or HTTP surface; the only workload kind written is the CronJob.
        Assert.All(fake.Mutations.Where(c => c.Kind == InstallObjectKind.CronJob), c => Assert.Equal(Controller, c.Name));
    }

    // ---- persisted configuration -------------------------------------------------------------

    [Fact]
    public async Task Controller_configuration_holds_url_pull_secret_and_effective_registry()
    {
        await Install(Config(o =>
        {
            o["containerRegistryHostname"] = "registry.example";
            o["controlPlaneUrl"] = "https://cloud.codenow.com/prefix";
        }));

        var json = StoredConfigJson();
        Assert.Equal(["controlPlaneUrl", "imagePullSecret", "containerRegistryHostname", "installationRevision"], json.Select(p => p.Key));
        Assert.Matches("^sha256:[0-9a-f]{64}$", json["installationRevision"]!.GetValue<string>());
        Assert.Equal("https://cloud.codenow.com/prefix", json["controlPlaneUrl"]!.GetValue<string>());
        Assert.Equal("cn-system-image-pull-secret", json["imagePullSecret"]!.GetValue<string>());
        Assert.Equal("registry.example", json["containerRegistryHostname"]!.GetValue<string>());
    }

    [Fact]
    public async Task Configuration_with_a_supplied_pull_secret_records_its_name()
    {
        SeedUserPullSecret("mine");

        await Install(Config(o =>
        {
            o.Remove("containerRegistry");
            o["imagePullSecret"] = "mine";
        }));

        Assert.Equal("mine", StoredConfigJson()["imagePullSecret"]!.GetValue<string>());
        Assert.Equal("mine", CronJob().Spec.JobTemplate.Spec.Template.Spec.ImagePullSecrets.Single().Name);
    }

    [Fact]
    public async Task Configuration_never_contains_token_uuid_or_runtime_overrides()
    {
        await Install(Config(o => o["authorizationToken"] = "super-secret-token"));

        var raw = fake.Stored<V1ConfigMap>(Ns, "cn-dp-update-controller-config")!.Data["config.json"];
        Assert.DoesNotContain("super-secret-token", raw);
        Assert.DoesNotContain(fake.Stored<V1ConfigMap>(Ns, "cn-dp-identity")!.Data["clusterInstanceId"], raw);
        foreach (var key in new[] { "deploymentStartupTimeoutSeconds", "deploymentExecutionTimeoutSeconds", "deploymentMaxAttempts", "deploymentRetryBaseDelaySeconds", "testingRunLimitSeconds", "testingDesiredStatePollSeconds" })
            Assert.DoesNotContain(key, raw);
    }

    [Fact]
    public async Task Proxy_is_persisted_in_the_configuration_without_credentials()
    {
        await Install(Config(o => o["httpProxy"] = new JsonObject { ["hostname"] = "proxy.corp", ["port"] = 3128, ["noProxyHostnames"] = "a,b" }));

        var proxy = StoredConfigJson()["httpProxy"]!.AsObject();
        Assert.Equal("proxy.corp", proxy["hostname"]!.GetValue<string>());
        Assert.Equal(3128, proxy["port"]!.GetValue<int>());
        Assert.Equal("a,b", proxy["noProxyHostnames"]!.GetValue<string>());
    }

    [Fact]
    public async Task Identity_and_authorization_are_stored_in_separate_resources()
    {
        var result = await Install(Config(o => o["authorizationToken"] = "tok-xyz"));

        Assert.Equal(result.ClusterInstanceId, fake.Stored<V1ConfigMap>(Ns, "cn-dp-identity")!.Data["clusterInstanceId"]);
        Assert.True(Guid.TryParseExact(result.ClusterInstanceId, "D", out _));
        var auth = fake.Stored<V1Secret>(Ns, "cn-dp-authorization")!;
        Assert.Equal("tok-xyz", Decode(auth.Data["token"]));
    }

    [Fact]
    public async Task Installer_created_pull_secret_is_dockerconfigjson_for_the_effective_registry()
    {
        await Install(Config(o => o["containerRegistryHostname"] = "registry.example:5000"));

        var secret = fake.Stored<V1Secret>(Ns, "cn-system-image-pull-secret")!;
        Assert.Equal("kubernetes.io/dockerconfigjson", secret.Type);
        var auths = JsonNode.Parse(Decode(secret.Data[".dockerconfigjson"]))!["auths"]!.AsObject();
        var entry = auths["registry.example:5000"]!;
        Assert.Equal("user", entry["username"]!.GetValue<string>());
        Assert.Equal("pass", entry["password"]!.GetValue<string>());
    }

    [Fact]
    public async Task An_existing_supplied_pull_secret_is_verified_and_never_changed()
    {
        SeedUserPullSecret("mine");
        var before = fake.Calls.Count;

        await Install(Config(o =>
        {
            o.Remove("containerRegistry");
            o["imagePullSecret"] = "mine";
        }));

        Assert.DoesNotContain(fake.Mutations, c => c.Name == "mine");
        Assert.DoesNotContain(fake.Mutations, c => c.Name == "cn-system-image-pull-secret");
        Assert.True(fake.Calls.Count > before);
        Assert.Equal("kubernetes.io/dockerconfigjson", fake.Stored<V1Secret>(Ns, "mine")!.Type);
    }

    // ---- CronJob -----------------------------------------------------------------------------

    [Fact]
    public async Task Cronjob_carries_every_specified_setting()
    {
        await Install();

        var cronJob = CronJob();
        var job = cronJob.Spec.JobTemplate.Spec;
        var pod = job.Template.Spec;
        var container = pod.Containers.Single();

        Assert.Equal("*/5 * * * *", cronJob.Spec.Schedule);
        Assert.Equal("Forbid", cronJob.Spec.ConcurrencyPolicy);
        Assert.Equal(1, cronJob.Spec.SuccessfulJobsHistoryLimit);
        Assert.Equal(3, cronJob.Spec.FailedJobsHistoryLimit);
        Assert.Equal(0, job.BackoffLimit);
        Assert.Null(job.TtlSecondsAfterFinished);
        Assert.Equal(900, job.ActiveDeadlineSeconds);
        Assert.Equal("Never", pod.RestartPolicy);
        Assert.Equal(30, pod.TerminationGracePeriodSeconds);
        Assert.Equal(Controller, pod.ServiceAccountName);
        Assert.Equal("update-controller", container.Name);

        Assert.Equal(1000, pod.SecurityContext.RunAsUser);
        Assert.Equal(1000, pod.SecurityContext.RunAsGroup);
        Assert.Equal(1000, pod.SecurityContext.FsGroup);
        Assert.True(pod.SecurityContext.RunAsNonRoot);
        Assert.Equal("RuntimeDefault", pod.SecurityContext.SeccompProfile.Type);
        Assert.False(container.SecurityContext.AllowPrivilegeEscalation);
        Assert.Equal(["ALL"], container.SecurityContext.Capabilities.Drop);

        Assert.Equal("100m", container.Resources.Requests["cpu"].ToString());
        Assert.Equal("500m", container.Resources.Limits["cpu"].ToString());
        Assert.Equal("128Mi", container.Resources.Requests["memory"].ToString());
        Assert.Equal("256Mi", container.Resources.Limits["memory"].ToString());

        Assert.Null(pod.NodeSelector);
        Assert.Null(pod.NodeName);
        Assert.Null(pod.Affinity);
        Assert.Null(pod.TopologySpreadConstraints);
        Assert.Equal("cn-system-image-pull-secret", pod.ImagePullSecrets.Single().Name);
    }

    [Fact]
    public async Task Omitted_proxy_adds_no_explicit_overrides()
    {
        await Install();

        Assert.True(ControllerContainer(CronJob()).Env is null or { Count: 0 });
    }

    [Fact]
    public async Task Proxy_sets_http_https_and_no_proxy_in_the_cronjob()
    {
        await Install(Config(o => o["httpProxy"] = new JsonObject { ["hostname"] = "proxy.corp", ["port"] = 3128, ["noProxyHostnames"] = "localhost,.svc" }));

        var env = ControllerContainer(CronJob()).Env.ToDictionary(e => e.Name, e => e.Value);
        Assert.Equal("http://proxy.corp:3128", env["HTTP_PROXY"]);
        Assert.Equal("http://proxy.corp:3128", env["HTTPS_PROXY"]);
        Assert.Equal("localhost,.svc", env["NO_PROXY"]);
    }

    [Fact]
    public async Task Proxy_without_bypass_list_sets_an_empty_no_proxy()
    {
        await Install(Config(o => o["httpProxy"] = new JsonObject { ["hostname"] = "fd00::1", ["port"] = 8080 }));

        var env = ControllerContainer(CronJob()).Env.ToDictionary(e => e.Name, e => e.Value);
        Assert.Equal("http://[fd00::1]:8080", env["HTTP_PROXY"]);
        Assert.Equal("http://[fd00::1]:8080", env["HTTPS_PROXY"]);
        Assert.True(env.ContainsKey("NO_PROXY"));
        Assert.True(string.IsNullOrEmpty(env["NO_PROXY"]));
    }

    // ---- labels ------------------------------------------------------------------------------

    private static void AssertLabels(IDictionary<string, string> labels, string uuid, string name, string? component, bool managedBy = true)
    {
        Assert.Equal("codenow-data-plane", labels["app.kubernetes.io/part-of"]);
        Assert.Equal(uuid, labels["app.kubernetes.io/instance"]);
        Assert.Equal(name, labels["app.kubernetes.io/name"]);
        if (component is null)
            Assert.False(labels.ContainsKey("app.kubernetes.io/component"));
        else
            Assert.Equal(component, labels["app.kubernetes.io/component"]);
        if (managedBy)
            Assert.Equal("cn-cli", labels["app.kubernetes.io/managed-by"]);
    }

    [Fact]
    public async Task Controller_resources_carry_the_controller_labels()
    {
        var uuid = (await Install()).ClusterInstanceId;

        AssertLabels(CronJob().Metadata.Labels, uuid, Controller, "update-controller");
        AssertLabels(fake.Stored<V1ServiceAccount>(Ns, Controller)!.Metadata.Labels, uuid, Controller, "update-controller");
        AssertLabels(fake.Stored<V1Role>(Ns, Controller)!.Metadata.Labels, uuid, Controller, "update-controller");
        AssertLabels(fake.Stored<V1RoleBinding>(Ns, Controller)!.Metadata.Labels, uuid, Controller, "update-controller");
        AssertLabels(fake.Stored<V1ClusterRole>(null, Controller)!.Metadata.Labels, uuid, Controller, "update-controller");
        AssertLabels(fake.Stored<V1ClusterRoleBinding>(null, Controller)!.Metadata.Labels, uuid, Controller, "update-controller");
        AssertLabels(fake.Stored<V1ConfigMap>(Ns, "cn-dp-update-controller-config")!.Metadata.Labels, uuid, Controller, "update-controller");
    }

    [Fact]
    public async Task Shared_resources_carry_the_shared_labels_without_component()
    {
        var uuid = (await Install()).ClusterInstanceId;

        AssertLabels(fake.Stored<V1ConfigMap>(Ns, "cn-dp-identity")!.Metadata.Labels, uuid, "cn-data-plane", null);
        AssertLabels(fake.Stored<V1Secret>(Ns, "cn-dp-authorization")!.Metadata.Labels, uuid, "cn-data-plane", null);
        AssertLabels(fake.Stored<V1Secret>(Ns, "cn-system-image-pull-secret")!.Metadata.Labels, uuid, "cn-data-plane", null);
    }

    [Fact]
    public async Task Cronjob_job_template_and_pod_template_carry_the_required_labels()
    {
        var uuid = (await Install()).ClusterInstanceId;

        var job = CronJob().Spec.JobTemplate;
        AssertLabels(job.Metadata.Labels, uuid, Controller, "update-controller", managedBy: false);
        AssertLabels(job.Spec.Template.Metadata.Labels, uuid, Controller, "update-controller", managedBy: false);
    }

    [Fact]
    public async Task Namespace_created_by_the_installer_is_not_labelled_as_owned()
    {
        await Install();

        Assert.True(fake.Stored<V1Namespace>(null, Ns)!.Metadata.Labels is null or { Count: 0 });
    }

    // ---- RBAC --------------------------------------------------------------------------------

    private static IEnumerable<V1PolicyRule> RulesFor(IEnumerable<V1PolicyRule> rules, string group, string resource)
        => rules.Where(r => r.ApiGroups.Contains(group) && r.Resources.Contains(resource));

    private static HashSet<string> Verbs(IEnumerable<V1PolicyRule> rules, string group, string resource)
        => RulesFor(rules, group, resource).SelectMany(r => r.Verbs).ToHashSet();

    [Fact]
    public async Task Role_grants_exactly_the_operational_access_matrix()
    {
        await Install();
        var rules = fake.Stored<V1Role>(Ns, Controller)!.Rules;

        Assert.Equal(["get", "patch"], Verbs(rules, "batch", "cronjobs").Order());
        Assert.Equal(["create", "delete", "get", "list", "watch"], Verbs(rules, "batch", "jobs").Order());
        Assert.Equal(["list", "watch"], Verbs(rules, "", "pods").Order());
        Assert.Equal(["create", "delete", "get", "list", "patch", "watch"], Verbs(rules, "", "configmaps").Order());
        Assert.Equal(["create", "get"], Verbs(rules, "", "persistentvolumeclaims").Order());
        Assert.Equal(["create", "get", "patch"], Verbs(rules, "", "secrets").Order());
        Assert.Equal(["create", "get", "patch"], Verbs(rules, "", "serviceaccounts").Order());
        Assert.Equal(["create", "delete", "get", "list", "patch"], Verbs(rules, "rbac.authorization.k8s.io", "roles").Order());
        Assert.Equal(["create", "delete", "get", "list", "patch"], Verbs(rules, "rbac.authorization.k8s.io", "rolebindings").Order());
        Assert.DoesNotContain(rules, r => r.Resources.Contains("pods/log") || r.Resources.Contains("pods/exec"));
        Assert.DoesNotContain(rules, r => r.Verbs.Contains("escalate") || r.Verbs.Contains("bind") || r.Verbs.Contains("*"));
    }

    [Fact]
    public async Task Fixed_name_get_and_patch_rules_use_resource_names_and_create_is_separate()
    {
        await Install();
        var rules = fake.Stored<V1Role>(Ns, Controller)!.Rules;

        Assert.Equal([Controller], RulesFor(rules, "batch", "cronjobs").Single().ResourceNames);
        Assert.Equal(["cn-dp-pulumi-state"], RulesFor(rules, "", "persistentvolumeclaims").Single(r => r.Verbs.Contains("get")).ResourceNames);
        Assert.True(RulesFor(rules, "", "persistentvolumeclaims").Single(r => r.Verbs.Contains("create")).ResourceNames is null or { Count: 0 });

        var secretGet = RulesFor(rules, "", "secrets").Single(r => r.Verbs.Contains("get"));
        Assert.Equal(
            ["cn-dp-authorization", "cn-dp-deployer-secrets", "cn-dp-migrated-snapshot", "cn-dp-pulumi-passphrase"],
            secretGet.ResourceNames.Order());
        var secretPatch = RulesFor(rules, "", "secrets").Single(r => r.Verbs.Contains("patch"));
        Assert.Equal(["cn-dp-deployer-secrets", "cn-dp-migrated-snapshot"], secretPatch.ResourceNames.Order());
        Assert.All(RulesFor(rules, "", "secrets").Where(r => r.Verbs.Contains("create")), r =>
        {
            Assert.Equal(["create"], r.Verbs);
            Assert.True(r.ResourceNames is null or { Count: 0 });
        });

        var saGet = RulesFor(rules, "", "serviceaccounts").Single(r => r.Verbs.Contains("get"));
        Assert.Equal(["cn-dp-deployer"], saGet.ResourceNames);
        Assert.Equal(["get", "patch"], saGet.Verbs.Order());

        // Namespace-wide journal permissions are explicit, not name-restricted.
        Assert.True(RulesFor(rules, "", "configmaps").Single().ResourceNames is null or { Count: 0 });
        Assert.True(RulesFor(rules, "rbac.authorization.k8s.io", "roles").Single().ResourceNames is null or { Count: 0 });
    }

    [Fact]
    public async Task Cluster_role_provisions_deployer_cluster_rbac_by_name_and_holds_every_profile_rule()
    {
        await Install();
        var rules = fake.Stored<V1ClusterRole>(null, Controller)!.Rules;

        Assert.Equal(["create", "get", "patch"], Verbs(rules, "rbac.authorization.k8s.io", "clusterroles").Order());
        Assert.Equal(["create", "get", "patch"], Verbs(rules, "rbac.authorization.k8s.io", "clusterrolebindings").Order());
        var named = RulesFor(rules, "rbac.authorization.k8s.io", "clusterroles").Single(r => r.Verbs.Contains("get"));
        Assert.Equal(["cn-dp-deployer"], named.ResourceNames);
        Assert.Equal(["get", "patch"], named.Verbs.Order());

        // Every rule of the profile, resourceNames included.
        var profile = DeployerRbacProfile.LoadRules();
        Assert.Equal(4, profile.Count);
        foreach (var expected in profile)
        {
            Assert.Contains(rules, r =>
                r.ApiGroups.SequenceEqual(expected.ApiGroups) &&
                r.Resources.SequenceEqual(expected.Resources) &&
                r.Verbs.SequenceEqual(expected.Verbs) &&
                (r.ResourceNames ?? []).SequenceEqual(expected.ResourceNames ?? []));
        }
    }

    [Fact]
    public async Task Bindings_reference_the_matching_role_kinds_and_the_controller_service_account()
    {
        await Install();

        var rb = fake.Stored<V1RoleBinding>(Ns, Controller)!;
        Assert.Equal("Role", rb.RoleRef.Kind);
        Assert.Equal(Controller, rb.RoleRef.Name);
        Assert.Equal(Ns, rb.Subjects.Single().NamespaceProperty);
        var crb = fake.Stored<V1ClusterRoleBinding>(null, Controller)!;
        Assert.Equal("ClusterRole", crb.RoleRef.Kind);
        Assert.Equal(Controller, crb.RoleRef.Name);
        Assert.Equal(Ns, crb.Subjects.Single().NamespaceProperty);
    }

    [Fact]
    public void The_deployer_profile_copy_records_its_data_plane_source()
    {
        var source = DeployerRbacProfile.ReadSource();

        Assert.Contains("2.16.0", source);
        Assert.Contains("8814a7bb", source);
    }

    // ---- reruns, token replacement, recovery -------------------------------------------------

    [Fact]
    public async Task Ordinary_rerun_keeps_uuid_cronjob_image_and_stored_registry_when_hostname_is_omitted()
    {
        var first = await Install(Config(o => o["containerRegistryHostname"] = "registry.example"));
        PinCronJobImage("registry.example/codenow/data-plane-update-controller@sha256:abc");

        var second = await Install(Config());

        Assert.Equal(first.ClusterInstanceId, second.ClusterInstanceId);
        Assert.False(second.NewInstallation);
        Assert.Equal("registry.example/codenow/data-plane-update-controller@sha256:abc", ControllerContainer(CronJob()).Image);
        Assert.Equal("registry.example", StoredConfigJson()["containerRegistryHostname"]!.GetValue<string>());
        Assert.Equal(first.ClusterInstanceId, fake.Stored<V1ConfigMap>(Ns, "cn-dp-identity")!.Data["clusterInstanceId"]);
    }

    [Fact]
    public async Task Rerun_persists_an_explicit_registry_hostname_and_moves_the_cronjob_image_to_it()
    {
        await Install(Config(o => o["containerRegistryHostname"] = "registry.example"));

        await Install(Config(o => o["containerRegistryHostname"] = "other.example:5000"));

        Assert.Equal("other.example:5000", StoredConfigJson()["containerRegistryHostname"]!.GetValue<string>());
        Assert.Equal("other.example:5000/codenow/data-plane-update-controller:latest", ControllerContainer(CronJob()).Image);
        var auths = JsonNode.Parse(Decode(fake.Stored<V1Secret>(Ns, "cn-system-image-pull-secret")!.Data[".dockerconfigjson"]))!["auths"]!.AsObject();
        Assert.True(auths.ContainsKey("other.example:5000"));
    }

    [Fact]
    public async Task Rerun_without_stored_hostname_falls_back_to_the_default()
    {
        await Install();
        var stored = fake.Stored<V1ConfigMap>(Ns, "cn-dp-update-controller-config")!;
        stored.Data["config.json"] = """{"controlPlaneUrl":"https://x.example","imagePullSecret":"cn-system-image-pull-secret"}""";
        fake.Seed(stored);

        await Install();

        Assert.Equal("codenow-codenow-releases.jfrog.io", StoredConfigJson()["containerRegistryHostname"]!.GetValue<string>());
    }

    [Fact]
    public async Task Rerun_persists_the_supplied_control_plane_url_with_its_scheme()
    {
        await Install(Config(o => o["controlPlaneUrl"] = "https://one.example"));

        await Install(Config(o => o["controlPlaneUrl"] = "https://two.example:8443/p"));

        Assert.Equal("https://two.example:8443/p", StoredConfigJson()["controlPlaneUrl"]!.GetValue<string>());
    }

    [Fact]
    public async Task Rerun_without_http_proxy_removes_the_stored_one_everywhere()
    {
        await Install(Config(o => o["httpProxy"] = new JsonObject { ["hostname"] = "proxy.corp", ["port"] = 3128 }));
        Assert.True(StoredConfigJson().ContainsKey("httpProxy"));

        await Install(Config());

        Assert.False(StoredConfigJson().ContainsKey("httpProxy"));
        Assert.True(ControllerContainer(CronJob()).Env is null or { Count: 0 });
    }

    [Fact]
    public async Task Rerun_writes_config_json_from_the_current_inputs_and_drops_stored_overrides()
    {
        await Install();
        var stored = fake.Stored<V1ConfigMap>(Ns, "cn-dp-update-controller-config")!;
        stored.Data["config.json"] =
            """{"controlPlaneUrl":"https://x.example","imagePullSecret":"cn-system-image-pull-secret","containerRegistryHostname":"keep.example","deploymentMaxAttempts":9}""";
        fake.Seed(stored);

        await Install();

        var json = StoredConfigJson();
        Assert.False(json.ContainsKey("deploymentMaxAttempts"));
        Assert.Equal("keep.example", json["containerRegistryHostname"]!.GetValue<string>());
    }

    [Fact]
    public async Task Token_replacement_on_a_rerun_updates_only_the_token()
    {
        var first = await Install(Config(o => o["authorizationToken"] = "old-token"));
        var image = ControllerContainer(CronJob()).Image;
        var before = fake.Calls.Count;

        var second = await Install(Config(o => o["authorizationToken"] = "new-token"));

        Assert.Equal("new-token", Decode(fake.Stored<V1Secret>(Ns, "cn-dp-authorization")!.Data["token"]));
        Assert.Equal(first.ClusterInstanceId, second.ClusterInstanceId);
        Assert.Equal(first.ClusterInstanceId, fake.Stored<V1ConfigMap>(Ns, "cn-dp-identity")!.Data["clusterInstanceId"]);
        Assert.Equal(image, ControllerContainer(CronJob()).Image);
        var added = fake.Calls.Skip(before).ToList();
        Assert.DoesNotContain(added, c => c.Operation == "create");
    }

    [Fact]
    public async Task Recover_patches_the_cronjob_image_back_to_latest_with_always_and_nothing_else_resets()
    {
        var first = await Install(Config(o => o["containerRegistryHostname"] = "registry.example"));
        PinCronJobImage("registry.example/codenow/data-plane-update-controller:broken");
        var container = ControllerContainer(CronJob());
        container.ImagePullPolicy = "IfNotPresent";
        fake.Seed(CronJob().WithContainer(container));
        var before = fake.Calls.Count;

        var second = await Install(Config(o => o["containerRegistryHostname"] = "registry.example"), recover: true);

        var recovered = ControllerContainer(CronJob());
        Assert.Equal("registry.example/codenow/data-plane-update-controller:latest", recovered.Image);
        Assert.Equal("Always", recovered.ImagePullPolicy);
        Assert.True(second.Recovered);
        Assert.Equal(first.ClusterInstanceId, second.ClusterInstanceId);
        Assert.Equal(first.ClusterInstanceId, fake.Stored<V1ConfigMap>(Ns, "cn-dp-identity")!.Data["clusterInstanceId"]);
        Assert.Single(fake.Calls.Skip(before), c => c.Kind == InstallObjectKind.CronJob && c.Operation == "patch");
        Assert.DoesNotContain(fake.Calls.Skip(before), c => c.Operation == "create");
        Assert.DoesNotContain(fake.Calls, c => c.Name is "cn-dp-status" or "cn-dp-pulumi-passphrase" or "cn-dp-pulumi-state");
    }

    [Fact]
    public async Task Recover_uses_the_stored_registry_when_the_hostname_is_omitted()
    {
        await Install(Config(o => o["containerRegistryHostname"] = "registry.example"));
        PinCronJobImage("registry.example/codenow/data-plane-update-controller@sha256:abc");

        await Install(Config(), recover: true);

        Assert.Equal("registry.example/codenow/data-plane-update-controller:latest", ControllerContainer(CronJob()).Image);
    }

    // ---- installation revision ---------------------------------------------------------------
    // Expected values are literals computed independently of the production code (Python hashlib over
    // the length-prefixed inputs). On a fresh fake cluster the namespace, the identity and the
    // Installer-created pull Secret get resourceVersion 1, 2 and 3; a single seeded user Secret gets 1.

    private static string RevisionOf(FakeInstallKubernetesClient cluster)
        => JsonNode.Parse(cluster.Stored<V1ConfigMap>(Ns, "cn-dp-update-controller-config")!.Data["config.json"])!["installationRevision"]!
            .GetValue<string>();

    private string Revision() => RevisionOf(fake);

    private static async Task<string> FreshRevision(Action<JsonObject>? tweak = null, Action<FakeInstallKubernetesClient>? seed = null)
    {
        var cluster = new FakeInstallKubernetesClient();
        seed?.Invoke(cluster);
        await new InstallService(new OperatorInstallationDetector()).InstallAsync(cluster, Config(tweak), recover: false);
        return RevisionOf(cluster);
    }

    private static void SeedSecret(FakeInstallKubernetesClient cluster, string name, byte data = 1)
        => cluster.Seed(new V1Secret
        {
            ApiVersion = "v1", Kind = "Secret",
            Metadata = new V1ObjectMeta { Name = name, NamespaceProperty = Ns },
            Type = "kubernetes.io/dockerconfigjson",
            Data = new Dictionary<string, byte[]> { [".dockerconfigjson"] = [data] }
        });

    private static Action<JsonObject> UserSecret(string name, Action<JsonObject>? more = null) => o =>
    {
        o.Remove("containerRegistry");
        o["imagePullSecret"] = name;
        more?.Invoke(o);
    };

    [Fact]
    public async Task Revision_of_an_Installer_created_pull_secret_matches_the_specified_hash()
    {
        var revision = await FreshRevision(o => o["containerRegistryHostname"] = "registry.example");

        Assert.Equal("sha256:455f778689ae79de1c346614d685d2e33eb5d80924fda138a343b1967751122a", revision);
    }

    [Fact]
    public async Task Revision_of_a_customer_pull_secret_matches_the_specified_hash()
    {
        var revision = await FreshRevision(
            UserSecret("mine", o => o["containerRegistryHostname"] = "registry.example"),
            c => SeedSecret(c, "mine"));

        Assert.Equal("sha256:8570c6b272c6428be3ac50c4af1e66e3e38adf73bbd8beaef3ef473b7cc1e499", revision);
    }

    [Fact]
    public async Task Revision_covers_the_proxy_hostname_port_and_bypass_list_as_decimal_and_plain_text()
    {
        var revision = await FreshRevision(o =>
        {
            o["containerRegistryHostname"] = "registry.example";
            o["httpProxy"] = new JsonObject { ["hostname"] = "proxy.corp", ["port"] = 3128, ["noProxyHostnames"] = "a,b" };
        });

        Assert.Equal("sha256:62a2f3840bd854771c336e34935e0b0d093fb535578ac9b5d508345167b9f7a6", revision);
    }

    [Fact]
    public async Task Revision_of_a_registry_with_a_port_matches_the_specified_hash()
    {
        var revision = await FreshRevision(o => o["containerRegistryHostname"] = "registry.example:5000");

        Assert.Equal("sha256:070044a1ffdfb8bffe36f3536f144e73fbd4ee082c830a403cb34fc29f2e62d7", revision);
    }

    [Fact]
    public async Task Revision_uses_the_effective_default_registry_when_the_hostname_is_omitted()
    {
        Assert.Equal("sha256:55c8a4a15ea42891983ac40eb44d10a7d783a736c0f6366163ee5f2a56e546a9", await FreshRevision());
    }

    [Fact]
    public async Task Revision_changes_with_a_different_registry()
    {
        var one = await FreshRevision(o => o["containerRegistryHostname"] = "registry.example");
        var two = await FreshRevision(o => o["containerRegistryHostname"] = "other.example");

        Assert.NotEqual(one, two);
    }

    [Fact]
    public async Task Revision_changes_with_a_different_pull_secret_name()
    {
        var one = await FreshRevision(UserSecret("mine"), c => SeedSecret(c, "mine"));
        var two = await FreshRevision(UserSecret("other"), c => SeedSecret(c, "other"));

        Assert.NotEqual(one, two);
    }

    [Fact]
    public async Task Revision_changes_with_different_registry_credentials()
    {
        await Install(Config());
        var before = Revision();

        await Install(Config(o => o["containerRegistry"] = new JsonObject { ["username"] = "user", ["password"] = "rotated" }));

        Assert.NotEqual(before, Revision());
    }

    [Fact]
    public async Task Revision_changes_when_the_customer_rotates_the_credentials_in_their_own_secret()
    {
        SeedSecret(fake, "mine", data: 1);
        await Install(Config(UserSecret("mine")));
        var before = Revision();

        SeedSecret(fake, "mine", data: 2);
        await Install(Config(UserSecret("mine")));

        Assert.NotEqual(before, Revision());
    }

    [Fact]
    public async Task Revision_stays_when_the_customer_secret_is_untouched()
    {
        SeedSecret(fake, "mine");
        await Install(Config(UserSecret("mine")));
        var before = Revision();

        SeedSecret(fake, "mine");
        await Install(Config(UserSecret("mine")));

        Assert.Equal(before, Revision());
    }

    [Theory]
    [InlineData("hostname")]
    [InlineData("port")]
    [InlineData("noProxyHostnames")]
    [InlineData("removed")]
    public async Task Revision_changes_with_a_different_proxy(string change)
    {
        JsonObject Proxy() => new() { ["hostname"] = "proxy.corp", ["port"] = 3128, ["noProxyHostnames"] = "a,b" };
        await Install(Config(o => o["httpProxy"] = Proxy()));
        var before = Revision();

        await Install(Config(o =>
        {
            var proxy = Proxy();
            switch (change)
            {
                case "hostname": proxy["hostname"] = "proxy2.corp"; break;
                case "port": proxy["port"] = 3129; break;
                case "noProxyHostnames": proxy["noProxyHostnames"] = "a"; break;
            }

            if (change != "removed")
                o["httpProxy"] = proxy;
        }));

        Assert.NotEqual(before, Revision());
    }

    [Fact]
    public async Task Revision_stays_on_an_identical_rerun()
    {
        await Install();
        var before = Revision();

        await Install();

        Assert.Equal(before, Revision());
    }

    [Fact]
    public async Task Revision_stays_when_only_the_token_or_the_control_plane_url_changes()
    {
        await Install();
        var before = Revision();

        await Install(Config(o => o["authorizationToken"] = "another-token"));
        Assert.Equal(before, Revision());

        await Install(Config(o => o["controlPlaneUrl"] = "https://other.example"));
        Assert.Equal(before, Revision());
    }

    [Fact]
    public async Task Revision_stays_when_a_stored_timeout_override_differs()
    {
        await Install();
        var before = Revision();
        var stored = fake.Stored<V1ConfigMap>(Ns, "cn-dp-update-controller-config")!;
        stored.Data["config.json"] =
            """{"controlPlaneUrl":"https://cloud.codenow.com","imagePullSecret":"cn-system-image-pull-secret","containerRegistryHostname":"codenow-codenow-releases.jfrog.io","deploymentExecutionTimeoutSeconds":7200,"installationRevision":"sha256:old"}""";
        fake.Seed(stored);

        await Install();

        Assert.Equal(before, Revision());
    }

    [Fact]
    public async Task Revision_stores_neither_a_credential_nor_its_hash()
    {
        await Install(Config(o => o["containerRegistry"] = new JsonObject { ["username"] = "uniq-user", ["password"] = "uniq-pass" }));

        var raw = fake.Stored<V1ConfigMap>(Ns, "cn-dp-update-controller-config")!.Data["config.json"];
        Assert.DoesNotContain("uniq-user", raw);
        Assert.DoesNotContain("uniq-pass", raw);
        var auth = Convert.ToBase64String(Encoding.UTF8.GetBytes("uniq-user:uniq-pass"));
        Assert.DoesNotContain(auth, raw);
    }

    [Fact]
    public async Task The_pull_secret_is_written_before_the_configuration_that_carries_its_revision()
    {
        await Install();

        var mutations = fake.Mutations.ToList();
        Assert.True(
            mutations.FindIndex(c => c.Name == "cn-system-image-pull-secret") <
            mutations.FindIndex(c => c.Name == "cn-dp-update-controller-config"));
    }

    [Fact]
    public async Task The_fake_cluster_keeps_the_resource_version_of_a_write_that_changes_nothing()
    {
        await Install();
        var before = fake.ResourceVersion<V1Secret>(Ns, "cn-system-image-pull-secret");

        await Install();
        Assert.Equal(before, fake.ResourceVersion<V1Secret>(Ns, "cn-system-image-pull-secret"));

        await Install(Config(o => o["containerRegistry"] = new JsonObject { ["username"] = "user", ["password"] = "changed" }));
        Assert.NotEqual(before, fake.ResourceVersion<V1Secret>(Ns, "cn-system-image-pull-secret"));
    }

    // ---- CronJob image on a registry switch --------------------------------------------------

    private const string OldDigestImage = "old.example/codenow/data-plane-update-controller@sha256:abc";

    private async Task InstallWithPinnedImage(string image)
    {
        await Install(Config(o => o["containerRegistryHostname"] = "old.example"));
        PinCronJobImage(image);
    }

    [Fact]
    public async Task A_different_registry_moves_the_pinned_digest_image_and_the_pull_secret_in_one_cronjob_patch()
    {
        await InstallWithPinnedImage(OldDigestImage);
        SeedSecret(fake, "mine");
        var before = fake.Calls.Count;

        await Install(Config(UserSecret("mine", o => o["containerRegistryHostname"] = "registry.example:5000")));

        var pod = CronJob().Spec.JobTemplate.Spec.Template.Spec;
        Assert.Equal("registry.example:5000/codenow/data-plane-update-controller@sha256:abc", pod.Containers.Single().Image);
        Assert.Equal(["mine"], pod.ImagePullSecrets.Select(s => s.Name));
        Assert.Single(fake.Calls.Skip(before), c => c.Kind == InstallObjectKind.CronJob && c.Operation == "patch");
    }

    [Fact]
    public async Task An_omitted_hostname_preserves_the_pinned_image()
    {
        await InstallWithPinnedImage(OldDigestImage);

        await Install(Config());

        Assert.Equal(OldDigestImage, ControllerContainer(CronJob()).Image);
    }

    [Fact]
    public async Task A_hostname_equal_to_the_image_registry_preserves_the_pinned_image()
    {
        await InstallWithPinnedImage(OldDigestImage);

        await Install(Config(o => o["containerRegistryHostname"] = "old.example"));

        Assert.Equal(OldDigestImage, ControllerContainer(CronJob()).Image);
    }

    [Fact]
    public async Task The_hostname_is_compared_with_the_cronjob_image_not_with_the_stored_configuration()
    {
        // The stored configuration says registry.example, the CronJob image still points to old.example.
        await InstallWithPinnedImage(OldDigestImage);
        var stored = fake.Stored<V1ConfigMap>(Ns, "cn-dp-update-controller-config")!;
        stored.Data["config.json"] =
            """{"controlPlaneUrl":"https://cloud.codenow.com","imagePullSecret":"cn-system-image-pull-secret","containerRegistryHostname":"registry.example","installationRevision":"sha256:x"}""";
        fake.Seed(stored);

        await Install(Config(o => o["containerRegistryHostname"] = "registry.example"));

        Assert.Equal("registry.example/codenow/data-plane-update-controller@sha256:abc", ControllerContainer(CronJob()).Image);
    }

    [Fact]
    public async Task A_registry_with_a_port_replaces_only_host_and_port_and_keeps_a_tag()
    {
        await InstallWithPinnedImage("old.example:8443/codenow/data-plane-update-controller:broken");

        await Install(Config(o => o["containerRegistryHostname"] = "registry.example:5000"));

        Assert.Equal("registry.example:5000/codenow/data-plane-update-controller:broken", ControllerContainer(CronJob()).Image);
    }

    [Fact]
    public async Task The_same_host_with_a_different_port_is_a_different_registry()
    {
        await InstallWithPinnedImage("registry.example/codenow/data-plane-update-controller@sha256:abc");

        await Install(Config(o => o["containerRegistryHostname"] = "registry.example:5000"));

        Assert.Equal("registry.example:5000/codenow/data-plane-update-controller@sha256:abc", ControllerContainer(CronJob()).Image);
    }

    [Fact]
    public async Task A_hostname_equal_to_the_image_registry_with_a_port_preserves_the_image()
    {
        await InstallWithPinnedImage("registry.example:5000/codenow/data-plane-update-controller@sha256:abc");

        await Install(Config(o => o["containerRegistryHostname"] = "registry.example:5000"));

        Assert.Equal("registry.example:5000/codenow/data-plane-update-controller@sha256:abc", ControllerContainer(CronJob()).Image);
    }

    [Fact]
    public async Task Recover_with_a_different_registry_sets_latest_of_the_effective_registry()
    {
        await InstallWithPinnedImage(OldDigestImage);

        await Install(Config(o => o["containerRegistryHostname"] = "registry.example:5000"), recover: true);

        var container = ControllerContainer(CronJob());
        Assert.Equal("registry.example:5000/codenow/data-plane-update-controller:latest", container.Image);
        Assert.Equal("Always", container.ImagePullPolicy);
    }

    // ---- conflicts ---------------------------------------------------------------------------

    private void SeedUserPullSecret(string name, string type = "kubernetes.io/dockerconfigjson", bool withKey = true)
        => fake.Seed(new V1Secret
        {
            ApiVersion = "v1", Kind = "Secret",
            Metadata = new V1ObjectMeta { Name = name, NamespaceProperty = Ns },
            Type = type,
            Data = withKey ? new Dictionary<string, byte[]> { [".dockerconfigjson"] = [1] } : new Dictionary<string, byte[]>()
        });

    private void PinCronJobImage(string image)
    {
        var cronJob = CronJob();
        ControllerContainer(cronJob).Image = image;
        fake.Seed(cronJob);
    }

    private async Task AssertConflictWithoutMutation(Func<Task> action, string kind, string name)
    {
        var mutationsBefore = fake.Mutations.Count();
        var ex = await Assert.ThrowsAsync<InstallConflictException>(action);
        Assert.Equal(mutationsBefore, fake.Mutations.Count());
        Assert.Contains(kind, ex.Message);
        Assert.Contains(name, ex.Message);
    }

    private static void Disown(V1ObjectMeta meta, string how)
    {
        switch (how)
        {
            case "no-managed-by": meta.Labels.Remove("app.kubernetes.io/managed-by"); break;
            case "other-manager": meta.Labels["app.kubernetes.io/managed-by"] = "helm"; break;
            case "other-instance": meta.Labels["app.kubernetes.io/instance"] = Guid.NewGuid().ToString(); break;
            case "no-labels": meta.Labels = null; break;
        }
    }

    [Theory]
    [InlineData("ConfigMap", "cn-dp-update-controller-config")]
    [InlineData("Secret", "cn-dp-authorization")]
    [InlineData("Secret", "cn-system-image-pull-secret")]
    [InlineData("ServiceAccount", "cn-dp-update-controller")]
    [InlineData("Role", "cn-dp-update-controller")]
    [InlineData("ClusterRole", "cn-dp-update-controller")]
    [InlineData("RoleBinding", "cn-dp-update-controller")]
    [InlineData("ClusterRoleBinding", "cn-dp-update-controller")]
    [InlineData("CronJob", "cn-dp-update-controller")]
    [InlineData("ConfigMap", "cn-dp-identity")]
    public async Task An_object_failing_the_ownership_test_stops_the_installation_before_any_mutation(string kind, string name)
    {
        foreach (var how in new[] { "no-managed-by", "other-manager", "other-instance", "no-labels" })
        {
            var cluster = new FakeInstallKubernetesClient();
            var svc = new InstallService(new OperatorInstallationDetector());
            await svc.InstallAsync(cluster, Config(), recover: false);
            Tamper(cluster, kind, name, meta => Disown(meta, how));
            var before = cluster.Mutations.Count();

            var ex = await Assert.ThrowsAsync<InstallConflictException>(() => svc.InstallAsync(cluster, Config(), recover: false));

            Assert.Equal(before, cluster.Mutations.Count());
            Assert.Contains(kind, ex.Message);
            Assert.Contains(name, ex.Message);
        }
    }

    private static void Tamper(FakeInstallKubernetesClient cluster, string kind, string name, Action<V1ObjectMeta> change)
    {
        switch (kind)
        {
            case "ConfigMap": { var o = cluster.Stored<V1ConfigMap>(Ns, name)!; change(o.Metadata); cluster.Seed(o); break; }
            case "Secret": { var o = cluster.Stored<V1Secret>(Ns, name)!; change(o.Metadata); cluster.Seed(o); break; }
            case "ServiceAccount": { var o = cluster.Stored<V1ServiceAccount>(Ns, name)!; change(o.Metadata); cluster.Seed(o); break; }
            case "Role": { var o = cluster.Stored<V1Role>(Ns, name)!; change(o.Metadata); cluster.Seed(o); break; }
            case "RoleBinding": { var o = cluster.Stored<V1RoleBinding>(Ns, name)!; change(o.Metadata); cluster.Seed(o); break; }
            case "ClusterRole": { var o = cluster.Stored<V1ClusterRole>(null, name)!; change(o.Metadata); cluster.Seed(o); break; }
            case "ClusterRoleBinding": { var o = cluster.Stored<V1ClusterRoleBinding>(null, name)!; change(o.Metadata); cluster.Seed(o); break; }
            case "CronJob": { var o = cluster.Stored<V1CronJob>(Ns, name)!; change(o.Metadata); cluster.Seed(o); break; }
            default: throw new ArgumentException(kind);
        }
    }

    [Fact]
    public async Task Identity_without_a_cluster_instance_id_key_is_a_conflict()
    {
        await Install();
        var identity = fake.Stored<V1ConfigMap>(Ns, "cn-dp-identity")!;
        identity.Data.Clear();
        fake.Seed(identity);

        await AssertConflictWithoutMutation(() => Install(), "ConfigMap", "cn-dp-identity");
    }

    [Theory]
    [InlineData("not-a-uuid")]
    [InlineData("")]
    [InlineData("12345")]
    public async Task Identity_with_an_invalid_uuid_is_a_conflict_and_is_never_replaced(string value)
    {
        await Install();
        var identity = fake.Stored<V1ConfigMap>(Ns, "cn-dp-identity")!;
        identity.Data["clusterInstanceId"] = value;
        fake.Seed(identity);

        await AssertConflictWithoutMutation(() => Install(), "ConfigMap", "cn-dp-identity");
        Assert.Equal(value, fake.Stored<V1ConfigMap>(Ns, "cn-dp-identity")!.Data["clusterInstanceId"]);
    }

    [Fact]
    public async Task Identity_labelled_for_a_different_uuid_than_it_stores_is_a_conflict()
    {
        await Install();
        var identity = fake.Stored<V1ConfigMap>(Ns, "cn-dp-identity")!;
        identity.Data["clusterInstanceId"] = Guid.NewGuid().ToString();
        fake.Seed(identity);

        await AssertConflictWithoutMutation(() => Install(), "ConfigMap", "cn-dp-identity");
    }

    [Fact]
    public async Task Another_fixed_name_object_without_the_identity_is_a_conflict()
    {
        await Install();
        fake.Remove(InstallObjectKind.ConfigMap, Ns, "cn-dp-identity");

        await AssertConflictWithoutMutation(() => Install(), "ConfigMap", "cn-dp-update-controller-config");
    }

    [Fact]
    public async Task A_second_installation_in_another_namespace_collides_with_the_cluster_scoped_names()
    {
        await Install();

        var ex = await Assert.ThrowsAsync<InstallConflictException>(
            () => Install(Config(o => o["namespaceName"] = "second-ns")));

        Assert.Contains("ClusterRole", ex.Message);
        Assert.DoesNotContain(fake.Mutations, c => c.Namespace == "second-ns" && c.Kind != InstallObjectKind.Namespace);
    }

    [Fact]
    public async Task Pull_secret_created_from_credentials_of_the_wrong_type_is_a_conflict()
    {
        await Install();
        var secret = fake.Stored<V1Secret>(Ns, "cn-system-image-pull-secret")!;
        secret.Type = "Opaque";
        fake.Seed(secret);

        await AssertConflictWithoutMutation(() => Install(), "Secret", "cn-system-image-pull-secret");
    }

    [Fact]
    public async Task Supplied_pull_secret_that_is_absent_is_a_conflict()
        => await AssertConflictWithoutMutation(
            () => Install(Config(o => { o.Remove("containerRegistry"); o["imagePullSecret"] = "missing"; })),
            "Secret", "missing");

    [Fact]
    public async Task Supplied_pull_secret_of_the_wrong_type_is_a_conflict()
    {
        SeedUserPullSecret("mine", type: "Opaque");

        await AssertConflictWithoutMutation(
            () => Install(Config(o => { o.Remove("containerRegistry"); o["imagePullSecret"] = "mine"; })),
            "Secret", "mine");
    }

    [Fact]
    public async Task Supplied_pull_secret_without_the_dockerconfigjson_key_is_a_conflict()
    {
        SeedUserPullSecret("mine", withKey: false);

        await AssertConflictWithoutMutation(
            () => Install(Config(o => { o.Remove("containerRegistry"); o["imagePullSecret"] = "mine"; })),
            "Secret", "mine");
    }

    [Fact]
    public async Task Rolebinding_referencing_another_role_is_a_conflict()
    {
        await Install();
        var rb = fake.Stored<V1RoleBinding>(Ns, Controller)!;
        rb.RoleRef.Name = "other";
        fake.Seed(rb);

        await AssertConflictWithoutMutation(() => Install(), "RoleBinding", Controller);
    }

    [Fact]
    public async Task Rolebinding_with_a_role_ref_of_the_wrong_kind_is_a_conflict()
    {
        await Install();
        var rb = fake.Stored<V1RoleBinding>(Ns, Controller)!;
        rb.RoleRef.Kind = "ClusterRole";
        fake.Seed(rb);

        await AssertConflictWithoutMutation(() => Install(), "RoleBinding", Controller);
    }

    [Fact]
    public async Task Rolebinding_with_extra_or_foreign_subjects_is_a_conflict()
    {
        await Install();
        var rb = fake.Stored<V1RoleBinding>(Ns, Controller)!;
        rb.Subjects.Add(new Rbacv1Subject { Kind = "User", Name = "mallory", ApiGroup = "rbac.authorization.k8s.io" });
        fake.Seed(rb);

        await AssertConflictWithoutMutation(() => Install(), "RoleBinding", Controller);

        rb.Subjects.RemoveAt(1);
        rb.Subjects[0].NamespaceProperty = "elsewhere";
        fake.Seed(rb);

        await AssertConflictWithoutMutation(() => Install(), "RoleBinding", Controller);
    }

    [Fact]
    public async Task Cluster_rolebinding_referencing_another_cluster_role_is_a_conflict()
    {
        await Install();
        var crb = fake.Stored<V1ClusterRoleBinding>(null, Controller)!;
        crb.RoleRef.Name = "cluster-admin";
        fake.Seed(crb);

        await AssertConflictWithoutMutation(() => Install(), "ClusterRoleBinding", Controller);
    }

    [Fact]
    public async Task Cluster_rolebinding_with_the_service_account_in_another_namespace_is_a_conflict()
    {
        await Install();
        var crb = fake.Stored<V1ClusterRoleBinding>(null, Controller)!;
        crb.Subjects.Single().NamespaceProperty = "elsewhere";
        fake.Seed(crb);

        await AssertConflictWithoutMutation(() => Install(), "ClusterRoleBinding", Controller);
    }

    [Fact]
    public async Task Conflict_errors_name_kind_name_and_reason_but_no_secrets()
    {
        await Install(Config(o => o["authorizationToken"] = "very-secret"));
        var secret = fake.Stored<V1Secret>(Ns, "cn-dp-authorization")!;
        secret.Metadata.Labels["app.kubernetes.io/managed-by"] = "x";
        fake.Seed(secret);

        var ex = await Assert.ThrowsAsync<InstallConflictException>(() => Install(Config(o => o["authorizationToken"] = "very-secret")));

        Assert.Contains("Secret", ex.Message);
        Assert.Contains("cn-dp-authorization", ex.Message);
        Assert.Contains("not owned", ex.Message);
        Assert.DoesNotContain("very-secret", ex.Message);
    }

    [Fact]
    public async Task Every_fixed_name_object_is_read_before_the_first_create_or_patch()
    {
        await Install();
        fake.Calls.Clear();

        await Install();

        var firstMutation = fake.Calls.FindIndex(c => c.Operation is "create" or "patch");
        var readNames = fake.Calls.Take(firstMutation).Where(c => c.Operation == "get").Select(c => c.Name).ToHashSet();
        foreach (var name in new[] { Controller, "cn-dp-identity", "cn-dp-update-controller-config", "cn-dp-authorization", "cn-system-image-pull-secret" })
            Assert.Contains(name, readNames);
    }

    [Fact]
    public async Task A_conflict_found_in_any_object_leaves_earlier_independent_objects_untouched()
    {
        await Install();
        var cronJob = CronJob();
        cronJob.Metadata.Labels.Remove("app.kubernetes.io/managed-by");
        fake.Seed(cronJob);
        var callsBefore = fake.Calls.Count;

        await Assert.ThrowsAsync<InstallConflictException>(() => Install(Config(o => o["authorizationToken"] = "changed")));

        Assert.DoesNotContain(fake.Calls.Skip(callsBefore), c => c.Operation is "create" or "patch");
    }

    // ---- interrupted or concurrent installation ----------------------------------------------

    [Fact]
    public async Task Existing_valid_identity_after_an_interrupted_installation_is_reused()
    {
        var uuid = Guid.NewGuid().ToString();
        fake.Seed(new InstallResourceBuilder(Ns, uuid).Identity());

        var result = await Install();

        Assert.Equal(uuid, result.ClusterInstanceId);
        Assert.Equal(uuid, fake.Stored<V1ConfigMap>(Ns, "cn-dp-identity")!.Data["clusterInstanceId"]);
        AssertLabels(CronJob().Metadata.Labels, uuid, Controller, "update-controller");
        Assert.DoesNotContain(fake.Mutations, c => c.Name == "cn-dp-identity");
    }

    [Fact]
    public async Task Concurrent_identity_creation_adopts_the_winners_uuid()
    {
        var winner = Guid.NewGuid().ToString();
        fake.RaceOnCreate(new InstallResourceBuilder(Ns, winner).Identity());

        var result = await Install();

        Assert.Equal(winner, result.ClusterInstanceId);
        AssertLabels(fake.Stored<V1Secret>(Ns, "cn-dp-authorization")!.Metadata.Labels, winner, "cn-data-plane", null);
    }

    [Fact]
    public async Task Concurrent_identity_creation_with_an_invalid_winner_is_a_conflict()
    {
        var bad = new InstallResourceBuilder(Ns, Guid.NewGuid().ToString()).Identity();
        bad.Data["clusterInstanceId"] = "garbage";
        fake.RaceOnCreate(bad);

        await Assert.ThrowsAsync<InstallConflictException>(() => Install());
    }

    [Fact]
    public async Task Object_created_concurrently_by_the_same_installation_is_updated_not_rejected()
    {
        var uuid = Guid.NewGuid().ToString();
        fake.Seed(new InstallResourceBuilder(Ns, uuid).Identity());
        var concurrent = new InstallResourceBuilder(Ns, uuid).Authorization("stale");
        fake.RaceOnCreate(concurrent);
        // The racing object appears only when the Installer tries to create it, after its read phase.

        await Install(Config(o => o["authorizationToken"] = "fresh"));

        Assert.Equal("fresh", Decode(fake.Stored<V1Secret>(Ns, "cn-dp-authorization")!.Data["token"]));
    }

    [Fact]
    public async Task Object_created_concurrently_by_a_foreign_owner_is_a_conflict()
    {
        var uuid = Guid.NewGuid().ToString();
        fake.Seed(new InstallResourceBuilder(Ns, uuid).Identity());
        var foreign = new InstallResourceBuilder(Ns, Guid.NewGuid().ToString()).Authorization("theirs");
        fake.RaceOnCreate(foreign);

        var ex = await Assert.ThrowsAsync<InstallConflictException>(() => Install());

        Assert.Contains("cn-dp-authorization", ex.Message);
        Assert.Equal("theirs", Decode(fake.Stored<V1Secret>(Ns, "cn-dp-authorization")!.Data["token"]));
    }

    [Fact]
    public async Task Restore_into_an_empty_namespace_generates_a_new_uuid()
    {
        var first = await Install();
        var restoredCluster = new FakeInstallKubernetesClient();

        var restored = await service.InstallAsync(restoredCluster, Config(), recover: false);

        Assert.NotEqual(first.ClusterInstanceId, restored.ClusterInstanceId);
        Assert.True(restored.NewInstallation);
    }

    [Fact]
    public async Task Restore_with_the_original_identity_keeps_the_uuid()
    {
        var uuid = Guid.NewGuid().ToString();
        fake.Seed(new InstallResourceBuilder(Ns, uuid).Identity());

        Assert.Equal(uuid, (await Install()).ClusterInstanceId);
    }

    // ---- operator detection ------------------------------------------------------------------

    [Fact]
    public async Task Operator_deployment_in_the_target_namespace_stops_before_mutation_with_migration_guidance()
    {
        fake.SeedPlaceholder(InstallObjectKind.Deployment, Ns, "cn-pulumi-controller-manager");

        var ex = await Assert.ThrowsAsync<InstallException>(() => Install());

        Assert.Empty(fake.Mutations);
        Assert.Contains("operator-managed", ex.Message);
        Assert.Contains("migration", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("separate", ex.Message);
    }

    [Theory]
    [InlineData(InstallObjectKind.PulumiStack, "cn-data-plane")]
    [InlineData(InstallObjectKind.Secret, "cn-data-plane-config")]
    public async Task Other_operator_markers_in_the_target_namespace_stop_before_mutation(InstallObjectKind kind, string name)
    {
        fake.SeedPlaceholder(kind, Ns, name);

        await Assert.ThrowsAsync<InstallException>(() => Install());

        Assert.Empty(fake.Mutations);
    }

    [Fact]
    public async Task Operator_installation_in_another_namespace_does_not_block_installation()
    {
        fake.SeedPlaceholder(InstallObjectKind.Deployment, "elsewhere", "cn-pulumi-controller-manager");
        fake.SeedPlaceholder(InstallObjectKind.PulumiStack, "elsewhere", "cn-data-plane");

        await Install();

        Assert.NotNull(CronJob());
    }

    [Fact]
    public async Task Ordinary_reruns_of_the_new_model_remain_supported_with_the_detection_in_place()
    {
        await Install();

        await Install();
        await Install(Config(o => o["authorizationToken"] = "again"));

        Assert.Equal("again", Decode(fake.Stored<V1Secret>(Ns, "cn-dp-authorization")!.Data["token"]));
    }

    [Fact]
    public async Task Denied_detection_reads_stop_the_installation_before_mutation_with_the_missing_permission_named()
    {
        fake.DenyReads(InstallObjectKind.Deployment);

        var ex = await Assert.ThrowsAsync<InstallException>(() => Install());

        Assert.Empty(fake.Mutations);
        Assert.Contains("Deployment", ex.Message);
    }

    [Fact]
    public async Task Detection_reads_only_the_three_operator_objects_of_the_target_namespace()
    {
        await Install();

        var detection = fake.Calls.Where(c => c.Kind is InstallObjectKind.Deployment or InstallObjectKind.PulumiStack).ToList();
        Assert.All(detection, c => Assert.Equal(Ns, c.Namespace));
        Assert.Equal(["cn-data-plane", "cn-pulumi-controller-manager"], detection.Select(c => c.Name).Order());
    }
}

internal static class CronJobTestExtensions
{
    public static V1CronJob WithContainer(this V1CronJob cronJob, V1Container container)
    {
        cronJob.Spec.JobTemplate.Spec.Template.Spec.Containers = [container];
        return cronJob;
    }
}
