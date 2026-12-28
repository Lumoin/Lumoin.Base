// The runner is environment-neutral: it has no DOM access, so the same AppBundle runs under Node
// and in a browser tab. The C# Main's return value (its failure count) becomes the process exit
// code under Node.
import { dotnet } from './_framework/dotnet.js'

const runtime = await dotnet.create();
const exitCode = await runtime.runMainAndExit();
console.log(`The wasm smoke exit code is '${exitCode}'.`);
