namespace Lumoin.Base.Libsodium;

/// <summary>
/// The module name of the libsodium imports on iOS and Mac Catalyst.
/// </summary>
internal static partial class NativeMethods
{
    /// <summary>
    /// The libsodium module name handed to the .NET native library loader.
    /// </summary>
    /// <remarks>
    /// On iOS and Mac Catalyst libsodium is statically linked into the app binary (the packed
    /// xcframework, wired in by this package's buildTransitive NativeReference targets), and
    /// Apple platforms probe a named module only as a dynamic library. <c>__Internal</c> resolves
    /// these imports against the current program and feeds the toolchain's exported-symbols list,
    /// so they survive native linking.
    /// </remarks>
    private const string LibraryName = "__Internal";
}
