//Tests run in parallel at method level: every allocation here locks whole pages against the platform
//budget, so the sizes in these tests stay small enough that the worst-case concurrent locked footprint
//sits far below common defaults (see AllocateReturnsExactSizeZeroedAndUsable).
[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]
[assembly: DiscoverInternals]
