using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Iced.Intel;
using static Iced.Intel.AssemblerRegisters;

namespace Il2CppInterop.Runtime.Injection;

/// <summary>
///     Rewrites exact class compares in native code so they also accept the classes listed in a table. il2cpp compiles a
///     cast to a sealed class into one pointer compare, which an injected subclass never passes.
/// </summary>
public static unsafe class ExactTypeChecks
{
    /// <summary>
    ///     Bytes of executable memory each thunk needs
    /// </summary>
    public const int ThunkSize = 160;

    private static readonly Register[] s_Scratch =
    [
        Register.RAX, Register.RCX, Register.RDX, Register.RBX, Register.RSI, Register.RDI, Register.R8, Register.R9,
        Register.R10, Register.R11, Register.R12, Register.R13, Register.R14, Register.R15,
    ];

    /// <summary>
    ///     An exact compare of an object's class against the class held in a slot
    /// </summary>
    /// <param name="Slot">Address the compared class is read from</param>
    /// <param name="Instructions">Instructions from the slot read up to the compare, which the patch moves into the thunk</param>
    /// <param name="ClassOperand">Index of the compare operand that holds the object's class</param>
    public sealed record Site(IntPtr Slot, Instruction[] Instructions, int ClassOperand)
    {
        public IntPtr Start => (IntPtr)Instructions[0].IP;

        /// <summary>
        ///     Address just past the site, where the thunk jumps back to
        /// </summary>
        public IntPtr End => (IntPtr)Instructions[^1].NextIP;

        internal Instruction Compare => Instructions[^1];
    }

    /// <summary>
    ///     Find the exact class compares in a block of code
    /// </summary>
    /// <param name="code">Start of the code</param>
    /// <param name="size">Size of the code in bytes</param>
    /// <param name="isSlot">Whether an address read by the code can hold a class</param>
    /// <returns>Every compare whose class comes from a slot <paramref name="isSlot" /> accepts</returns>
    public static List<Site> FindSites(IntPtr code, int size, Func<IntPtr, bool> isSlot)
    {
        var sites = new List<Site>();
        var bytes = (byte*)code;
        for (var i = 0; i + 7 <= size; i++)
        {
            // il2cpp reads the class with a 64 bit mov or cmp on a rip relative operand
            if ((bytes[i] & 0xFB) != 0x48 || (bytes[i + 2] & 0xC7) != 0x05)
                continue;
            var opcode = bytes[i + 1];
            if (opcode != 0x8B && opcode != 0x3B && opcode != 0x39)
                continue;
            // A read into a register only matters when a cmp follows closely
            if (opcode == 0x8B && !HasCompareNear(bytes + i + 7, Math.Min(24, size - i - 7)))
                continue;

            var slot = code + i + 7 + *(int*)(bytes + i + 3);
            if (!isSlot(slot))
                continue;

            var site = ReadSite(code + i, Math.Min(96, size - i), slot);
            if (site != null)
                sites.Add(site);
        }

        return sites;
    }

    /// <summary>
    ///     Rewrite a compare to go through a thunk that also accepts the classes in a table
    /// </summary>
    /// <param name="site">Compare to rewrite</param>
    /// <param name="table">Zero terminated list of extra classes, which can grow after the patch</param>
    /// <param name="thunk">Executable memory of <see cref="ThunkSize" /> bytes within 2 GB of the site</param>
    /// <param name="reason">Why the site was left alone</param>
    /// <returns>True when the site now goes through the thunk</returns>
    public static bool TryPatch(Site site, IntPtr table, IntPtr thunk, out string reason)
    {
        var length = (int)(site.End - site.Start);
        if (length < 5)
        {
            reason = "the compare is too short for a jump";
            return false;
        }

        if (!TryBuildThunk(site, table, thunk, out var code, out reason))
            return false;

        Marshal.Copy(code, 0, thunk, code.Length);
        FlushInstructionCache(GetCurrentProcess(), thunk, (nuint)code.Length);

        var patch = new byte[length];
        patch[0] = 0xE9;
        BitConverter.TryWriteBytes(patch.AsSpan(1), (int)(thunk - (site.Start + 5)));
        patch.AsSpan(5).Fill(0x90);
        if (!VirtualProtect(site.Start, (nuint)length, PageExecuteReadWrite, out var old))
        {
            reason = "the code could not be made writable";
            return false;
        }

        Marshal.Copy(patch, 0, site.Start, length);
        VirtualProtect(site.Start, (nuint)length, old, out _);
        FlushInstructionCache(GetCurrentProcess(), site.Start, (nuint)length);
        return true;
    }

