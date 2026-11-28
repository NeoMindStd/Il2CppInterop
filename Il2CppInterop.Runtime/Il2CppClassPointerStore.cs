using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Il2CppInterop.Common.Attributes;
using Il2CppInterop.Runtime.Attributes;
using String = Il2CppSystem.String;
using Void = Il2CppSystem.Void;

namespace Il2CppInterop.Runtime;

public static class Il2CppClassPointerStore
{
    // A compiled read of the field rather than its value, because injection fills the pointer in after the first ask
    private static readonly ConcurrentDictionary<Type, Func<IntPtr>> ourPointerReaders = new();

    public static IntPtr GetNativeClassPointer(Type type)
    {
        if (type == typeof(void)) return Il2CppClassPointerStore<Void>.NativeClassPtr;
        if (type == typeof(String)) return Il2CppClassPointerStore<string>.NativeClassPtr;
        return ourPointerReaders.GetOrAdd(type, static key => CreatePointerReader(key))();
    }

    /// <summary>
    ///     Class pointer for a generic argument of generated code. A class a plugin never registered is registered here,
    ///     where it used to give the generic instantiation a null class
    /// </summary>
    /// <typeparam name="T">Generic argument</typeparam>
    /// <returns>Class pointer, zero when the type cannot be registered</returns>
    public static IntPtr GenericArgumentPointer<T>()
    {
        var pointer = Il2CppClassPointerStore<T>.NativeClassPtr;
        if (pointer != IntPtr.Zero)
            return pointer;

        Injection.ClassInjector.RegisterOnFirstUse(typeof(T));
        return Il2CppClassPointerStore<T>.NativeClassPtr;
    }

    private static Func<IntPtr> CreatePointerReader(Type type)
    {
        var field = typeof(Il2CppClassPointerStore<>)
            .MakeGenericType(type)
            .GetField(nameof(Il2CppClassPointerStore<int>.NativeClassPtr))!;
        return Expression.Lambda<Func<IntPtr>>(Expression.Field(null, field)).Compile();
    }

    internal static void SetNativeClassPointer(Type type, IntPtr value)
    {
        typeof(Il2CppClassPointerStore<>)
            .MakeGenericType(type)
            .GetField(nameof(Il2CppClassPointerStore<int>.NativeClassPtr))
            .SetValue(null, value);
    }
}

public static class Il2CppClassPointerStore<T>
{
    public static IntPtr NativeClassPtr;
    public static Type CreatedTypeRedirect;

    // The generic's class constructor asks il2cpp for a class per type argument and a managed type has none.
    // What reaches the mod is that constructor failing, so name the argument that cannot be there.
    private static Exception DescribeMissingArgument(Type type, Exception exception)
    {
        if (!type.IsGenericType) return exception;

        foreach (var argument in type.GetGenericArguments())
        {
            IntPtr pointer;
            try
            {
                pointer = Il2CppClassPointerStore.GetNativeClassPointer(argument);
            }
            catch (Exception)
            {
                continue;
            }

            if (pointer != IntPtr.Zero) continue;

            return new TypeLoadException(
                $"{type} cannot exist in il2cpp because {argument} has no il2cpp class. A generic only takes types the interop assemblies generated or a type registered with ClassInjector.",
                exception);
        }

        return exception;
    }

    static Il2CppClassPointerStore()
    {
        var targetType = typeof(T);
        if (!targetType.IsEnum)
        {
            try
            {
                RuntimeHelpers.RunClassConstructor(targetType.TypeHandle);
            }
            catch (Exception exception)
            {
                throw DescribeMissingArgument(targetType, exception);
            }
        }
        else
        {
            var assemblyName = targetType.Module.Name;
            var @namespace = targetType.Namespace ?? "";
            var name = targetType.Name;
            foreach (var customAttribute in targetType.CustomAttributes)
            {
                if (customAttribute.AttributeType != typeof(OriginalNameAttribute)) continue;
                assemblyName = (string)customAttribute.ConstructorArguments[0].Value;
                @namespace = (string)customAttribute.ConstructorArguments[1].Value;
                name = (string)customAttribute.ConstructorArguments[2].Value;
            }

            if (targetType.IsNested)
                NativeClassPtr =
                    IL2CPP.GetIl2CppNestedType(Il2CppClassPointerStore.GetNativeClassPointer(targetType.DeclaringType),
                        name);
            // An enum a plugin declares has no il2cpp image to look in. It only gets a class once it is injected.
            else if (IL2CPP.GetIl2CppImage(assemblyName) != IntPtr.Zero)
                NativeClassPtr =
                    IL2CPP.GetIl2CppClass(assemblyName, @namespace, name);
        }

        if (targetType.IsPrimitive || targetType == typeof(string))
            RuntimeHelpers.RunClassConstructor(AppDomain.CurrentDomain.GetAssemblies()
                .Single(it => it.GetName().Name == "Il2Cppmscorlib").GetType("Il2Cpp" + targetType.FullName)
                .TypeHandle);

        foreach (var customAttribute in targetType.CustomAttributes)
        {
            if (customAttribute.AttributeType != typeof(AlsoInitializeAttribute)) continue;

            var linkedType = (Type)customAttribute.ConstructorArguments[0].Value;
            RuntimeHelpers.RunClassConstructor(linkedType.TypeHandle);
        }
    }
}
