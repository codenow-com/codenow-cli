using CodeNOW.Cli.Adapters.Kubernetes;
using CodeNOW.Cli.DataPlane.Console.Supports;
using CodeNOW.Cli.DataPlane.Install;
using ConsoleAppFramework;
using Microsoft.Extensions.Logging;
using Spectre.Console;

namespace CodeNOW.Cli.DataPlane.Console.Commands;

/// <summary>
/// CLI command that installs the Controller-managed Data Plane.
/// </summary>
public class InstallCommand(
    ILogger<InstallCommand> logger,
    IInstallKubernetesClientFactory clientFactory,
    KubernetesConnectionOptions connectionOptions,
    InstallService installService,
    KubernetesConnectionGuard connectionGuard)
{
    /// <summary>
    /// Installs the Data Plane Update Controller (Controller-managed model) from a JSON configuration file.
    /// Unlike 'cn dp bootstrap' (operator model) it installs no Pulumi Operator, Git or NPM configuration.
    /// CLI success proves only the Controller setup: registration with the Control Plane and the Data Plane
    /// deployment happen asynchronously through the scheduled Controller runs, and 'cn dp dashboard' does not
    /// support this model. Rerun the command to update the configuration or replace the authorization token.
    /// </summary>
    /// <param name="config">Path to the installation configuration (schema: cn-data-plane-install.schema.json).</param>
    /// <param name="recover">Patches only the Controller CronJob image back to :latest with imagePullPolicy Always. Use it only after the previous Controller run is confirmed stopped; the CLI does not check that.</param>
    /// <returns>Process exit code.</returns>
    [Command("install")]
    public async Task<int> Install([HideDefaultValue] string config = "", bool recover = false)
    {
        if (string.IsNullOrWhiteSpace(config))
        {
            Print("Error: --config <path> is required.");
            return 1;
        }

        InstallConfig installConfig;
        try
        {
            installConfig = InstallConfigParser.ParseFile(config);
        }
        catch (InstallException ex)
        {
            Print($"Error: {ex.Message}");
            return 1;
        }

        if (!await connectionGuard.EnsureConnectedAsync())
            return 1;

        try
        {
            var client = clientFactory.Create(logger, connectionOptions);
            var result = await installService.InstallAsync(client, installConfig, recover);
            AnsiConsole.WriteLine(InstallGuidance.SuccessOutput(result));
            return 0;
        }
        catch (InstallException ex)
        {
            Print($"Error: {ex.Message}");
            return 1;
        }
    }

    private static void Print(string text) => AnsiConsole.MarkupLine($"[red]{Markup.Escape(text)}[/]");
}
