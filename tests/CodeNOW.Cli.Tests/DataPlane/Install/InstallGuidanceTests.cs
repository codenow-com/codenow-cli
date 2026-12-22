using CodeNOW.Cli.DataPlane.Install;

namespace CodeNOW.Cli.Tests.DataPlane.Install;

public class InstallGuidanceTests
{
    private static string Output(string ns = "my-ns", bool isNew = true, bool recovered = false)
        => InstallGuidance.SuccessOutput(new InstallResult(ns, Guid.NewGuid().ToString(), isNew, recovered));

    [Fact]
    public void Success_output_prints_kubectl_commands_for_the_actual_namespace()
    {
        var output = Output("tenant-dp");

        Assert.Contains("kubectl get cronjob cn-dp-update-controller -n tenant-dp", output);
        Assert.Contains("kubectl get jobs -n tenant-dp -l app.kubernetes.io/name=cn-dp-update-controller", output);
        Assert.Contains("kubectl get jobs -n tenant-dp -l app.kubernetes.io/name=cn-dp-deployer", output);
        Assert.Contains("kubectl get pods -n tenant-dp", output);
        Assert.Contains("kubectl logs -n tenant-dp -l app.kubernetes.io/name=cn-dp-update-controller", output);
        Assert.Contains("kubectl logs -n tenant-dp -l app.kubernetes.io/name=cn-dp-deployer", output);
        Assert.DoesNotContain("cn-data-plane-system", output);
    }

    [Fact]
    public void Success_output_states_that_setup_is_asynchronous_and_the_dashboard_is_unsupported()
    {
        var output = Output();

        Assert.Contains("only the Controller setup", output);
        Assert.Contains("asynchronously", output);
        Assert.Contains("cn dp dashboard", output);
        Assert.Contains("does not support", output);
    }

    [Fact]
    public void Success_output_reports_recovery_only_when_it_happened()
    {
        Assert.Contains(":latest", Output(recovered: true));
        Assert.DoesNotContain(":latest", Output(recovered: false));
    }
}
