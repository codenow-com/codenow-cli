namespace CodeNOW.Cli.DataPlane.Services.Provisioning;

/// <summary>
/// Names the bootstrap step that is currently running, so Kubernetes API calls recorded
/// for <c>--show-permissions-only</c> can be attributed to the step that needs them.
/// </summary>
public static class BootstrapStep
{
    private static readonly AsyncLocal<string?> current = new();

    /// <summary>Name of the step running in the current async flow, if any.</summary>
    public static string? Current => current.Value;

    /// <summary>
    /// Starts <paramref name="start"/> with <paramref name="name"/> as the current step.
    /// Async work started inside keeps the step name for its whole lifetime.
    /// </summary>
    public static T Run<T>(string name, Func<T> start)
    {
        var previous = current.Value;
        current.Value = name;
        try
        {
            return start();
        }
        finally
        {
            current.Value = previous;
        }
    }
}
