namespace Lumoin.Base;

/// <summary>
/// How a <see cref="BaseMemoryPool"/> buffer is backed. The caller that knows what it is allocating
/// chooses the kind; the default adds no pinning or locking cost to the hot path.
/// </summary>
public enum AllocationKind
{
    /// <summary>
    /// The buffer is on the ordinary managed heap. This is the default. Relocation is harmless for
    /// short-lived scratch, so the high-volume path (serialization, canonicalization, codecs) pays no
    /// pinning or locking cost.
    /// </summary>
    Managed = 0,

    /// <summary>
    /// Pinned managed heap (the Pinned Object Heap, via <c>GC.AllocateArray(pinned: true)</c>). It is
    /// never GC-relocated, so a zeroize-on-return wipes the bytes that held the secret. It is pure
    /// managed and available on every platform. It suits long-lived secrets where the relocation erase
    /// gap matters but native locking is unavailable or unwanted.
    /// </summary>
    Pinned = 1,

    /// <summary>
    /// Native, locked, non-swappable memory supplied by an injected <see cref="NativeBackingAllocator"/>.
    /// When no backing is wired the pool throws by default; a pool constructed with
    /// <c>allowNativeDegradation: true</c> falls back to <see cref="Pinned"/> instead (browser, mobile,
    /// or unconfigured hosts) and telemetry records the effective allocation kind.
    /// </summary>
    Native = 2
}
