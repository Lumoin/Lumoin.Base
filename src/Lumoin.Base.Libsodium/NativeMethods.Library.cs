namespace Lumoin.Base.Libsodium;

/// <summary>
/// The module name of the libsodium imports on every target except iOS and Mac Catalyst.
/// </summary>
internal static partial class NativeMethods
{
    /// <summary>
    /// The libsodium module name handed to the .NET native library loader.
    /// </summary>
    private const string LibraryName = "libsodium";
}
