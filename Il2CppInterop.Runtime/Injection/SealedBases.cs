using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Il2CppInterop.Common;
using Il2CppInterop.Runtime.Runtime;
using Il2CppInterop.Runtime.Runtime.VersionSpecific.Class;
using Microsoft.Extensions.Logging;

namespace Il2CppInterop.Runtime.Injection;

internal static unsafe class SealedBases
{
    private const int TableCapacity = 32;
    private const int BlockSize = 0x10000;
    private const uint ImageScnMemExecute = 0x20000000;
    private const uint ImageScnMemWrite = 0x80000000;

    private sealed record GameCode(List<ExactTypeChecks.Site> Sites, IntPtr Initialize);

    private static readonly Lazy<GameCode?> s_GameCode = new(ScanGameCode, LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly Dictionary<IntPtr, IntPtr> s_SlotClasses = new();
    private static readonly Dictionary<IntPtr, IntPtr> s_Tables = new();
    private static IntPtr s_Block;
    private static int s_BlockUsed = BlockSize;

    public static void Register(INativeClassStruct sealedBase, IntPtr injectedClass, Type type)
    {
        var name = Marshal.PtrToStringUTF8(sealedBase.Name);
        lock (s_Tables)
        {
            var key = (IntPtr)sealedBase.ClassPointer;
            if (!s_Tables.TryGetValue(key, out var table))
                s_Tables[key] = table = Widen(key, name, type);
            if (table == IntPtr.Zero)
                return;

            var entries = (IntPtr*)table;
            var free = 0;
            while (entries[free] != IntPtr.Zero)
                free++;
            // The last entry stays zero because it ends the list the thunks walk
            if (free == TableCapacity - 1)
            {
                Logger.Instance.LogWarning("Sealed {Base} already has {Count} injected classes, game code will not see {Type} through it",
                    name, free, type);
                return;
            }

            Volatile.Write(ref entries[free], injectedClass);
        }
    }

    private static IntPtr Widen(IntPtr sealedBase, string? name, Type type)
    {
        var code = s_GameCode.Value;
        var table = code == null ? IntPtr.Zero : Allocate(TableCapacity * IntPtr.Size);
        if (table == IntPtr.Zero)
        {
            Logger.Instance.LogWarning("Base class {Base} is sealed in il2cpp and its type checks cannot be widened, game code will not see {Type} through it",
                name, type);
            return IntPtr.Zero;
        }

        var module = InjectorHelpers.Il2CppModule.BaseAddress;
        var widened = 0;
        foreach (var site in code!.Sites)
        {
            if (ClassIn(site.Slot, code.Initialize) != sealedBase)
                continue;

            var rva = (site.Start - module).ToString("X");
            var function = RtlLookupFunctionEntry((ulong)site.Start, out var imageBase, IntPtr.Zero);
            if (function == null || !ExactTypeChecks.IsSafeInFunction(site, (IntPtr)(imageBase + function->Begin), (IntPtr)(imageBase + function->End)))
            {
                Logger.Instance.LogWarning("Type check against sealed {Base} at GameAssembly+0x{Rva} was left alone because code branches into it",
                    name, rva);
                continue;
            }

            var thunk = Allocate(ExactTypeChecks.ThunkSize);
            var reason = "no memory near GameAssembly is free";
            if (thunk != IntPtr.Zero && ExactTypeChecks.TryPatch(site, table, thunk, out reason))
                widened++;
            else
                Logger.Instance.LogWarning("Type check against sealed {Base} at GameAssembly+0x{Rva} was left alone because {Reason}",
                    name, rva, reason);
        }

        if (widened > 0)
            Logger.Instance.LogInformation("Widened {Count} type checks against sealed {Base}, game code sees {Type} through them", widened, name, type);
        else
            Logger.Instance.LogDebug("Sealed {Base} has no type checks for {Type} to widen", name, type);
        return table;
    }

    // A slot the game has not read yet holds an odd encoded token instead of the class. Resolving a copy leaves the slot
    // for the game to fill itself.
    private static IntPtr ClassIn(IntPtr slot, IntPtr initialize)
    {
        if (s_SlotClasses.TryGetValue(slot, out var known))
            return known;

        var value = *(ulong*)slot;
        if ((value & 1) != 0)
        {
            if (IsTypeInfoUsage(value))
                ((delegate* unmanaged<ulong*, void>)initialize)(&value);
            else
                value = 0;
        }

        return s_SlotClasses[slot] = (IntPtr)value;
    }

    // Usage kind 1 is a class, held in the three bits above the 29 bit index
    private static bool IsTypeInfoUsage(ulong value)
    {
        return (value & 1) != 0 && value <= uint.MaxValue && ((value >> 29) & 7) == 1;
    }

    private static GameCode? ScanGameCode()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return null;

        var module = InjectorHelpers.Il2CppModule.BaseAddress;
        var sections = Sections(module);
        var writable = sections.Where(it => (it.Flags & ImageScnMemWrite) != 0).ToArray();
        var executable = sections.Where(it => (it.Flags & ImageScnMemExecute) != 0).ToArray();

        bool InWritable(IntPtr address) => writable.Any(it => address >= it.Start && address < it.Start + it.Size);

        bool IsSlot(IntPtr slot)
        {
            if (!InWritable(slot))
                return false;
            var value = *(ulong*)slot;
            return value != 0 && ((value & 1) == 0 || IsTypeInfoUsage(value));
        }

        var initialize = FindInitializer(executable, InWritable);
        if (initialize == IntPtr.Zero)
        {
            Logger.Instance.LogWarning("The metadata usage initializer was not found in GameAssembly");
            return null;
        }

        var sites = new List<ExactTypeChecks.Site>();
        foreach (var section in executable)
            sites.AddRange(ExactTypeChecks.FindSites(section.Start, section.Size, IsSlot));
        Logger.Instance.LogDebug("GameAssembly holds {Count} exact type checks, metadata usages resolve through GameAssembly+0x{Rva}",
            sites.Count, (initialize - module).ToString("X"));
        return new GameCode(sites, initialize);
    }

