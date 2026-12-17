using System.Text;
using static CodeNOW.Cli.DataPlane.Install.InstallConstants;

namespace CodeNOW.Cli.DataPlane.Install;

/// <summary>
/// User-facing texts of <c>cn dp install</c> and the dashboard model check.
/// </summary>
public static class InstallGuidance
{
    /// <summary>The kubectl commands that inspect a Controller-managed installation in <paramref name="namespaceName"/>.</summary>
    public static IReadOnlyList<(string Purpose, string Command)> KubectlCommands(string namespaceName) =>
    [
        ("Controller CronJob",
            $"kubectl get cronjob {ControllerName} -n {namespaceName}"),
        ("Controller Jobs",
            $"kubectl get jobs -n {namespaceName} -l {NameLabel}={ControllerName}"),
        ("Deployment Jobs",
            $"kubectl get jobs -n {namespaceName} -l {NameLabel}={DeployerName}"),
        ("Pods",
            $"kubectl get pods -n {namespaceName} -l {PartOfLabel}={PartOfValue}"),
        ("Controller logs",
            $"kubectl logs -n {namespaceName} -l {NameLabel}={ControllerName} --tail=200"),
        ("Deployment Job logs",
            $"kubectl logs -n {namespaceName} -l {NameLabel}={DeployerName} --tail=200")
    ];

    /// <summary>The block of kubectl commands, one per line.</summary>
    public static string KubectlBlock(string namespaceName)
    {
        var builder = new StringBuilder();
        foreach (var (purpose, command) in KubectlCommands(namespaceName))
            builder.AppendLine($"  {purpose}: {command}");
        return builder.ToString().TrimEnd();
    }

    /// <summary>Success output of an installation run.</summary>
    public static string SuccessOutput(InstallResult result)
    {
        var builder = new StringBuilder();
        builder.AppendLine(result.NewInstallation
            ? $"Update Controller installed in namespace '{result.Namespace}'."
            : $"Update Controller installation in namespace '{result.Namespace}' updated.");
        if (result.Recovered)
            builder.AppendLine("The CronJob image was reset to :latest with imagePullPolicy Always.");
        builder.AppendLine();
        builder.AppendLine("This completed only the Controller setup. Binding the installation to the prepared Control Plane");
        builder.AppendLine("record and deploying the Data Plane happen asynchronously through the scheduled Controller runs");
        builder.AppendLine($"(schedule '{Schedule}'). Image pull or start failures show up in the Job and Pod status, not here.");
        builder.AppendLine();
        builder.AppendLine("'cn dp dashboard' does not support this installation model. Inspect it with kubectl:");
        builder.AppendLine(KubectlBlock(result.Namespace));
        return builder.ToString().TrimEnd();
    }

    /// <summary>Message of the dashboard when it targets a Controller-managed installation.</summary>
    public static string DashboardUnsupported(string namespaceName)
        => $"The installation in namespace '{namespaceName}' is managed by the Update Controller " +
           "(installed with 'cn dp install'). 'cn dp dashboard' supports only operator-managed installations " +
           "(installed with 'cn dp bootstrap') and does not support this model.\n" +
           "Inspect the installation with kubectl:\n" + KubectlBlock(namespaceName);

    /// <summary>Message when an operator-managed installation blocks installation.</summary>
    public static string OperatorInstallationFound(string namespaceName, string evidence)
        => $"Namespace '{namespaceName}' already holds an operator-managed Data Plane installation ({evidence}). " +
           "'cn dp install' does not take over an operator-managed installation, and nothing was changed. " +
           "Migration from the operator model needs a separate workflow that is not part of this release; " +
           "keep managing this installation with 'cn dp bootstrap'.";
}
