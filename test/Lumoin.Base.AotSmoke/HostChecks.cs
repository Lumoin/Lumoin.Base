using System.Buffers;
using System.Runtime.CompilerServices;
using Lumoin.Base.Libsodium;
using Lumoin.Base.MemoryProtection;

namespace Lumoin.Base.Smoke;

/// <summary>
/// The checks particular to the native AOT host: the program is ahead-of-time compiled, and the
/// two native memory tiers, libsodium's guarded allocations and the operating system's locked
/// pages, are each wired into the pool through the backing seam.
/// </summary>
internal static class HostChecks
{
    /// <summary>The label of this host.</summary>
    public static string Host => "native AOT";


    /// <summary>Runs the checks of this host.</summary>
    /// <param name="run">The run the checks report to.</param>
    public static void Run(SmokeRun run)
    {
        //A run of this project under the JIT, as dotnet run gives, fails here: the checks then
        //prove nothing about ahead-of-time compilation.
        run.Check("the program runs ahead-of-time compiled, with no dynamic code", !RuntimeFeature.IsDynamicCodeSupported && !RuntimeFeature.IsDynamicCodeCompiled);
        run.Check("the host is not a browser runtime", !OperatingSystem.IsBrowser());

        run.Check("libsodium guarded memory is available", SodiumBacking.IsAvailable);
        NativeTier(run, "libsodium guarded memory", SodiumBacking.Allocator);

        run.Check("locked memory is supported", MemoryProtectionBacking.IsSupported);
        NativeTier(run, "locked memory", MemoryProtectionBacking.Allocator);
    }


    /// <summary>Rents from a pool wired to <paramref name="backing"/> in both native rent modes.</summary>
    /// <param name="run">The run the checks report to.</param>
    /// <param name="name">The name of the tier in the check lines.</param>
    /// <param name="backing">The native backing under test.</param>
    private static void NativeTier(SmokeRun run, string name, NativeBackingAllocator backing)
    {
        foreach(NativeRentMode mode in (ReadOnlySpan<NativeRentMode>)[NativeRentMode.PerRentIsolated, NativeRentMode.ProtectedSlab])
        {
            using var pool = new BaseMemoryPool(nativeBacking: backing, nativeRentMode: mode);
            using IMemoryOwner<byte> first = pool.Rent(48, AllocationKind.Native);
            using IMemoryOwner<byte> second = pool.Rent(48, AllocationKind.Native);
            first.Memory.Span.Fill(0x5A);
            second.Memory.Span.Fill(0xA5);

            using MemoryHandle handle = first.Memory.Pin();
            bool isAddressable;
            unsafe
            {
                isAddressable = handle.Pointer is not null && *(byte*)handle.Pointer == 0x5A;
            }

            run.Check($"{name}: {mode} rents are exact, writable and apart",
                first.Memory.Length == 48 && second.Memory.Length == 48 && isAddressable
                && first.Memory.Span.IndexOfAnyExcept((byte)0x5A) < 0 && second.Memory.Span.IndexOfAnyExcept((byte)0xA5) < 0);
        }

        using var arenaPool = new BaseMemoryPool(nativeBacking: backing, nativeRentMode: NativeRentMode.ProtectedSlab);
        using var strings = new Utf8StringPool(arenaPool, slabSize: 256, allocationKind: AllocationKind.Native);
        Utf8String interned = strings.Intern("held in native memory"u8);
        run.Check($"{name}: a string pool interns into native memory",
            interned.SequenceEqual("held in native memory"u8) && strings.Intern("held in native memory").Memory.Equals(interned.Memory));
    }
}
