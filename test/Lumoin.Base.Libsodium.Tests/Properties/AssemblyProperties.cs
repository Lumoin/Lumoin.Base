//Tests run in parallel at method level: the activity-observing tests filter by their own trace id, and
//the guarded allocations stay small so concurrent mlock use sits far below the platform budget.
[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]
[assembly: DiscoverInternals]
