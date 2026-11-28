using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Threading;
using Il2CppInterop.Common;
using Il2CppInterop.Common.Extensions;
using Il2CppInterop.Common.XrefScans;
using Il2CppInterop.Runtime.Injection.Hooks;
using Il2CppInterop.Runtime.Runtime;
using Il2CppInterop.Runtime.Runtime.VersionSpecific.Assembly;
using Il2CppInterop.Runtime.Runtime.VersionSpecific.Class;
using Il2CppInterop.Runtime.Runtime.VersionSpecific.FieldInfo;
using Il2CppInterop.Runtime.Runtime.VersionSpecific.Image;
using Il2CppInterop.Runtime.Runtime.VersionSpecific.MethodInfo;
using Il2CppInterop.Runtime.Startup;
using Microsoft.Extensions.Logging;

namespace Il2CppInterop.Runtime.Injection
{
    internal static unsafe class InjectorHelpers
    {
        internal static Assembly Il2CppMscorlib = typeof(Il2CppSystem.Type).Assembly;
        internal static INativeAssemblyStruct InjectedAssembly;
        internal static INativeImageStruct InjectedImage;
        internal static ProcessModule Il2CppModule = Process.GetCurrentProcess()
            .Modules.OfType<ProcessModule>()
            .Single((x) => x.ModuleName is "GameAssembly.dll" or "GameAssembly.dylib" or "GameAssembly.so" or "UserAssembly.dll" || string.Equals(x.ModuleName, "GameAssembly.dll", StringComparison.OrdinalIgnoreCase));

        internal static IntPtr Il2CppHandle = NativeLibrary.Load("GameAssembly", typeof(InjectorHelpers).Assembly, null);

        internal static readonly Dictionary<Type, OpCode> StIndOpcodes = new()
        {
            [typeof(byte)] = OpCodes.Stind_I1,
            [typeof(sbyte)] = OpCodes.Stind_I1,
            [typeof(bool)] = OpCodes.Stind_I1,
            [typeof(short)] = OpCodes.Stind_I2,
            [typeof(ushort)] = OpCodes.Stind_I2,
            [typeof(int)] = OpCodes.Stind_I4,
            [typeof(uint)] = OpCodes.Stind_I4,
            [typeof(long)] = OpCodes.Stind_I8,
            [typeof(ulong)] = OpCodes.Stind_I8,
            [typeof(float)] = OpCodes.Stind_R4,
            [typeof(double)] = OpCodes.Stind_R8
        };

        private static void CreateInjectedAssembly()
        {
            InjectedAssembly = UnityVersionHandler.NewAssembly();
            InjectedImage = UnityVersionHandler.NewImage();

            InjectedAssembly.Name.Name = Marshal.StringToCoTaskMemUTF8("InjectedMonoTypes");

            InjectedImage.Assembly = InjectedAssembly.AssemblyPointer;
            InjectedImage.Dynamic = 1;
            InjectedImage.Name = InjectedAssembly.Name.Name;
            if (InjectedImage.HasNameNoExt)
                InjectedImage.NameNoExt = InjectedAssembly.Name.Name;
        }

        private static readonly GenericMethod_GetMethod_Hook GenericMethodGetMethodHook = new();
        private static readonly GenericMethod_GetMethod_Unity6_Hook GenericMethodGetMethodHook_Unity6 = new();
        private static readonly MetadataCache_GetTypeInfoFromTypeDefinitionIndex_Hook GetTypeInfoFromTypeDefinitionIndexHook = new();
        private static readonly Class_GetFieldDefaultValue_Hook GetFieldDefaultValueHook = new();
        private static readonly Class_FromIl2CppType_Hook FromIl2CppTypeHook = new();
        private static readonly Class_FromName_Hook FromNameHook = new();
        internal static void Setup()
        {
            if (InjectedAssembly == null) CreateInjectedAssembly();
            if (Il2CppInteropRuntime.Instance.UnityVersion.Major >= 6000)
                GenericMethodGetMethodHook_Unity6.ApplyHook();
            else
                GenericMethodGetMethodHook.ApplyHook();
            GetTypeInfoFromTypeDefinitionIndexHook.ApplyHook();
            GetFieldDefaultValueHook.ApplyHook();
            ClassInit ??= FindClassInit();
            FromIl2CppTypeHook.ApplyHook();
            FromNameHook.ApplyHook();
        }

