using CodeNOW.Cli.Adapters.Kubernetes;
using CodeNOW.Cli.DataPlane.Install;
using CodeNOW.Cli.Tests.TestDoubles.Kubernetes;
using k8s.Models;

namespace CodeNOW.Cli.Tests.DataPlane.Install;

public class DashboardModelDetectorTests
{
    private readonly FakeInstallKubernetesClient fake = new();

    private static V1CronJob Controller(string ns) => new()
    {
        ApiVersion = "batch/v1", Kind = "CronJob",
        Metadata = new V1ObjectMeta { Name = "cn-dp-update-controller", NamespaceProperty = ns }
    };

    [Fact]
    public async Task Namespace_with_the_controller_cronjob_is_controller_managed()
    {
        fake.Seed(Controller("cn-data-plane-system"));

        Assert.Equal(InstallationModel.ControllerManaged,
            await DashboardModelDetector.DetectAsync(fake, "cn-data-plane-system"));
    }

    [Fact]
    public async Task Namespace_with_only_the_identity_configmap_is_controller_managed()
    {
        fake.Seed(new InstallResourceBuilder("cn-data-plane-system", Guid.NewGuid().ToString()).Identity());

        Assert.Equal(InstallationModel.ControllerManaged,
            await DashboardModelDetector.DetectAsync(fake, "cn-data-plane-system"));
    }

    [Fact]
    public async Task Namespace_without_controller_objects_keeps_the_legacy_dashboard()
    {
        fake.SeedPlaceholder(InstallObjectKind.Deployment, "cn-data-plane-system", "cn-pulumi-controller-manager");

        Assert.Equal(InstallationModel.Legacy,
            await DashboardModelDetector.DetectAsync(fake, "cn-data-plane-system"));
    }

    [Fact]
    public async Task A_controller_installation_in_another_namespace_does_not_decide_for_the_targeted_one()
    {
        fake.Seed(Controller("other-ns"));

        Assert.Equal(InstallationModel.Legacy, await DashboardModelDetector.DetectAsync(fake, "cn-data-plane-system"));
        Assert.Equal(InstallationModel.ControllerManaged, await DashboardModelDetector.DetectAsync(fake, "other-ns"));
    }

    [Fact]
    public async Task Detection_reads_only_objects_of_the_targeted_namespace_and_never_the_operator_resources()
    {
        await DashboardModelDetector.DetectAsync(fake, "my-ns");

        Assert.All(fake.Calls, c => Assert.Equal("my-ns", c.Namespace));
        Assert.DoesNotContain(fake.Calls, c => c.Kind is InstallObjectKind.Deployment or InstallObjectKind.PulumiStack);
    }

    [Fact]
    public async Task Denied_cronjob_read_keeps_legacy_dashboard_compatibility()
    {
        fake.DenyReads(InstallObjectKind.CronJob);

        Assert.Equal(InstallationModel.Legacy, await DashboardModelDetector.DetectAsync(fake, "cn-data-plane-system"));
    }

    [Fact]
    public void Unsupported_model_message_states_the_limitation_and_namespace_aware_kubectl_commands()
    {
        var message = InstallGuidance.DashboardUnsupported("my-ns");

        Assert.Contains("does not support", message);
        Assert.Contains("kubectl get cronjob cn-dp-update-controller -n my-ns", message);
        Assert.Contains("kubectl get jobs -n my-ns", message);
        Assert.Contains("kubectl get pods -n my-ns", message);
        Assert.Contains("kubectl logs -n my-ns", message);
        Assert.DoesNotContain("cn-data-plane-system", message);
    }
}
