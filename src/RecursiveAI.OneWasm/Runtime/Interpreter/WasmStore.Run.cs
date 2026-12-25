using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using RecursiveAI.OneWasm.Runtime;
using RecursiveAI.OneWasm.Runtime.Interpreter;

namespace RecursiveAI.OneWasm;

/// <content>The interpreter's dispatch loop.</content>
public sealed partial class WasmStore
{

    private static readonly byte[] NoMemory = [];

    // Operations of one or two numbers that are rare enough to cost a call.
    private static ulong Compute(Op op, ulong left, ulong right) => op switch
    {
        Op.I32DivS => (uint)Numerics.DivideSigned((int)left, (int)right),
        Op.I32DivU => (uint)left / Numerics.Divisor((uint)right),
        Op.I32RemS => (uint)Numerics.RemainderSigned((int)left, (int)right),
        Op.I32RemU => (uint)left % Numerics.Divisor((uint)right),
        Op.I32Rotl => BitOperations.RotateLeft((uint)left, (int)right),
        Op.I32Rotr => BitOperations.RotateRight((uint)left, (int)right),
        Op.I64DivS => (ulong)Numerics.DivideSigned((long)left, (long)right),
        Op.I64DivU => left / Numerics.Divisor(right),
        Op.I64RemS => (ulong)Numerics.RemainderSigned((long)left, (long)right),
        Op.I64RemU => left % Numerics.Divisor(right),
        Op.I64Rotl => BitOperations.RotateLeft(left, (int)right),
        Op.I64Rotr => BitOperations.RotateRight(left, (int)right),
        Op.I32Clz => (uint)BitOperations.LeadingZeroCount((uint)left),
        Op.I32Ctz => (uint)BitOperations.TrailingZeroCount((uint)left | 0x1_0000_0000UL),
        Op.I32Popcnt => (uint)BitOperations.PopCount((uint)left),
        Op.I64Clz => (uint)BitOperations.LeadingZeroCount(left),
        Op.I64Ctz => left == 0 ? 64UL : (uint)BitOperations.TrailingZeroCount(left),
        Op.I64Popcnt => (uint)BitOperations.PopCount(left),
        Op.I32TruncF32S => (uint)Numerics.ToInt32(Numerics.Single(left)),
        Op.I32TruncF32U => Numerics.ToUInt32(Numerics.Single(left)),
        Op.I32TruncF64S => (uint)Numerics.ToInt32(Numerics.Double(left)),
        Op.I32TruncF64U => Numerics.ToUInt32(Numerics.Double(left)),
        Op.I64TruncF32S => (ulong)Numerics.ToInt64(Numerics.Single(left)),
        Op.I64TruncF32U => Numerics.ToUInt64(Numerics.Single(left)),
        Op.I64TruncF64S => (ulong)Numerics.ToInt64(Numerics.Double(left)),
        Op.I64TruncF64U => Numerics.ToUInt64(Numerics.Double(left)),

        // .NET's float to integer casts saturate and give 0 for NaN, which is what these ask for.
        Op.I32TruncSatF32S => (uint)(int)Numerics.Single(left),
        Op.I32TruncSatF32U => (uint)Numerics.Single(left),
        Op.I32TruncSatF64S => (uint)(int)Numerics.Double(left),
        Op.I32TruncSatF64U => (uint)Numerics.Double(left),
        Op.I64TruncSatF32S => (ulong)(long)Numerics.Single(left),
        Op.I64TruncSatF32U => (ulong)Numerics.Single(left),
        Op.I64TruncSatF64S => (ulong)(long)Numerics.Double(left),
        Op.I64TruncSatF64U => (ulong)Numerics.Double(left),
        Op.F32ConvertI32S => BitConverter.SingleToUInt32Bits((int)left),
        Op.F32ConvertI32U => BitConverter.SingleToUInt32Bits((uint)left),
        Op.F32ConvertI64S => BitConverter.SingleToUInt32Bits((long)left),
        Op.F32ConvertI64U => BitConverter.SingleToUInt32Bits(left),
        Op.F64ConvertI64S => BitConverter.DoubleToUInt64Bits((long)left),
        Op.F64ConvertI64U => BitConverter.DoubleToUInt64Bits(left),
        _ => throw new InvalidOperationException($"No such operation: {op}."),
    };

    /// <summary>
    /// Runs the function whose frame has just been entered at <paramref name="fp"/> until it returns, with
    /// every call it makes from WebAssembly to WebAssembly.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Run(WasmInstance instance, FunctionCode function, int fp) =>
        Run(instance, function.Instructions, 0, fp, _frameCount);