        internal static long CreateClassToken(IntPtr classPointer)
        {
            long newToken = Interlocked.Decrement(ref s_LastInjectedToken);
            // Tokens one stride apart decode to distinct indices on the inlined typedef pointer path.
            if (GetTypeInfoFromTypeDefinitionIndexHook.TryGetTypeDefLayout(out long start, out long stride))
            {
                newToken *= stride;
                s_InjectedIndices[(int)((newToken - start) / stride)] = classPointer;
            }
            s_InjectedClasses[newToken] = classPointer;
            return newToken;
        }

        internal static void AddTypeToLookup<T>(IntPtr typePointer) where T : class => AddTypeToLookup(typeof(T), typePointer);
        internal static void AddTypeToLookup(Type type, IntPtr typePointer)
        {
            string klass = type.Name;
            if (klass == null) return;
            string namespaze = type.Namespace ?? string.Empty;
            var attribute = Attribute.GetCustomAttribute(type, typeof(Il2CppInterop.Runtime.Attributes.ClassInjectionAssemblyTargetAttribute)) as Il2CppInterop.Runtime.Attributes.ClassInjectionAssemblyTargetAttribute;

            foreach (IntPtr image in (attribute is null) ? IL2CPP.GetIl2CppImages() : attribute.GetImagePointers())
            {
                if (!s_ClassNameLookup.TryAdd((namespaze, klass, image), typePointer))
                    throw new ArgumentException($"A class named {namespaze}.{klass} is already injected");
            }
        }

        internal static IntPtr GetIl2CppExport(string name)
        {
            if (!TryGetIl2CppExport(name, out var address))
            {
                throw new NotSupportedException($"Couldn't find {name} in {Il2CppModule.ModuleName}'s exports");
            }

            return address;
        }

        internal static bool TryGetIl2CppExport(string name, out IntPtr address)
        {
            return NativeLibrary.TryGetExport(Il2CppHandle, name, out address);
        }

        internal static IntPtr GetIl2CppMethodPointer(MethodBase proxyMethod)
        {
            if (proxyMethod == null) return IntPtr.Zero;

            FieldInfo methodInfoPointerField = Il2CppInteropUtils.GetIl2CppMethodInfoPointerFieldForGeneratedMethod(proxyMethod);
            if (methodInfoPointerField == null)
                throw new ArgumentException($"Couldn't find the generated method info pointer for {proxyMethod.Name}");

            // Il2CppClassPointerStore calls the static constructor for the type
            Il2CppClassPointerStore.GetNativeClassPointer(proxyMethod.DeclaringType);

            IntPtr methodInfoPointer = (IntPtr)methodInfoPointerField.GetValue(null);
            if (methodInfoPointer == IntPtr.Zero)
                throw new ArgumentException($"Generated method info pointer for {proxyMethod.Name} doesn't point to any il2cpp method info");
            INativeMethodInfoStruct methodInfo = UnityVersionHandler.Wrap((Il2CppMethodInfo*)methodInfoPointer);
            return methodInfo.MethodPointer;
        }

        private static long s_LastInjectedToken = -2;
        internal static readonly ConcurrentDictionary<long, IntPtr> s_InjectedClasses = new();
        internal static readonly ConcurrentDictionary<int, IntPtr> s_InjectedIndices = new();
        /// <summary> (namespace, class, image) : class </summary>
        // Read by the Class::FromName hook on whatever thread il2cpp resolves a name, while injection writes it
        internal static readonly ConcurrentDictionary<(string _namespace, string _class, IntPtr imagePtr), IntPtr> s_ClassNameLookup = new();

        #region Class::Init
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void d_ClassInit(Il2CppClass* klass);
        internal static d_ClassInit ClassInit;

        private static d_ClassInit? s_ClassInitFallback;

        /// <summary>
        /// Initializes a class that is about to be read as a class, rather than merely asked to initialize.
        /// </summary>
        /// <remarks>
        /// A class the game has not used yet carries an empty vtable and no interface offsets, and a reader cannot
        /// tell that from a class of abstract methods that implements nothing. Class::Init is resolved by scanning,
        /// so whether the call did anything is not known until the class says so: proving it on the class in hand is
        /// the only check that does not rest on the scan having been right.
        /// </remarks>
        internal static void EnsureClassInitialized(INativeClassStruct klass)
        {
            // Either flag means the vtable has been built: the class struct before 22_0 has no vtable flag to report
            // and the handlers answer false for it, and Class::Init builds the vtable before it marks the class
            static bool IsBuilt(INativeClassStruct klass) => klass.IsVtableInitialized || klass.Initialized;

            ClassInit(klass.ClassPointer);
            if (IsBuilt(klass)) return;

            // A substitute calls Class::Init itself, which recovers a scan that landed on a function that does not
            s_ClassInitFallback ??= TryGetIl2CppExport("mono_class_instance_size", out nint substitute)
                ? Marshal.GetDelegateForFunctionPointer<d_ClassInit>(substitute)
                : null;

            s_ClassInitFallback?.Invoke(klass.ClassPointer);
            if (IsBuilt(klass)) return;

            throw new NotSupportedException(
                $"Class {Marshal.PtrToStringUTF8(klass.Name)} could not be initialized in il2cpp, so its vtable was " +
                "never built. Please create an issue and report your unity version & game");
        }