    /// <summary>
    ///     Check that no branch lands inside a site. The patch overwrites those bytes with a jump.
    /// </summary>
    /// <param name="site">Site to check</param>
    /// <param name="functionStart">First byte of the function holding the site</param>
    /// <param name="functionEnd">Byte after the function</param>
    /// <returns>True when the site starts on an instruction and no branch lands inside it</returns>
    public static bool IsSafeInFunction(Site site, IntPtr functionStart, IntPtr functionEnd)
    {
        var size = (int)(functionEnd - functionStart);
        var bytes = new byte[size];
        Marshal.Copy(functionStart, bytes, 0, size);
        var decoder = Decoder.Create(64, new ByteArrayCodeReader(bytes), (ulong)functionStart);
        var start = (ulong)site.Start;
        var end = (ulong)site.End;
        var startsOnInstruction = false;
        while (decoder.IP < (ulong)functionEnd)
        {
            decoder.Decode(out var instruction);
            if (instruction.IsInvalid)
                return false;
            if (instruction.IP == start)
                startsOnInstruction = true;
            if (instruction.IP > start && instruction.IP < end && !site.Instructions.Any(it => it.IP == instruction.IP))
                return false;
            if (instruction.Op0Kind is OpKind.NearBranch64 && instruction.NearBranchTarget > start && instruction.NearBranchTarget < end)
                return false;
        }

        return startsOnInstruction;
    }

    private static bool HasCompareNear(byte* bytes, int size)
    {
        for (var i = 0; i + 1 < size; i++)
        {
            if ((bytes[i] & 0xF0) == 0x40 && (bytes[i + 1] == 0x39 || bytes[i + 1] == 0x3B))
                return true;
        }

        return false;
    }

    private static Site? ReadSite(IntPtr address, int size, IntPtr slot)
    {
        var bytes = new byte[size];
        Marshal.Copy(address, bytes, 0, size);
        var decoder = Decoder.Create(64, new ByteArrayCodeReader(bytes), (ulong)address);
        decoder.Decode(out var first);
        if (first.Length != 7 || !first.IsIPRelativeMemoryOperand || first.IPRelativeMemoryAddress != (ulong)slot)
            return null;

        var instructions = new List<Instruction> { first };
        int classOperand;
        if (first.Code == Code.Cmp_r64_rm64)
        {
            classOperand = 0;
        }
        else if (first.Code == Code.Cmp_rm64_r64)
        {
            classOperand = 1;
        }
        else if (first.Code == Code.Mov_r64_rm64)
        {
            // The loaded class may sit in its register for a few instructions before the compare reads it
            var loaded = first.Op0Register;
            while (true)
            {
                if (instructions.Count > 6 || decoder.IP >= (ulong)address + (ulong)size)
                    return null;
                decoder.Decode(out var next);
                instructions.Add(next);
                if ((next.Code is Code.Cmp_rm64_r64 or Code.Cmp_r64_rm64) && !next.IsIPRelativeMemoryOperand)
                {
                    if (next.Op1Kind == OpKind.Register && next.Op1Register == loaded)
                    {
                        classOperand = 0;
                        break;
                    }

                    if (next.Op0Kind == OpKind.Register && next.Op0Register == loaded)
                    {
                        classOperand = 1;
                        break;
                    }
                }

                if (next.FlowControl != FlowControl.Next || Writes(next, loaded))
                    return null;
            }
        }
        else
        {
            return null;
        }

        var compare = instructions[^1];
        // An object's class is its first field, so a compare against any other memory is not a type check
        var classKind = classOperand == 0 ? compare.Op0Kind : compare.Op1Kind;
        if (classKind == OpKind.Memory && (compare.MemoryBase is Register.RSP or Register.RIP || compare.MemoryIndex != Register.None
                                           || compare.MemoryDisplacement64 != 0))
            return null;

        return ReadsOnlyEquality(decoder, (ulong)address + (ulong)size) ? new Site(slot, instructions.ToArray(), classOperand) : null;
    }

