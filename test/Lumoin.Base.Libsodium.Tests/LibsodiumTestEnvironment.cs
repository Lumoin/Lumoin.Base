using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lumoin.Base.Libsodium.Tests;

/// <summary>
/// Assembly-wide libsodium resolution hook (so one specific libsodium binary can be pointed at via
/// <c>LUMOIN_SODIUM_LIBRARY</c> ahead of the default probing) and the shared inconclusive-skip
/// helper other test classes call when a test needs the real native library.
/// </summary>
[TestClass]
public static class LibsodiumTestEnvironment
{
    /// <summary>
    /// Whether libsodium is available, probed at most once per process. LibsodiumCrypto's initialization
    /// gate is its beforefieldinit type initializer, so a failed sodium_init is sticky for the whole
    /// process, and the cached value avoids re-throwing through the type initializer on every
    /// RequireSodium call.
    /// </summary>
    private static Lazy<bool> IsAvailable { get; } = new(ProbeAvailability);


    /// <summary>Installs the libsodium import resolver on the assembly of the binding.</summary>
    [AssemblyInitialize]
    public static void Initialize(TestContext context)
    {
        NativeLibrary.SetDllImportResolver(typeof(LibsodiumCrypto).Assembly, ResolveLibsodium);
    }


    /// <summary>
    /// Resolves the "libsodium" module to the file LUMOIN_SODIUM_LIBRARY names, when that file exists.
    /// In every other case it returns 0, which falls through to the default probing (application
    /// directory, runtimes/&lt;rid&gt;/native package assets, OS loader paths), so an installed system
    /// library still works.
    /// </summary>
    private static nint ResolveLibsodium(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if(libraryName == "libsodium")
        {
            string? overridePath = Environment.GetEnvironmentVariable("LUMOIN_SODIUM_LIBRARY");
            if(!string.IsNullOrEmpty(overridePath) && File.Exists(overridePath) && NativeLibrary.TryLoad(overridePath, out nint handle))
            {
                return handle;
            }
        }

        return 0;
    }


    /// <summary>
    /// Marks the calling test inconclusive when libsodium is not available on this host.
    /// </summary>
    public static void RequireSodium()
    {
        if(!IsAvailable.Value)
        {
            Assert.Inconclusive("The libsodium native library is not available on this host. LUMOIN_SODIUM_LIBRARY names the libsodium binary the suite loads.");
        }
    }


    /// <summary>
    /// Probes whether the native library loads. GetVersionString is a P/Invoke that touches no library
    /// state, so an absent native library surfaces as DllNotFoundException, or as
    /// TypeInitializationException wrapping it when the runtime runs LibsodiumCrypto's beforefieldinit
    /// type initializer (sodium_init) first. EntryPointNotFoundException covers a resolver returning a
    /// library that is not libsodium.
    /// </summary>
    private static bool ProbeAvailability()
    {
        try
        {
            _ = LibsodiumCrypto.GetVersionString();
            return true;
        }
        catch(TypeInitializationException)
        {
            return false;
        }
        catch(DllNotFoundException)
        {
            return false;
        }
        catch(EntryPointNotFoundException)
        {
            return false;
        }
    }
}