        private static readonly MemoryUtils.SignatureDefinition[] s_ClassInitSignatures =
        {
            new MemoryUtils.SignatureDefinition
            {
                pattern = "\xE8\x00\x00\x00\x00\x0F\xB7\x47\x28\x83",
                mask = "x????xxxxx",
                xref = true
            },
            new MemoryUtils.SignatureDefinition
            {
                pattern = "\xE8\x00\x00\x00\x00\x0F\xB7\x47\x48\x48",
                mask = "x????xxxxx",
                xref = true
            }
        };

        private static d_ClassInit FindClassInit()
        {
            static d_ClassInit FromPointer(nint classInit)
            {
                Logger.Instance.LogInformation("Class::Init found at GameAssembly+0x{Rva}", (classInit - Il2CppModule.BaseAddress).ToString("X"));
                return Marshal.GetDelegateForFunctionPointer<d_ClassInit>(classInit);
            }

            static d_ClassInit GetClassInitSubstitute()
            {
                if (TryGetIl2CppExport("mono_class_instance_size", out nint classInit))
                {
                    Logger.Instance.LogTrace("Picked mono_class_instance_size as a Class::Init substitute");
                    return FromPointer(classInit);
                }
                if (TryGetIl2CppExport("mono_class_setup_vtable", out classInit))
                {
                    Logger.Instance.LogTrace("Picked mono_class_setup_vtable as a Class::Init substitute");
                    return FromPointer(classInit);
                }
                // Looking up a method runs Class::Init first. An empty name matches no method, so this only initializes the class.
                if (TryGetIl2CppExport(nameof(IL2CPP.il2cpp_class_get_method_from_name), out _))
                {
                    Logger.Instance.LogTrace("Picked il2cpp_class_get_method_from_name as a Class::Init substitute");
                    return klass => IL2CPP.il2cpp_class_get_method_from_name((IntPtr)klass, "", -1);
                }
                if (TryGetIl2CppExport(nameof(IL2CPP.il2cpp_class_has_references), out classInit))
                {
                    Logger.Instance.LogTrace("Picked il2cpp_class_has_references as a Class::Init substitute");
                    return FromPointer(classInit);
                }

                Logger.Instance.LogTrace("GameAssembly.dll: 0x{Il2CppModuleAddress}", Il2CppModule.BaseAddress.ToInt64().ToString("X2"));
                throw new NotSupportedException("Failed to use signature for Class::Init and a substitute cannot be found, please create an issue and report your unity version & game");
            }
            // mono_class_instance_size is a Class::Init call followed by a read of the size field, so the first
            // direct call in it is Class::Init. Unlike the signatures this does not depend on which register the
            // compiler chose for the class pointer.
            //
            // Not il2cpp_class_has_references: it guards its call on size_inited, so what it calls is
            // Class::SetupFields, which leaves the vtable and the interface offsets of an uninitialized class empty.
            static nint FindClassInitByExportXref()
            {
                if (!TryGetIl2CppExport("mono_class_instance_size", out nint instanceSize))
                    return 0;

                return XrefScannerLowLevel.CallTargets(instanceSize).FirstOrDefault();
            }

            nint pClassInit = s_ClassInitSignatures
                .Select(s => MemoryUtils.FindSignatureInModule(Il2CppModule, s))
                .FirstOrDefault(p => p != 0);

            if (pClassInit == 0)
            {
                pClassInit = FindClassInitByExportXref();
                if (pClassInit != 0)
                    Logger.Instance.LogTrace("Class::Init found through mono_class_instance_size");
            }

            if (pClassInit != 0)
                return FromPointer(pClassInit);

            Logger.Instance.LogWarning("Class::Init signatures have been exhausted, using a substitute!");
            return GetClassInitSubstitute();
        }
        #endregion
    }
}