    // Every method passes its slots to the initializer with lea rcx, [slot] and a call. That makes the initializer the
    // most common target of such a call.
    private static IntPtr FindInitializer((IntPtr Start, int Size, uint Flags)[] executable, Func<IntPtr, bool> inWritable)
    {
        var counts = new Dictionary<IntPtr, int>();
        foreach (var (start, size, _) in executable)
        {
            var bytes = (byte*)start;
            for (var i = 0; i + 12 <= size; i++)
            {
                if (bytes[i] != 0x48 || bytes[i + 1] != 0x8D || bytes[i + 2] != 0x0D || bytes[i + 7] != 0xE8)
                    continue;
                if (!inWritable(start + i + 7 + *(int*)(bytes + i + 3)))
                    continue;
                var target = start + i + 12 + *(int*)(bytes + i + 8);
                counts[target] = counts.GetValueOrDefault(target) + 1;
            }
        }

        return counts.Count == 0 ? IntPtr.Zero : counts.MaxBy(it => it.Value).Key;
    }

    private static List<(IntPtr Start, int Size, uint Flags)> Sections(IntPtr module)
    {
        var result = new List<(IntPtr Start, int Size, uint Flags)>();
        var ntHeaders = module + *(int*)(module + 0x3C);
        var count = *(ushort*)(ntHeaders + 6);
        var sections = ntHeaders + 24 + *(ushort*)(ntHeaders + 20);
        for (var i = 0; i < count; i++)
        {
            var section = sections + i * 40;
            result.Add((module + *(int*)(section + 12), *(int*)(section + 8), *(uint*)(section + 36)));
        }

        return result;
    }

    // Thunks jump to the game code and read its slots with 32 bit offsets, so they have to sit within 2 GB of GameAssembly
    private static IntPtr Allocate(int size)
    {
        size = (size + 15) & ~15;
        if (s_BlockUsed + size > BlockSize)
        {
            var block = AllocateNear(InjectorHelpers.Il2CppModule.BaseAddress);
            if (block == IntPtr.Zero)
                return IntPtr.Zero;
            s_Block = block;
            s_BlockUsed = 0;
        }

        var result = s_Block + s_BlockUsed;
        s_BlockUsed += size;
        return result;
    }

    private static IntPtr AllocateNear(IntPtr target)
    {
        var anchor = (long)target & ~(long)(BlockSize - 1);
        for (long distance = BlockSize; distance < 0x60000000; distance += BlockSize)
        {
            foreach (var candidate in new[] { anchor - distance, anchor + distance })
            {
                var block = VirtualAlloc((IntPtr)candidate, BlockSize, MemCommitReserve, PageExecuteReadWrite);
                if (block != IntPtr.Zero)
                    return block;
            }
        }

        return IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RuntimeFunction
    {
        public uint Begin;
        public uint End;
        public uint Unwind;
    }

    private const uint MemCommitReserve = 0x3000;
    private const uint PageExecuteReadWrite = 0x40;

    [DllImport("kernel32.dll")]
    private static extern RuntimeFunction* RtlLookupFunctionEntry(ulong controlPc, out ulong imageBase, IntPtr historyTable);

    [DllImport("kernel32.dll")]
    private static extern IntPtr VirtualAlloc(IntPtr address, nuint size, uint allocationType, uint protect);
}
