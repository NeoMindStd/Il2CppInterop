using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

// Each fixture runs in a fresh process because runtime export detection is cached.
if (args.Length != 4)
    throw new ArgumentException("Usage: runtime-directory dependency-directory fixture-path barrier-present");
string[] directories = [Path.GetFullPath(args[0]), Path.GetFullPath(args[1])];
AssemblyLoadContext.Default.Resolving += (context, name) =>
{
    foreach (string directory in directories)
    {
        string path = Path.Combine(directory, name.Name + ".dll");
        if (File.Exists(path)) return context.LoadFromAssemblyPath(path);
    }
    return null;
};
nint library = NativeLibrary.Load(Path.GetFullPath(args[2]));
var runtime = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(directories[0], "Il2CppInterop.Runtime.dll"));
NativeLibrary.SetDllImportResolver(runtime, (name, _, _) => name == "GameAssembly" ? library : 0);
var setter = runtime.GetType("Il2CppInterop.Runtime.IL2CPP", true)!.GetMethod("FieldWriteWbarrierStub")!;
var calls = Marshal.GetDelegateForFunctionPointer<Count>(NativeLibrary.GetExport(library, "fixture_barrier_calls"));
var lastOwner = Marshal.GetDelegateForFunctionPointer<Owner>(NativeLibrary.GetExport(library, "fixture_last_owner"));
bool present = bool.Parse(args[3]);
nint target = Marshal.AllocHGlobal(IntPtr.Size);
try
{
    Marshal.WriteIntPtr(target, 0);
    setter.Invoke(null, [(nint)0x1234, target, (nint)0x5678]);
    if (Marshal.ReadIntPtr(target) != (nint)0x5678) throw new Exception("Reference was not stored");
    if (calls() != (present ? 1 : 0)) throw new Exception("Available GC barrier was skipped");
    if (present && lastOwner() != (nint)0x1234) throw new Exception("Owner was not forwarded");
    setter.Invoke(null, [(nint)0, target, (nint)0]);
    if (Marshal.ReadIntPtr(target) != 0) throw new Exception("Null reference was not stored");
    if (calls() != (present ? 2 : 0)) throw new Exception("Null assignment skipped the barrier");
    if (present && lastOwner() != 0) throw new Exception("Null owner was not forwarded");
    Console.WriteLine($"PASS: barrier={present}, calls={calls()}, reference/null assignments and owner forwarding");
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine((error.InnerException ?? error).Message);
    return 1;
}
finally { Marshal.FreeHGlobal(target); }

[UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int Count();
[UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate nint Owner();
