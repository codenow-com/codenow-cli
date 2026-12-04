using System.Text.Json.Nodes;
using CodeNOW.Cli.Adapters.Kubernetes;
using CodeNOW.Cli.DataPlane;
using CodeNOW.Cli.DataPlane.Models;
using CodeNOW.Cli.DataPlane.Services.Provisioning;
using k8s;
using k8s.Models;
using Xunit;

namespace CodeNOW.Cli.Tests.DataPlane.Services.Provisioning;

public class PulumiStackManifestBuilderTests
{
    [Theory]
    [InlineData(false, null)]
    [InlineData(false, "https://api.github.com")]
    [InlineData(true, "https://github.example.com/api/v3")]
    public void BuildStack_GithubAppPassesSecretsAndConfiguresGitAuth(bool flux, string? apiUrl)
    {
        var config = new OperatorConfig
        {
            Scm =
            {
                Url = "https://github.com/org/repo",
                AuthenticationMethod = ScmAuthenticationMethod.GitHubApp,
                GithubAppId = "123",
                GithubAppInstallationId = "456",
                GithubAppPrivateKey = "pem-content",
                GithubApiUrl = apiUrl
            },
            FluxCD = new FluxCDConfig { Enabled = flux }
        };
        var spec = BuildBuilder().BuildStack(config, "sa")["spec"]!;
        var secret = new DataPlaneConfigSecretBuilder().Build(config);
        var refs = spec["secretsRef"]!;
        foreach (var (key, value) in new[]
                 {
                     ("cn:scm.system.github.app.id", "123"),
                     ("cn:scm.system.github.app.installation.id", "456"),
                     ("cn:scm.system.github.app.private.key", "pem-content"),
                     ("cn:scm.system.github.api.url", apiUrl)
                 })
        {
            if (value is null)
            {
                Assert.Null(refs[key]);
                continue;
            }
            Assert.Equal("Secret", refs[key]!["type"]!.GetValue<string>());
            Assert.Equal(DataPlaneConstants.OperatorConfigSecretName,
                refs[key]!["secret"]!["name"]!.GetValue<string>());
            var secretKey = refs[key]!["secret"]!["key"]!.GetValue<string>();
            Assert.Equal(value, System.Text.Encoding.UTF8.GetString(secret.Data[secretKey]));
        }
        if (flux)
            Assert.Null(spec["gitAuth"]);
        else
        {
            var auth = spec["gitAuth"]!["githubApp"]!;
            Assert.Equal(DataPlaneConstants.DataPlaneConfigKeyScmGithubAppId, auth["appID"]!["secret"]!["key"]!.GetValue<string>());
            Assert.Equal(DataPlaneConstants.DataPlaneConfigKeyScmGithubAppInstallationId, auth["installationID"]!["secret"]!["key"]!.GetValue<string>());
            Assert.Equal(DataPlaneConstants.DataPlaneConfigKeyScmGithubAppPrivateKey, auth["privateKey"]!["secret"]!["key"]!.GetValue<string>());
            Assert.Equal("Secret", auth["privateKey"]!["type"]!.GetValue<string>());
        }
    }

    [Fact]
    public void BuildStack_UsesS3BackendWithAwsEnvRefs_WhenS3EnabledAndStateBackendMissing()
    {
        var builder = BuildBuilder();
        var config = BuildS3Config(stateBackend: null);

        var stack = builder.BuildStack(config, "sa");
        var spec = stack["spec"]!.AsObject();
        var envRefs = spec["envRefs"]!.AsObject();

        Assert.Equal("s3://bucket/pulumi/dev?region=us-east-1&endpoint=https://s3.example.com&s3ForcePathStyle=true", spec["backend"]!.GetValue<string>());
        Assert.NotNull(envRefs["AWS_ACCESS_KEY_ID"]);
        Assert.NotNull(envRefs["AWS_SECRET_ACCESS_KEY"]);
        Assert.DoesNotContain(GetVolumes(stack), node => node?["name"]?.GetValue<string>() == "pulumi-state");
    }

    [Fact]
    public void BuildStack_UsesS3Backend_WhenStateBackendS3()
    {
        var builder = BuildBuilder();
        var config = BuildS3Config(PulumiStateBackend.S3);

        var stack = builder.BuildStack(config, "sa");

        Assert.StartsWith("s3://bucket/pulumi/dev", stack["spec"]!.AsObject()["backend"]!.GetValue<string>());
    }