    // The same from the instruction at pc, with the frames above baseFrames as callers to return to.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Run(WasmInstance instance, Instruction[] code, int pc, int fp, int baseFrames)
    {
        FunctionCode next;
        int target;
        int calleeBase;
        WasmFunction callee;
        Frame resume;
        Span<ulong> f;
        object?[] refs;
        byte[] memory;
        ulong address;
        float single;
        double number;

    Reload:
        f = _stack.AsSpan(fp);
        refs = _references;
        memory = instance.Memory is { } linear ? linear.Bytes : NoMemory;

        while (true)
        {
            ref readonly Instruction i = ref code[pc++];
            switch (i.Op)
            {
                case Op.Copy: f[i.A] = f[i.B]; continue;
                case Op.Const: f[i.A] = (uint)i.B | ((ulong)(uint)i.C << 32); continue;
                case Op.I32AddImm: f[i.A] = (uint)f[i.B] + (uint)i.C; continue;
                case Op.I32Add: f[i.A] = (uint)f[i.B] + (uint)f[i.C]; continue;
                case Op.I32Sub: f[i.A] = (uint)f[i.B] - (uint)f[i.C]; continue;
                case Op.I32SubImm: f[i.A] = (uint)f[i.B] - (uint)i.C; continue;
                case Op.I32Mul: f[i.A] = (uint)f[i.B] * (uint)f[i.C]; continue;
                case Op.I32MulImm: f[i.A] = (uint)f[i.B] * (uint)i.C; continue;
                case Op.I32And: f[i.A] = f[i.B] & f[i.C]; continue;
                case Op.I32AndImm: f[i.A] = (uint)f[i.B] & (uint)i.C; continue;
                case Op.I32Or: f[i.A] = f[i.B] | f[i.C]; continue;
                case Op.I32OrImm: f[i.A] = (uint)f[i.B] | (uint)i.C; continue;
                case Op.I32Xor: f[i.A] = f[i.B] ^ f[i.C]; continue;
                case Op.I32XorImm: f[i.A] = (uint)f[i.B] ^ (uint)i.C; continue;
                case Op.I32Shl: f[i.A] = (uint)f[i.B] << (int)f[i.C]; continue;
                case Op.I32ShlImm: f[i.A] = (uint)f[i.B] << i.C; continue;
                case Op.I32ShrS: f[i.A] = (uint)((int)f[i.B] >> (int)f[i.C]); continue;
                case Op.I32ShrSImm: f[i.A] = (uint)((int)f[i.B] >> i.C); continue;
                case Op.I32ShrU: f[i.A] = (uint)f[i.B] >> (int)f[i.C]; continue;
                case Op.I32ShrUImm: f[i.A] = (uint)f[i.B] >> i.C; continue;

                case Op.BranchI32Eq: if (!((uint)f[i.A] == (uint)f[i.B])) { continue; } target = i.C; goto Taken;
                case Op.BranchI32Ne: if (!((uint)f[i.A] != (uint)f[i.B])) { continue; } target = i.C; goto Taken;
                case Op.BranchI32LtS: if (!((int)f[i.A] < (int)f[i.B])) { continue; } target = i.C; goto Taken;
                case Op.BranchI32LtU: if (!((uint)f[i.A] < (uint)f[i.B])) { continue; } target = i.C; goto Taken;
                case Op.BranchI32GtS: if (!((int)f[i.A] > (int)f[i.B])) { continue; } target = i.C; goto Taken;
                case Op.BranchI32GtU: if (!((uint)f[i.A] > (uint)f[i.B])) { continue; } target = i.C; goto Taken;
                case Op.BranchI32LeS: if (!((int)f[i.A] <= (int)f[i.B])) { continue; } target = i.C; goto Taken;
                case Op.BranchI32LeU: if (!((uint)f[i.A] <= (uint)f[i.B])) { continue; } target = i.C; goto Taken;
                case Op.BranchI32GeS: if (!((int)f[i.A] >= (int)f[i.B])) { continue; } target = i.C; goto Taken;
                case Op.BranchI32GeU: if (!((uint)f[i.A] >= (uint)f[i.B])) { continue; } target = i.C; goto Taken;
                case Op.BranchI32EqImm: if (!((uint)f[i.A] == (uint)i.B)) { continue; } target = i.C; goto Taken;
                case Op.BranchI32NeImm: if (!((uint)f[i.A] != (uint)i.B)) { continue; } target = i.C; goto Taken;
                case Op.BranchI32LtSImm: if (!((int)f[i.A] < (int)i.B)) { continue; } target = i.C; goto Taken;
                case Op.BranchI32LtUImm: if (!((uint)f[i.A] < (uint)i.B)) { continue; } target = i.C; goto Taken;
                case Op.BranchI32GtSImm: if (!((int)f[i.A] > (int)i.B)) { continue; } target = i.C; goto Taken;
                case Op.BranchI32GtUImm: if (!((uint)f[i.A] > (uint)i.B)) { continue; } target = i.C; goto Taken;
                case Op.BranchI32LeSImm: if (!((int)f[i.A] <= (int)i.B)) { continue; } target = i.C; goto Taken;
                case Op.BranchI32LeUImm: if (!((uint)f[i.A] <= (uint)i.B)) { continue; } target = i.C; goto Taken;
                case Op.BranchI32GeSImm: if (!((int)f[i.A] >= (int)i.B)) { continue; } target = i.C; goto Taken;
                case Op.BranchI32GeUImm: if (!((uint)f[i.A] >= (uint)i.B)) { continue; } target = i.C; goto Taken;
                case Op.Jump: target = i.C; goto Taken;
                case Op.BranchIfNonZero: if ((uint)f[i.A] == 0) { continue; } target = i.C; goto Taken;
                case Op.BranchIfZero: if ((uint)f[i.A] != 0) { continue; } target = i.C; goto Taken;
                case Op.MoveJump: f[i.A] = f[i.B]; target = i.C; goto Taken;

                case Op.Load32:
                    address = (ulong)(uint)f[i.B] + (uint)i.C;
                    if (address + 4 > (ulong)memory.Length)
                    {
                        goto OutOfBounds;
                    }

                    f[i.A] = BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(memory, (int)address, 4));
                    continue;
                case Op.Load64:
                    address = (ulong)(uint)f[i.B] + (uint)i.C;
                    if (address + 8 > (ulong)memory.Length)
                    {
                        goto OutOfBounds;
                    }

                    f[i.A] = BinaryPrimitives.ReadUInt64LittleEndian(new ReadOnlySpan<byte>(memory, (int)address, 8));
                    continue;
                case Op.Load8U:
                    address = (ulong)(uint)f[i.B] + (uint)i.C;
                    if (address + 1 > (ulong)memory.Length)
                    {
                        goto OutOfBounds;
                    }

                    f[i.A] = memory[(int)address];
                    continue;
                case Op.Load8S:
                    address = (ulong)(uint)f[i.B] + (uint)i.C;
                    if (address + 1 > (ulong)memory.Length)
                    {
                        goto OutOfBounds;
                    }

                    f[i.A] = (ulong)(sbyte)memory[(int)address];
                    continue;
                case Op.Store32:
                    address = (ulong)(uint)f[i.A] + (uint)i.C;
                    if (address + 4 > (ulong)memory.Length)
                    {
                        goto OutOfBounds;
                    }

                    BinaryPrimitives.WriteUInt32LittleEndian(memory.AsSpan((int)address), (uint)f[i.B]);
                    continue;
                case Op.Store64:
                    address = (ulong)(uint)f[i.A] + (uint)i.C;
                    if (address + 8 > (ulong)memory.Length)
                    {
                        goto OutOfBounds;
                    }

                    BinaryPrimitives.WriteUInt64LittleEndian(memory.AsSpan((int)address), f[i.B]);
                    continue;
                case Op.Store8:
                    address = (ulong)(uint)f[i.A] + (uint)i.C;
                    if (address + 1 > (ulong)memory.Length)
                    {
                        goto OutOfBounds;
                    }

                    memory[(int)address] = (byte)f[i.B];
                    continue;
                case Op.Store8Imm:
                    address = (ulong)(uint)f[i.A] + (uint)i.C;
                    if (address + 1 > (ulong)memory.Length)
                    {
                        goto OutOfBounds;
                    }

                    memory[(int)address] = (byte)i.B;
                    continue;
                case Op.Load16U:
                    address = (ulong)(uint)f[i.B] + (uint)i.C;
                    if (address + 2 > (ulong)memory.Length)
                    {
                        goto OutOfBounds;
                    }

                    f[i.A] = BinaryPrimitives.ReadUInt16LittleEndian(new ReadOnlySpan<byte>(memory, (int)address, 2));
                    continue;
                case Op.Load16S:
                    address = (ulong)(uint)f[i.B] + (uint)i.C;
                    if (address + 2 > (ulong)memory.Length)
                    {
                        goto OutOfBounds;
                    }

                    f[i.A] = (ulong)BinaryPrimitives.ReadInt16LittleEndian(new ReadOnlySpan<byte>(memory, (int)address, 2));
                    continue;
                case Op.Load32S:
                    address = (ulong)(uint)f[i.B] + (uint)i.C;
                    if (address + 4 > (ulong)memory.Length)
                    {
                        goto OutOfBounds;
                    }

                    f[i.A] = (ulong)BinaryPrimitives.ReadInt32LittleEndian(new ReadOnlySpan<byte>(memory, (int)address, 4));
                    continue;
                case Op.Store16:
                    address = (ulong)(uint)f[i.A] + (uint)i.C;
                    if (address + 2 > (ulong)memory.Length)
                    {
                        goto OutOfBounds;
                    }

                    BinaryPrimitives.WriteUInt16LittleEndian(memory.AsSpan((int)address), (ushort)f[i.B]);
                    continue;
                case Op.Store32Imm:
                    address = (ulong)(uint)f[i.A] + (uint)i.C;
                    if (address + 4 > (ulong)memory.Length)
                    {
                        goto OutOfBounds;
                    }

                    BinaryPrimitives.WriteInt32LittleEndian(memory.AsSpan((int)address), i.B);
                    continue;

                case Op.Return: goto Return;
                case Op.ReturnOne: f[0] = f[i.A]; goto Return;

                case Op.Call:
                    callee = instance.Functions[i.B];
                    calleeBase = fp + i.A;
                    goto Call;
                case Op.CallIndirect:
                    callee = IndirectCallee(instance, 0, (uint)f[i.C], i.B);
                    calleeBase = fp + i.A;
                    goto Call;
                case Op.CallIndirectTable:
                    callee = IndirectCallee(instance, code[pc++].A, (uint)f[i.C], i.B);
                    calleeBase = fp + i.A;
                    goto Call;

                case Op.CallRef:
                    callee = Referenced(refs[fp + i.C]);
                    calleeBase = fp + i.A;
                    goto Call;

                case Op.ReturnCallRef:
                    callee = Referenced(refs[fp + i.C]);
                    calleeBase = fp + i.A;
                    goto TailCall;

                case Op.GlobalGet: f[i.A] = instance.Globals[i.B].Low; continue;
                case Op.GlobalSet: instance.Globals[i.B].Low = f[i.A]; continue;
                case Op.Select: if ((uint)f[i.C] == 0) { f[i.A] = f[i.B]; } continue;

                // The entry taken runs like any other instruction.
                case Op.BranchTable: pc += (int)Math.Min((uint)f[i.A], (uint)i.B); continue;

                case Op.F64Add: number = BitConverter.UInt64BitsToDouble(f[i.B]) + BitConverter.UInt64BitsToDouble(f[i.C]); goto StoreDouble;
                case Op.F32Add: single = BitConverter.UInt32BitsToSingle((uint)f[i.B]) + BitConverter.UInt32BitsToSingle((uint)f[i.C]); goto StoreSingle;
                case Op.F64Mul: number = BitConverter.UInt64BitsToDouble(f[i.B]) * BitConverter.UInt64BitsToDouble(f[i.C]); goto StoreDouble;
                case Op.F32Mul: single = BitConverter.UInt32BitsToSingle((uint)f[i.B]) * BitConverter.UInt32BitsToSingle((uint)f[i.C]); goto StoreSingle;
                case Op.F64Sub: number = BitConverter.UInt64BitsToDouble(f[i.B]) - BitConverter.UInt64BitsToDouble(f[i.C]); goto StoreDouble;
                case Op.F32Sub: single = BitConverter.UInt32BitsToSingle((uint)f[i.B]) - BitConverter.UInt32BitsToSingle((uint)f[i.C]); goto StoreSingle;
                case Op.F64Div: number = BitConverter.UInt64BitsToDouble(f[i.B]) / BitConverter.UInt64BitsToDouble(f[i.C]); goto StoreDouble;
                case Op.F32Div: single = BitConverter.UInt32BitsToSingle((uint)f[i.B]) / BitConverter.UInt32BitsToSingle((uint)f[i.C]); goto StoreSingle;
                case Op.F64Min: number = Math.Min(BitConverter.UInt64BitsToDouble(f[i.B]), BitConverter.UInt64BitsToDouble(f[i.C])); goto StoreDouble;
                case Op.F32Min: single = MathF.Min(BitConverter.UInt32BitsToSingle((uint)f[i.B]), BitConverter.UInt32BitsToSingle((uint)f[i.C])); goto StoreSingle;
                case Op.F64Max: number = Math.Max(BitConverter.UInt64BitsToDouble(f[i.B]), BitConverter.UInt64BitsToDouble(f[i.C])); goto StoreDouble;
                case Op.F32Max: single = MathF.Max(BitConverter.UInt32BitsToSingle((uint)f[i.B]), BitConverter.UInt32BitsToSingle((uint)f[i.C])); goto StoreSingle;
                case Op.F64Sqrt: number = Math.Sqrt(BitConverter.UInt64BitsToDouble(f[i.B])); goto StoreDouble;
                case Op.F32Sqrt: single = MathF.Sqrt(BitConverter.UInt32BitsToSingle((uint)f[i.B])); goto StoreSingle;
                case Op.F64Ceil: number = Math.Ceiling(BitConverter.UInt64BitsToDouble(f[i.B])); goto StoreDouble;
                case Op.F32Ceil: single = MathF.Ceiling(BitConverter.UInt32BitsToSingle((uint)f[i.B])); goto StoreSingle;
                case Op.F64Floor: number = Math.Floor(BitConverter.UInt64BitsToDouble(f[i.B])); goto StoreDouble;
                case Op.F32Floor: single = MathF.Floor(BitConverter.UInt32BitsToSingle((uint)f[i.B])); goto StoreSingle;
                case Op.F64Trunc: number = Math.Truncate(BitConverter.UInt64BitsToDouble(f[i.B])); goto StoreDouble;
                case Op.F32Trunc: single = MathF.Truncate(BitConverter.UInt32BitsToSingle((uint)f[i.B])); goto StoreSingle;
                case Op.F64Nearest: number = Math.Round(BitConverter.UInt64BitsToDouble(f[i.B]), MidpointRounding.ToEven); goto StoreDouble;
                case Op.F32Nearest: single = MathF.Round(BitConverter.UInt32BitsToSingle((uint)f[i.B]), MidpointRounding.ToEven); goto StoreSingle;
                case Op.F64PromoteF32: number = BitConverter.UInt32BitsToSingle((uint)f[i.B]); goto StoreDouble;
                case Op.F32DemoteF64: single = (float)BitConverter.UInt64BitsToDouble(f[i.B]); goto StoreSingle;
                case Op.F64ConvertI32S: number = (int)f[i.B]; goto StoreDouble;
                case Op.F64ConvertI32U: number = (uint)f[i.B]; goto StoreDouble;
                case Op.F32Copysign: f[i.A] = ((uint)f[i.B] & 0x7FFF_FFFF) | ((uint)f[i.C] & 0x8000_0000); continue;
                case Op.F64Copysign: f[i.A] = (f[i.B] & 0x7FFF_FFFF_FFFF_FFFF) | (f[i.C] & 0x8000_0000_0000_0000); continue;
                case Op.F32Abs: f[i.A] = (uint)f[i.B] & 0x7FFF_FFFF; continue;
                case Op.F32Neg: f[i.A] = (uint)f[i.B] ^ 0x8000_0000; continue;
                case Op.F64Abs: f[i.A] = f[i.B] & 0x7FFF_FFFF_FFFF_FFFF; continue;
                case Op.F64Neg: f[i.A] = f[i.B] ^ 0x8000_0000_0000_0000; continue;
                case Op.F32Eq: f[i.A] = BitConverter.UInt32BitsToSingle((uint)f[i.B]) == BitConverter.UInt32BitsToSingle((uint)f[i.C]) ? 1UL : 0; continue;
                case Op.F64Eq: f[i.A] = BitConverter.UInt64BitsToDouble(f[i.B]) == BitConverter.UInt64BitsToDouble(f[i.C]) ? 1UL : 0; continue;
                case Op.F32Ne: f[i.A] = BitConverter.UInt32BitsToSingle((uint)f[i.B]) != BitConverter.UInt32BitsToSingle((uint)f[i.C]) ? 1UL : 0; continue;
                case Op.F64Ne: f[i.A] = BitConverter.UInt64BitsToDouble(f[i.B]) != BitConverter.UInt64BitsToDouble(f[i.C]) ? 1UL : 0; continue;
                case Op.F32Lt: f[i.A] = BitConverter.UInt32BitsToSingle((uint)f[i.B]) < BitConverter.UInt32BitsToSingle((uint)f[i.C]) ? 1UL : 0; continue;
                case Op.F64Lt: f[i.A] = BitConverter.UInt64BitsToDouble(f[i.B]) < BitConverter.UInt64BitsToDouble(f[i.C]) ? 1UL : 0; continue;
                case Op.F32Gt: f[i.A] = BitConverter.UInt32BitsToSingle((uint)f[i.B]) > BitConverter.UInt32BitsToSingle((uint)f[i.C]) ? 1UL : 0; continue;
                case Op.F64Gt: f[i.A] = BitConverter.UInt64BitsToDouble(f[i.B]) > BitConverter.UInt64BitsToDouble(f[i.C]) ? 1UL : 0; continue;
                case Op.F32Le: f[i.A] = BitConverter.UInt32BitsToSingle((uint)f[i.B]) <= BitConverter.UInt32BitsToSingle((uint)f[i.C]) ? 1UL : 0; continue;
                case Op.F64Le: f[i.A] = BitConverter.UInt64BitsToDouble(f[i.B]) <= BitConverter.UInt64BitsToDouble(f[i.C]) ? 1UL : 0; continue;
                case Op.F32Ge: f[i.A] = BitConverter.UInt32BitsToSingle((uint)f[i.B]) >= BitConverter.UInt32BitsToSingle((uint)f[i.C]) ? 1UL : 0; continue;
                case Op.F64Ge: f[i.A] = BitConverter.UInt64BitsToDouble(f[i.B]) >= BitConverter.UInt64BitsToDouble(f[i.C]) ? 1UL : 0; continue;

                case Op.I32Eq: f[i.A] = (uint)f[i.B] == (uint)f[i.C] ? 1UL : 0; continue;
                case Op.I32Ne: f[i.A] = (uint)f[i.B] != (uint)f[i.C] ? 1UL : 0; continue;
                case Op.I32LtS: f[i.A] = (int)f[i.B] < (int)f[i.C] ? 1UL : 0; continue;
                case Op.I32LtU: f[i.A] = (uint)f[i.B] < (uint)f[i.C] ? 1UL : 0; continue;
                case Op.I32GtS: f[i.A] = (int)f[i.B] > (int)f[i.C] ? 1UL : 0; continue;
                case Op.I32GtU: f[i.A] = (uint)f[i.B] > (uint)f[i.C] ? 1UL : 0; continue;
                case Op.I32LeS: f[i.A] = (int)f[i.B] <= (int)f[i.C] ? 1UL : 0; continue;
                case Op.I32LeU: f[i.A] = (uint)f[i.B] <= (uint)f[i.C] ? 1UL : 0; continue;
                case Op.I32GeS: f[i.A] = (int)f[i.B] >= (int)f[i.C] ? 1UL : 0; continue;
                case Op.I32GeU: f[i.A] = (uint)f[i.B] >= (uint)f[i.C] ? 1UL : 0; continue;
                case Op.I32EqImm: f[i.A] = (uint)f[i.B] == (uint)i.C ? 1UL : 0; continue;
                case Op.I32NeImm: f[i.A] = (uint)f[i.B] != (uint)i.C ? 1UL : 0; continue;
                case Op.I32LtSImm: f[i.A] = (int)f[i.B] < (int)i.C ? 1UL : 0; continue;
                case Op.I32LtUImm: f[i.A] = (uint)f[i.B] < (uint)i.C ? 1UL : 0; continue;
                case Op.I32GtSImm: f[i.A] = (int)f[i.B] > (int)i.C ? 1UL : 0; continue;
                case Op.I32GtUImm: f[i.A] = (uint)f[i.B] > (uint)i.C ? 1UL : 0; continue;
                case Op.I32LeSImm: f[i.A] = (int)f[i.B] <= (int)i.C ? 1UL : 0; continue;
                case Op.I32LeUImm: f[i.A] = (uint)f[i.B] <= (uint)i.C ? 1UL : 0; continue;
                case Op.I32GeSImm: f[i.A] = (int)f[i.B] >= (int)i.C ? 1UL : 0; continue;
                case Op.I32GeUImm: f[i.A] = (uint)f[i.B] >= (uint)i.C ? 1UL : 0; continue;

                case Op.I32Eqz: f[i.A] = (uint)f[i.B] == 0 ? 1UL : 0; continue;
                case Op.I64Eqz: f[i.A] = f[i.B] == 0 ? 1UL : 0; continue;
                case Op.Extend8S: f[i.A] = (ulong)(sbyte)f[i.B]; continue;
                case Op.Extend16S: f[i.A] = (ulong)(short)f[i.B]; continue;
                case Op.Extend32S: f[i.A] = (ulong)(int)f[i.B]; continue;
                case Op.Extend32U: f[i.A] = (uint)f[i.B]; continue;
                case Op.I64Add: f[i.A] = f[i.B] + f[i.C]; continue;
                case Op.I64AddImm: f[i.A] = f[i.B] + (ulong)(long)i.C; continue;
                case Op.I64Sub: f[i.A] = f[i.B] - f[i.C]; continue;
                case Op.I64SubImm: f[i.A] = f[i.B] - (ulong)(long)i.C; continue;
                case Op.I64Mul: f[i.A] = f[i.B] * f[i.C]; continue;
                case Op.I64MulImm: f[i.A] = f[i.B] * (ulong)(long)i.C; continue;
                case Op.I64And: f[i.A] = f[i.B] & f[i.C]; continue;
                case Op.I64AndImm: f[i.A] = f[i.B] & (ulong)(long)i.C; continue;
                case Op.I64Or: f[i.A] = f[i.B] | f[i.C]; continue;
                case Op.I64OrImm: f[i.A] = f[i.B] | (ulong)(long)i.C; continue;
                case Op.I64Xor: f[i.A] = f[i.B] ^ f[i.C]; continue;
                case Op.I64XorImm: f[i.A] = f[i.B] ^ (ulong)(long)i.C; continue;
                case Op.I64Shl: f[i.A] = f[i.B] << (int)f[i.C]; continue;
                case Op.I64ShlImm: f[i.A] = f[i.B] << i.C; continue;
                case Op.I64ShrS: f[i.A] = (ulong)((long)f[i.B] >> (int)f[i.C]); continue;
                case Op.I64ShrSImm: f[i.A] = (ulong)((long)f[i.B] >> i.C); continue;
                case Op.I64ShrU: f[i.A] = f[i.B] >> (int)f[i.C]; continue;
                case Op.I64ShrUImm: f[i.A] = f[i.B] >> i.C; continue;
                case Op.I64Eq: f[i.A] = f[i.B] == f[i.C] ? 1UL : 0; continue;
                case Op.I64Ne: f[i.A] = f[i.B] != f[i.C] ? 1UL : 0; continue;
                case Op.I64LtS: f[i.A] = (long)f[i.B] < (long)f[i.C] ? 1UL : 0; continue;
                case Op.I64LtU: f[i.A] = f[i.B] < f[i.C] ? 1UL : 0; continue;
                case Op.I64GtS: f[i.A] = (long)f[i.B] > (long)f[i.C] ? 1UL : 0; continue;
                case Op.I64GtU: f[i.A] = f[i.B] > f[i.C] ? 1UL : 0; continue;
                case Op.I64LeS: f[i.A] = (long)f[i.B] <= (long)f[i.C] ? 1UL : 0; continue;
                case Op.I64LeU: f[i.A] = f[i.B] <= f[i.C] ? 1UL : 0; continue;
                case Op.I64GeS: f[i.A] = (long)f[i.B] >= (long)f[i.C] ? 1UL : 0; continue;
                case Op.I64GeU: f[i.A] = f[i.B] >= f[i.C] ? 1UL : 0; continue;


                case Op.MemorySize: f[i.A] = (uint)(memory.Length / WasmMemory.PageSize); continue;
                case Op.MemoryGrow:
                    // The host's code runs during the growth and may replace the stack, so its slot is found after.
                    int before = Grow(instance.Memories[i.C], (uint)f[i.B]);
                    _stack[fp + i.A] = (uint)before;
                    goto Reload;

                case Op.UseMemory: memory = instance.Memories[i.A].Bytes; continue;
                case Op.ClampAddress: f[i.A] = Math.Min(f[i.B], uint.MaxValue); continue;

                case Op.SelectReference: if ((uint)f[i.C] == 0) { refs[fp + i.A] = refs[fp + i.B]; } continue;
                case Op.CopyReference: refs[fp + i.A] = refs[fp + i.B]; continue;
                case Op.CopyMany:
                    f.Slice(i.B, i.C).CopyTo(f[i.A..]);
                    refs.AsSpan(fp + i.B, i.C).CopyTo(refs.AsSpan(fp + i.A));
                    continue;
                case Op.GlobalGetReference: refs[fp + i.A] = instance.Globals[i.B].Reference; continue;
                case Op.GlobalSetReference: instance.Globals[i.B].Reference = refs[fp + i.A]; continue;
                case Op.GlobalGetVector:
                    f[i.A] = instance.Globals[i.B].Low;
                    f[i.A + 1] = instance.Globals[i.B].High;
                    continue;
                case Op.GlobalSetVector:
                    instance.Globals[i.B].Low = f[i.A];
                    instance.Globals[i.B].High = f[i.A + 1];
                    continue;

                case Op.ReturnCall:
                    callee = instance.Functions[i.B];
                    calleeBase = fp + i.A;
                    goto TailCall;
                case Op.ReturnCallIndirect:
                    callee = IndirectCallee(instance, code[pc].A, (uint)f[i.C], i.B);
                    calleeBase = fp + i.A;
                    goto TailCall;

                case Op.Throw:
                case Op.ThrowRef:
                case Op.Rethrow:
                    resume = Raise(instance, code, pc, fp, baseFrames, false);
                    goto Resume;

                case Op.Charge: Count(); continue;
                case Op.Unreachable: Traps.Throw(WasmTrapKind.Unreachable); continue;
                case Op.RefNull: refs[fp + i.A] = null; continue;
                case Op.RefIsNull: f[i.A] = refs[fp + i.B] is null ? 1UL : 0; continue;
                case Op.RefFunc: refs[fp + i.A] = instance.Functions[i.B]; continue;

                default:
                    // The rest of the operations that only compute a number.
                    if (i.Op <= Op.LastProducer)
                    {
                        f[i.A] = Compute(i.Op, f[i.B], f[i.C]);
                        continue;
                    }

                    // Making objects never replaces the stack or the memory, so nothing is loaded again.
                    if (i.Op >= Op.StructGet)
                    {
                        Object(instance, in i, f, fp);
                        continue;
                    }

                    Bulk(instance, in i, fp);
                    goto Reload;
            }

        StoreSingle:
            // A NaN is the only value unequal to itself; arithmetic gives the canonical one.
#pragma warning disable CS1718
            f[i.A] = single == single ? BitConverter.SingleToUInt32Bits(single) : Numerics.CanonicalNaN32;
            continue;

        StoreDouble:
            f[i.A] = number == number ? BitConverter.DoubleToUInt64Bits(number) : Numerics.CanonicalNaN64;
#pragma warning restore CS1718
            continue;

        OutOfBounds:
            Traps.Throw(WasmTrapKind.MemoryOutOfBounds);
            continue;

        Taken:
            // A jump backwards is a turn of a loop. Counted here, as Count does, so that it needs no call. The flag
            // is set when the store is terminated, and once a slice of work for a look at whether the loop is hot.
            if (target < pc && (--_fuel < 0 || _attention) && Turn(instance, code, target, fp))
            {
                if (_raisedTag is null)
                {
                    goto Return;
                }

                // It was this frame's compiled code that threw: the search goes on in its caller.
                _depth--;
                if (_frameCount == baseFrames)
                {
                    return;
                }

                ref Frame caller = ref _frames[--_frameCount];
                resume = Raise(caller.Instance, caller.Code, caller.Pc, caller.Base, baseFrames, true);
                goto Resume;
            }

            pc = target;
            continue;

        Call:
            if (callee.Instance is { } calleeInstance)
            {
                next = Enter(callee, calleeInstance, calleeBase);
                if (Compiling && TryCallCompiled(callee, calleeInstance, next, calleeBase))
                {
                    if (_raisedTag is null)
                    {
                        goto Reload;
                    }

                    resume = Raise(instance, code, pc, fp, baseFrames, true);
                    goto Resume;
                }

                PushFrame(instance, code, pc, fp);
                code = next.Instructions;
                instance = calleeInstance;
                fp = calleeBase;
                pc = 0;
            }
            else if (!TryCallHost(callee, calleeBase, instance))
            {
                resume = Raise(instance, code, pc, fp, baseFrames, true);
                goto Resume;
            }
            else if (_awaited is not null)
            {
                Pause(callee, instance, code, pc, fp, calleeBase, baseFrames, tail: false);
                return;
            }

            goto Reload;

        TailCall:
            MoveArguments(callee.FunctionType, calleeBase, fp);
            if (callee.Instance is { } tailInstance)
            {
                _depth--;
                code = Enter(callee, tailInstance, fp).Instructions;
                instance = tailInstance;
                pc = 0;
                goto Reload;
            }

            if (!TryCallHost(callee, fp, instance))
            {
                // This frame's handlers are gone with it: no instruction is at -1.
                resume = Raise(instance, code, 0, fp, baseFrames, true);
                goto Resume;
            }

            if (_awaited is not null)
            {
                Pause(callee, instance, code, 0, fp, fp, baseFrames, tail: true);
                return;
            }

            goto Return;

        Resume:
            // Nothing here caught it: it is left raised for whoever called.
            if (resume.Code is null)
            {
                return;
            }

            instance = resume.Instance;
            code = resume.Code;
            pc = resume.Pc;
            fp = resume.Base;
            goto Reload;

        Return:
            _depth--;
            if (_frameCount == baseFrames)
            {
                return;
            }

            ref Frame frame = ref _frames[--_frameCount];
            instance = frame.Instance;
            code = frame.Code;
            pc = frame.Pc;
            fp = frame.Base;
            goto Reload;
        }
    }
}
