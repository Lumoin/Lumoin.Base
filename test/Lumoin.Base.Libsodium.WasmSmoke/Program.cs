//This is the smoke program of the repository. It is compiled into every smoke host: the
//browser-wasm app in this directory, published interpreted and ahead-of-time compiled, and the
//native AOT console app in ../Lumoin.Base.AotSmoke. Every host runs the same checks, so a host
//that computes a different answer shows as a failed check. The exit code is the number of failures.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Lumoin.Base.Smoke;

var run = new SmokeRun(HostChecks.Host);

SmokeRun.Info($"host {run.Host}");
SmokeRun.Info($"runtime {RuntimeInformation.FrameworkDescription} on {RuntimeInformation.RuntimeIdentifier}");
SmokeRun.Info($"dynamic code supported {RuntimeFeature.IsDynamicCodeSupported}, compiled {RuntimeFeature.IsDynamicCodeCompiled}");
SmokeRun.Info($"vector acceleration 128 {Vector128.IsHardwareAccelerated}, 256 {Vector256.IsHardwareAccelerated}, 512 {Vector512.IsHardwareAccelerated}");

run.Section("memory pool", BaseChecks.Pool);
run.Section("memory pool telemetry", BaseChecks.PoolTelemetry);
run.Section("native tier seam", BaseChecks.NativeTierSeam);
run.Section("UTF-8 string", BaseChecks.Utf8Strings);
run.Section("UTF-8 string collections", BaseChecks.Utf8StringCollections);
run.Section("UTF-8 string pool", BaseChecks.Utf8StringPools);
run.Section("UTF-8 string interner", BaseChecks.Utf8StringInterners);
run.Section("tag", BaseChecks.Tags);
run.Section("slab buffer writer", BaseChecks.SlabBufferWriters);
run.Section("sensitive memory", BaseChecks.SensitiveMemories);
run.Section("libsodium", LibsodiumChecks.Run);
run.Section("host", HostChecks.Run);

return run.Complete();