    [Fact]
    public void BuildStack_UsesFileBackendAndPassesS3Config_WhenS3EnabledAndStateBackendLocal()
    {
        var builder = BuildBuilder();
        var config = BuildS3Config(PulumiStateBackend.Local);

        var stack = builder.BuildStack(config, "sa");
        var spec = stack["spec"]!.AsObject();
        var envRefs = spec["envRefs"]!.AsObject();
        var secretsRef = spec["secretsRef"]!.AsObject();

        Assert.Equal($"file:///{PulumiStackManifestBuilder.PulumiStatePath}", spec["backend"]!.GetValue<string>());
        Assert.Null(envRefs["AWS_ACCESS_KEY_ID"]);
        Assert.Null(envRefs["AWS_SECRET_ACCESS_KEY"]);
        Assert.Contains(GetVolumes(stack), node => node?["name"]?.GetValue<string>() == "pulumi-state");
        AssertConfigSecretRef(secretsRef["cn:s3.enabled"]!.AsObject(), DataPlaneConstants.DataPlaneConfigKeyS3Enabled);
        AssertConfigSecretRef(secretsRef["cn:s3.storage.region"]!.AsObject(), DataPlaneConstants.DataPlaneConfigKeyS3StorageRegion);
        AssertConfigSecretRef(secretsRef["cn:s3.storage.access.key"]!.AsObject(), DataPlaneConstants.DataPlaneConfigKeyS3StorageAccessKey);
        AssertConfigSecretRef(secretsRef["cn:s3.storage.secret.key"]!.AsObject(), DataPlaneConstants.DataPlaneConfigKeyS3StorageSecretKey);
    }

    [Fact]
    public void BuildStack_UsesFileBackend_WhenS3DisabledEvenIfStateBackendS3()
    {
        var builder = BuildBuilder();
        var config = new OperatorConfig
        {
            Environment = { Name = "dev" },
            Kubernetes = { Namespaces = { System = { Name = "system" } } },
            Pulumi = { StateBackend = PulumiStateBackend.S3 }
        };

        var stack = builder.BuildStack(config, "sa");

        Assert.Equal($"file:///{PulumiStackManifestBuilder.PulumiStatePath}", stack["spec"]!.AsObject()["backend"]!.GetValue<string>());
    }

    [Fact]
    public void BuildStack_SetsUpdateParallelism()
    {
        var builder = BuildBuilder();
        var config = new OperatorConfig
        {
            Environment = { Name = "dev" },
            Kubernetes = { Namespaces = { System = { Name = "system" } } },
            Scm = { Url = "https://git.example.com/repo" }
        };

        var stack = builder.BuildStack(config, "sa");
        var updateSpec = stack["spec"]!.AsObject()["updateTemplate"]!.AsObject()["spec"]!.AsObject();

        Assert.Equal(4, DataPlaneConstants.PulumiUpdateParallelism);
        Assert.Equal(
            DataPlaneConstants.PulumiUpdateParallelism,
            updateSpec["parallel"]!.GetValue<int>());
    }

