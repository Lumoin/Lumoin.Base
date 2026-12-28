//Tests run in parallel at method level: tests that observe process-wide sources (the BaseMemoryPool
//ActivitySource, shared meter names) filter by their own trace id or meter instance, so any interleaving
//is safe; the tests that mutate ambient state (Utf8StringInterner.Instance) carry [DoNotParallelize].
[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]
[assembly: DiscoverInternals]
