namespace Lumoin.Base.Smoke;

/// <summary>
/// Collects the outcome of one smoke run. Every check prints a PASS or FAIL line, and the failure
/// count becomes the process exit code, so a host that computes a wrong answer fails its job
/// without anything reading the output.
/// </summary>
/// <param name="host">The label of the host the checks run on, printed in the result line.</param>
internal sealed class SmokeRun(string host)
{
    /// <summary>The label of the host the checks run on.</summary>
    public string Host { get; } = host;

    /// <summary>The number of checks that held.</summary>
    public int Passed { get; private set; }

    /// <summary>The number of checks that did not hold, plus one for every section that threw.</summary>
    public int Failed { get; private set; }


    /// <summary>Records one check.</summary>
    /// <param name="name">What the check states.</param>
    /// <param name="hasPassed">Whether it held.</param>
    public void Check(string name, bool hasPassed)
    {
        if(hasPassed)
        {
            Passed++;
            Console.WriteLine($"PASS {name}");
        }
        else
        {
            Failed++;
            Console.WriteLine($"FAIL {name}");
        }
    }


    /// <summary>Prints a fact about the host that is recorded, not judged.</summary>
    /// <param name="message">The fact.</param>
    public static void Info(string message)
    {
        Console.WriteLine($"INFO {message}");
    }


    /// <summary>
    /// Runs one group of checks. An exception that escapes the group is one failure, and the groups
    /// after it still run, so one fault does not hide the state of the rest.
    /// </summary>
    /// <param name="name">The name of the group.</param>
    /// <param name="checks">The checks of the group.</param>
    public void Section(string name, Action<SmokeRun> checks)
    {
        Console.WriteLine($"SECTION {name}");
        try
        {
            checks(this);
        }
        catch(Exception ex)
        {
            Failed++;
            Console.WriteLine($"FAIL {name}: unhandled exception: {ex}");
        }
    }


    /// <summary>Reports whether <paramref name="action"/> throws <typeparamref name="TException"/>.</summary>
    /// <typeparam name="TException">The exception the action is expected to throw.</typeparam>
    /// <param name="action">The action to run.</param>
    /// <returns><see langword="true"/> when the action threw <typeparamref name="TException"/>.</returns>
    public static bool Throws<TException>(Action action) where TException : Exception
    {
        try
        {
            action();
        }
        catch(TException)
        {
            return true;
        }

        return false;
    }


    /// <summary>Prints the result line and returns the exit code.</summary>
    /// <returns>The number of failures.</returns>
    public int Complete()
    {
        Console.WriteLine(Failed == 0
            ? $"SMOKE-SUCCESS [{Host}]: {Passed} passed"
            : $"SMOKE-FAILURE [{Host}]: {Passed} passed, {Failed} failed");

        return Failed;
    }
}
