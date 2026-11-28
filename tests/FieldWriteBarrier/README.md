# Legacy field setter write barrier regression

The offline generator can emit `FieldWriteWbarrierStub` when it cannot find the
canonical export name in the scanned binary. The loaded runtime can nevertheless
have a callable barrier export. The stub must use that barrier, while preserving
raw-store compatibility on older runtimes without it.

This Windows x64 fixture supplies a tiny native `GameAssembly.dll` with or without
the barrier export. It checks non-null and null stores, the barrier call count,
and forwarding of the owner pointer. It uses no game, Unity, or metadata files.
These are dispatch checks, not a simulation of an incremental garbage collector.

Requirements: PowerShell 7, .NET SDK 10, Visual Studio x64 C++ build tools, a built
`Il2CppInterop.Runtime.dll`, and matching managed dependencies (`Il2CppInterop.Common`,
`Microsoft.Extensions.Logging.Abstractions`, and any dependencies required by that build).

```powershell
./run-tests.ps1 -RuntimeDirectory '<patched-runtime-directory>' `
  -DependencyDirectory '<matching-managed-dependencies>' `
  -BaselineRuntimeDirectory '<optional-unpatched-runtime-directory>'
```

The optional baseline check must fail specifically because the available barrier
was skipped; an unrelated load failure is not accepted as a reproduction. Each
case uses a new process to avoid cached export detection affecting the next case.