    // The thunk only sets the zero flag correctly, so code that reads any other flag is left alone
    private static bool ReadsOnlyEquality(Decoder decoder, ulong limit)
    {
        var readers = 0;
        for (var i = 0; i < 4 && decoder.IP < limit; i++)
        {
            decoder.Decode(out var next);
            if (next.RflagsRead != RflagsBits.None)
            {
                if (next.RflagsRead != RflagsBits.ZF || next.ConditionCode is not (ConditionCode.e or ConditionCode.ne))
                    return false;
                readers++;
            }

            if (next.RflagsModified != RflagsBits.None || next.FlowControl != FlowControl.Next)
                break;
        }

        return readers > 0;
    }

    private static bool Writes(in Instruction instruction, Register register)
    {
        var info = new InstructionInfoFactory().GetInfo(instruction);
        return info.GetUsedRegisters().Any(used => used.Register.GetFullRegister() == register.GetFullRegister()
                                                   && used.Access is not (OpAccess.Read or OpAccess.CondRead));
    }

    private static bool TryBuildThunk(Site site, IntPtr table, IntPtr thunk, out byte[] code, out string reason)
    {
        code = [];
        var used = new HashSet<Register>();
        var factory = new InstructionInfoFactory();
        foreach (var instruction in site.Instructions)
        {
            foreach (var register in factory.GetInfo(instruction).GetUsedRegisters())
                used.Add(register.Register.GetFullRegister());
        }

        var free = s_Scratch.Where(it => !used.Contains(it)).Take(2).ToArray();
        if (free.Length < 2)
        {
            reason = "no scratch registers are free";
            return false;
        }

        var objectClass = new AssemblerRegister64(free[0]);
        var entry = new AssemblerRegister64(free[1]);
        var compare = site.Compare;
        var a = new Assembler(64);
        var done = a.CreateLabel();
        var next = a.CreateLabel();
        var hit = a.CreateLabel();
        var miss = a.CreateLabel();

        foreach (var instruction in site.Instructions)
            a.AddInstruction(instruction);
        a.je(done);

        // The pushes move rsp, so ReadSite never accepts a class operand relative to rsp
        a.push(objectClass);
        a.push(entry);
        if ((site.ClassOperand == 0 ? compare.Op0Kind : compare.Op1Kind) == OpKind.Register)
            a.mov(objectClass, new AssemblerRegister64(site.ClassOperand == 0 ? compare.Op0Register : compare.Op1Register));
        else
            a.AddInstruction(Instruction.Create(Code.Mov_r64_rm64, free[0],
                new MemoryOperand(compare.MemoryBase, compare.MemoryIndex, compare.MemoryIndexScale,
                    (long)compare.MemoryDisplacement64, compare.MemoryDisplSize)));
        a.mov(entry, (ulong)table);
        a.Label(ref next);
        a.cmp(__qword_ptr[entry], 0);
        a.je(miss);
        a.cmp(objectClass, __qword_ptr[entry]);
        a.je(hit);
        a.add(entry, 8);
        a.jmp(next);

        // pop leaves the flags alone, so a hit still reads as equal where the code resumes
        a.Label(ref hit);
        a.pop(entry);
        a.pop(objectClass);
        a.jmp(done);

        // rsp is never zero, so testing it reads as not equal
        a.Label(ref miss);
        a.pop(entry);
        a.pop(objectClass);
        a.test(rsp, rsp);

        a.Label(ref done);
        a.jmp((ulong)site.End);

        var writer = new BufferWriter();
        try
        {
            a.Assemble(writer, (ulong)thunk);
        }
        catch (Exception exception)
        {
            reason = $"the thunk does not assemble: {exception.Message}";
            return false;
        }

        if (writer.Bytes.Count > ThunkSize)
        {
            reason = $"the thunk takes {writer.Bytes.Count} bytes";
            return false;
        }

        code = writer.Bytes.ToArray();
        reason = "";
        return true;
    }

    private sealed class BufferWriter : CodeWriter
    {
        public List<byte> Bytes { get; } = [];

        public override void WriteByte(byte value)
        {
            Bytes.Add(value);
        }
    }

    private const uint PageExecuteReadWrite = 0x40;

    [DllImport("kernel32.dll")]
    private static extern bool VirtualProtect(IntPtr address, nuint size, uint protect, out uint oldProtect);

    [DllImport("kernel32.dll")]
    private static extern bool FlushInstructionCache(IntPtr process, IntPtr address, nuint size);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();
}