    [Fact]
    public void BuildStack_FluxcdEnabled_UsesFluxSourceAndOmitsScmFields()
    {
        var builder = BuildBuilder();
        var config = new OperatorConfig
        {
            Environment = { Name = "dev" },
            Kubernetes = { Namespaces = { System = { Name = "system" } } },
            Scm =
            {
                Url = "https://git.example.com/repo",
                AuthenticationMethod = ScmAuthenticationMethod.AccessToken,
                AccessToken = "token"
            },
            FluxCD = new FluxCDConfig
            {
                Enabled = true,
                InstallCrds = true
            }
        };

        var stack = builder.BuildStack(config, "sa");
        var spec = stack["spec"]!.AsObject();

        Assert.Null(spec["projectRepo"]);
        Assert.Null(spec["repoDir"]);
        Assert.Null(spec["resyncFrequencySeconds"]);
        Assert.Null(spec["branch"]);
        Assert.Null(spec["gitAuth"]);

        var fluxSource = spec["fluxSource"]!.AsObject();
        var sourceRef = fluxSource["sourceRef"]!.AsObject();
        Assert.Equal("source.toolkit.fluxcd.io/v1", sourceRef["apiVersion"]!.GetValue<string>());
        Assert.Equal("GitRepository", sourceRef["kind"]!.GetValue<string>());
        Assert.Equal(FluxCDProvisioner.FluxcdGitRepositoryName, sourceRef["name"]!.GetValue<string>());
        Assert.Equal("dev", fluxSource["dir"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BuildStack_AddsScmSystemUrlAndAuthMethodSecretRefs(bool fluxEnabled)
    {
        var builder = BuildBuilder();
        var config = new OperatorConfig
        {
            Environment = { Name = "dev" },
            Kubernetes = { Namespaces = { System = { Name = "system" } } },
            Scm =
            {
                Url = "https://git.example.com/repo",
                AuthenticationMethod = ScmAuthenticationMethod.AccessToken,
                AccessToken = "token"
            },
            FluxCD = new FluxCDConfig { Enabled = fluxEnabled }
        };

        var stack = builder.BuildStack(config, "sa");
        var secretsRef = stack["spec"]!.AsObject()["secretsRef"]!.AsObject();

        AssertConfigSecretRef(secretsRef["cn:scm.system.url"]!.AsObject(), DataPlaneConstants.DataPlaneConfigKeyScmSystemUrl);
        AssertConfigSecretRef(
            secretsRef["cn:scm.system.auth.method"]!.AsObject(),
            DataPlaneConstants.DataPlaneConfigKeyScmSystemAuthMethod);
    }

    private static void AssertConfigSecretRef(JsonObject secretRef, string key)
    {
        Assert.Equal("Secret", secretRef["type"]!.GetValue<string>());
        Assert.Equal(DataPlaneConstants.OperatorConfigSecretName, secretRef["secret"]!["name"]!.GetValue<string>());
        Assert.Equal(key, secretRef["secret"]!["key"]!.GetValue<string>());
    }

    [Fact]
    public void BuildStack_UsesFileBackendWhenS3Disabled()
    {
        var builder = BuildBuilder();
        var config = new OperatorConfig
        {
            Kubernetes = { Namespaces = { System = { Name = "system" } } }
        };

        var stack = builder.BuildStack(config, "sa");

        Assert.Equal($"file:///{PulumiStackManifestBuilder.PulumiStatePath}", stack["spec"]!.AsObject()["backend"]!.GetValue<string>());
    }

    [Fact]
    public void BuildStack_IncludesPulumiEnvRefs()
    {
        var builder = BuildBuilder();
        var config = new OperatorConfig
        {
            Kubernetes = { Namespaces = { System = { Name = "system" } } }
        };

        var stack = builder.BuildStack(config, "sa");
        var envRefs = stack["spec"]!.AsObject()["envRefs"]!.AsObject();

        Assert.NotNull(envRefs["HOME"]);
        Assert.NotNull(envRefs["PULUMI_CONFIG_PASSPHRASE"]);
    }

    [Fact]
    public void BuildPulumiStatePvc_AppliesBootstrapLabelsAndNamespace()
    {
        var builder = BuildBuilder();
        var config = new OperatorConfig
        {
            Kubernetes = { Namespaces = { System = { Name = "system" } } }
        };

        var pvc = builder.BuildPulumiStatePvc(config);

        Assert.Equal("system", pvc.Metadata?.NamespaceProperty);
        Assert.NotNull(pvc.Metadata?.Labels);
        foreach (var label in ProvisioningCommonTools.BootstrapLabels)
            Assert.Equal(label.Value, pvc.Metadata!.Labels![label.Key]);
    }

    [Fact]
    public void BuildStack_ConfiguresFetchContainerVolumesAndProxy()
    {
        var builder = BuildBuilder();
        var config = new OperatorConfig
        {
            Kubernetes = { Namespaces = { System = { Name = "system" } } },
            Security = { CustomCaBase64 = Convert.ToBase64String("CA"u8.ToArray()) },
            HttpProxy =
            {
                Enabled = true,
                Hostname = "proxy.example.com",
                Port = 3128,
                NoProxy = ".cluster.local"
            }
        };

        var stack = builder.BuildStack(config, "sa");
        var initContainers = stack["spec"]!
            .AsObject()["workspaceTemplate"]!.AsObject()["spec"]!.AsObject()["podTemplate"]!.AsObject()
            ["spec"]!.AsObject()["initContainers"]!.AsArray();
        var fetch = initContainers.First(node => node?["name"]?.GetValue<string>() == "fetch")!.AsObject();
        var volumeMounts = fetch["volumeMounts"]!.AsArray();

        Assert.Contains(volumeMounts, mount => mount?["name"]?.GetValue<string>() == "tmp");
        Assert.Contains(volumeMounts, mount => mount?["name"]?.GetValue<string>() == "ca-certificates");

        var env = fetch["env"]!.AsArray();
        Assert.Contains(env, node => node?["name"]?.GetValue<string>() == "HTTP_PROXY");
        Assert.Contains(env, node => node?["name"]?.GetValue<string>() == "HTTPS_PROXY");
        Assert.Contains(env, node => node?["name"]?.GetValue<string>() == "NO_PROXY");
    }

    [Fact]
    public void BuildStack_ConfiguresPulumiContainerCustomCaEnv()
    {
        var builder = BuildBuilder();
        var config = new OperatorConfig
        {
            Kubernetes = { Namespaces = { System = { Name = "system" } } },
            Security = { CustomCaBase64 = Convert.ToBase64String("CA"u8.ToArray()) }
        };

        var stack = builder.BuildStack(config, "sa");
        var podSpec = stack["spec"]!
            .AsObject()["workspaceTemplate"]!.AsObject()["spec"]!.AsObject()["podTemplate"]!.AsObject()
            ["spec"]!.AsObject();
        var containers = podSpec["containers"]!.AsArray();
        var pulumi = containers.First(node => node?["name"]?.GetValue<string>() == "pulumi")!.AsObject();
        var env = pulumi["env"]!.AsArray();

        Assert.Contains(env, node =>
            node?["name"]?.GetValue<string>() == "NODE_EXTRA_CA_CERTS" &&
            node?["value"]?.GetValue<string>() ==
            $"/etc/ssl/certs/{DataPlaneConstants.DataPlaneConfigKeyPkiCustomCaCert}");
    }

    [Fact]
    public void BuildStack_ConfiguresInstallPluginsContainer()
    {
        var builder = BuildBuilder();
        var config = new OperatorConfig
        {
            Kubernetes = { Namespaces = { System = { Name = "system" } } }
        };

        var stack = builder.BuildStack(config, "sa");
        var initContainers = stack["spec"]!
            .AsObject()["workspaceTemplate"]!.AsObject()["spec"]!.AsObject()["podTemplate"]!.AsObject()
            ["spec"]!.AsObject()["initContainers"]!.AsArray();
        var installPlugins = initContainers.First(node => node?["name"]?.GetValue<string>() == "install-plugins")!.AsObject();

        Assert.NotNull(installPlugins["command"]);
        var mounts = installPlugins["volumeMounts"]!.AsArray();
        Assert.Contains(mounts, mount => mount?["mountPath"]?.GetValue<string>() == PulumiStackManifestBuilder.PulumiHomePath);
    }

    [Fact]
    public void BuildStack_DisablesCheckpointBackupsByDefault()
    {
        var builder = BuildBuilder();
        var config = new OperatorConfig
        {
            Kubernetes = { Namespaces = { System = { Name = "system" } } }
        };

        var stack = builder.BuildStack(config, "sa");
        var envRefs = stack["spec"]!.AsObject()["envRefs"]!.AsObject();

        var backupsOff = envRefs["PULUMI_DIY_BACKEND_DISABLE_CHECKPOINT_BACKUPS"]!.AsObject();
        Assert.Equal("Literal", backupsOff["type"]!.GetValue<string>());
        Assert.Equal("true", backupsOff["literal"]!.AsObject()["value"]!.GetValue<string>());
    }

    [Fact]
    public void BuildStack_AddsHistoryPruneInitContainer_WhenS3Disabled()
    {
        var builder = BuildBuilder();
        var config = new OperatorConfig
        {
            Kubernetes = { Namespaces = { System = { Name = "system" } } }
        };

        var stack = builder.BuildStack(config, "sa");
        var workspaceSpec = stack["spec"]!.AsObject()["workspaceTemplate"]!.AsObject()["spec"]!.AsObject();
        var prune = GetInitContainers(stack)
            .First(node => node?["name"]?.GetValue<string>() == "prune-history")!.AsObject();

        // Reuses the pulumi runtime image rather than pulling a separate one.
        Assert.Equal(workspaceSpec["image"]!.GetValue<string>(), prune["image"]!.GetValue<string>());

        var security = prune["securityContext"]!.AsObject();
        Assert.True(security["readOnlyRootFilesystem"]!.GetValue<bool>());
        Assert.False(security["allowPrivilegeEscalation"]!.GetValue<bool>());

        // Only the history subdirectory is mounted, via subPath.
        var mount = prune["volumeMounts"]!.AsArray()
            .First(node => node?["name"]?.GetValue<string>() == "pulumi-state")!.AsObject();
        Assert.Equal("/history", mount["mountPath"]!.GetValue<string>());
        Assert.Equal(".pulumi/history", mount["subPath"]!.GetValue<string>());

        var command = prune["command"]!.AsArray();
        Assert.Equal("sh", command[0]!.GetValue<string>());
        Assert.Equal("-c", command[1]!.GetValue<string>());

        var script = command[2]!.GetValue<string>();
        // Keeps the newest N entries (tail starts at N+1).
        Assert.Contains($"tail -n +{DataPlaneConstants.PulumiStateHistoryRetainCount + 1}", script);
        // Removes both the .json files and their .attrs sidecars for each pruned entry.
        Assert.Contains(".history.json", script);
        Assert.Contains(".history.json.attrs", script);
        Assert.Contains(".checkpoint.json", script);
        Assert.Contains(".checkpoint.json.attrs", script);
    }

    [Fact]
    public void BuildStack_AddsHistoryPruneInitContainer_WhenS3EnabledAndStateBackendLocal()
    {
        var builder = BuildBuilder();
        var config = BuildS3Config(PulumiStateBackend.Local);

        var stack = builder.BuildStack(config, "sa");

        Assert.Contains(
            GetInitContainers(stack),
            node => node?["name"]?.GetValue<string>() == "prune-history");
    }

    [Fact]
    public void BuildStack_OmitsHistoryPruneInitContainer_WhenStateBackendS3()
    {
        var builder = BuildBuilder();
        var config = BuildS3Config(stateBackend: null);

        var stack = builder.BuildStack(config, "sa");

        Assert.DoesNotContain(
            GetInitContainers(stack),
            node => node?["name"]?.GetValue<string>() == "prune-history");
    }

    private static OperatorConfig BuildS3Config(PulumiStateBackend? stateBackend) => new()
    {
        Environment = { Name = "dev" },
        Kubernetes = { Namespaces = { System = { Name = "system" } } },
        Scm = { Url = "https://git.example.com/repo" },
        Pulumi = { StateBackend = stateBackend },
        S3 =
        {
            Enabled = true,
            AuthenticationMethod = S3AuthenticationMethod.AccessKeySecretKey,
            Url = "https://s3.example.com",
            Bucket = "bucket",
            Region = "us-east-1",
            AccessKey = "access",
            SecretKey = "secret"
        }
    };

    private static JsonArray GetVolumes(JsonObject stack) =>
        stack["spec"]!.AsObject()["workspaceTemplate"]!.AsObject()["spec"]!.AsObject()
            ["podTemplate"]!.AsObject()["spec"]!.AsObject()["volumes"]!.AsArray();

    private static JsonArray GetInitContainers(JsonObject stack) =>
        stack["spec"]!.AsObject()["workspaceTemplate"]!.AsObject()["spec"]!.AsObject()
            ["podTemplate"]!.AsObject()["spec"]!.AsObject()["initContainers"]!.AsArray();

    private static PulumiStackManifestBuilder BuildBuilder()
    {
        var operatorProvisioner = new FakePulumiOperatorProvisioner();
        var operatorInfoProvider = new FakeOperatorInfoProvider();
        return new PulumiStackManifestBuilder(operatorProvisioner, operatorInfoProvider);
    }

    private sealed class FakePulumiOperatorProvisioner : IPulumiOperatorProvisioner
    {
        public Task ApplyCrdManifestsAsync(IKubernetesClient client) => Task.CompletedTask;
        public Task ApplyRbacManifestsAsync(IKubernetesClient client, string targetNamespace) => Task.CompletedTask;
        public Task ApplyOperatorDeploymentAsync(IKubernetesClient client, OperatorConfig config) => Task.CompletedTask;
        public Task WaitForOperatorReadyAsync(IKubernetesClient client, string namespaceName, TimeSpan timeout) => Task.CompletedTask;
        public Task CreateDataPlaneConfigSecretAsync(IKubernetesClient client, OperatorConfig config) => Task.CompletedTask;
        public string GetOperatorImage(OperatorConfig config) => "operator-image";
        public List<IKubernetesObject<V1ObjectMeta>> BuildRbacResources(string targetNamespace) => [];
        public List<IKubernetesObject<V1ObjectMeta>> BuildOperatorDeploymentResources(OperatorConfig config) => [];
        public List<JsonObject> BuildCrdManifests() => [];
    }

    private sealed class FakeOperatorInfoProvider : IPulumiOperatorInfoProvider
    {
        public PulumiOperatorInfo GetInfo() => new("operator", "1.0.0", "runtime", "3.2.1", "plugins", "9.9.9");
    }
}
