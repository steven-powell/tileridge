import { dotnet } from './_framework/dotnet.js'
const runtime = await dotnet.withDiagnosticTracing(false).withApplicationArgumentsFromQuery().create();
await runtime.runMain(runtime.getConfig().mainAssemblyName, [globalThis.location.href]);
