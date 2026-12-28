namespace Lumoin.Base.Smoke;

/// <summary>
/// The checks particular to the browser host. The guarded and the locked native memory tiers do
/// not exist in a browser, so nothing of them is checked here; the pool's own answer to a native
/// rent without a backing is part of the shared checks.
/// </summary>
internal static partial class HostChecks
{
    /// <summary>Runs the checks of this host.</summary>
    /// <param name="run">The run the checks report to.</param>
    public static void Run(SmokeRun run)
    {
        run.Check("the host is a browser runtime", OperatingSystem.IsBrowser());
    }
}
