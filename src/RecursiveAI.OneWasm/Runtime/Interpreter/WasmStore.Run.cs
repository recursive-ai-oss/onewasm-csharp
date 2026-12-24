using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using RecursiveAI.OneWasm.Runtime;
using RecursiveAI.OneWasm.Runtime.Interpreter;

namespace RecursiveAI.OneWasm;

/// <content>The interpreter's dispatch loop.</content>
public sealed partial class WasmStore
{
    // Where the effective address is out of bounds, so is its end: the sum of two 32-bit values and a size fits.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Address(byte[] memory, ulong slot, int offset, int size)
    {
        ulong address = (ulong)(uint)slot + (uint)offset;
        if (address + (uint)size > (ulong)memory.Length)
        {
            Traps.Throw(WasmTrapKind.MemoryOutOfBounds);
        }

        return (int)address;
    }

    /// <summary>
    /// Runs the function whose frame has just been entered at <paramref name="fp"/> until it returns, with
    /// every call it makes from WebAssembly to WebAssembly.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Run(WasmInstance instance, FunctionCode function, int fp)
    {
        int baseFrames = _frameCount;
        Instruction[] code = function.Instructions;
        FunctionCode next;
        int pc = 0;
        int target;
        int calleeBase;
        WasmFunction callee;
        Span<ulong> f;
        object?[] refs;
        byte[] memory;

    Reload:
        f = _stack.AsSpan(fp);
        refs = _references;
        memory = instance.MemoryBytes;

        while (true)
        {
            ref readonly Instruction i = ref code[pc++];
            switch (i.Op)
            {
                case Op.Const: f[i.A] = (uint)i.B | ((ulong)(uint)i.C << 32); continue;
                case Op.Copy: f[i.A] = f[i.B]; continue;

                case Op.I32Add: f[i.A] = (uint)f[i.B] + (uint)f[i.C]; continue;
                case Op.I32Sub: f[i.A] = (uint)f[i.B] - (uint)f[i.C]; continue;
                case Op.I32Mul: f[i.A] = (uint)f[i.B] * (uint)f[i.C]; continue;
                case Op.I32DivS: f[i.A] = (uint)Numerics.DivideSigned((int)f[i.B], (int)f[i.C]); continue;
                case Op.I32DivU: f[i.A] = (uint)f[i.B] / Numerics.Divisor((uint)f[i.C]); continue;
                case Op.I32RemS: f[i.A] = (uint)Numerics.RemainderSigned((int)f[i.B], (int)f[i.C]); continue;
                case Op.I32RemU: f[i.A] = (uint)f[i.B] % Numerics.Divisor((uint)f[i.C]); continue;
                case Op.I32And: f[i.A] = f[i.B] & f[i.C]; continue;
                case Op.I32Or: f[i.A] = f[i.B] | f[i.C]; continue;
                case Op.I32Xor: f[i.A] = f[i.B] ^ f[i.C]; continue;
                case Op.I32Shl: f[i.A] = (uint)f[i.B] << (int)f[i.C]; continue;
                case Op.I32ShrS: f[i.A] = (uint)((int)f[i.B] >> (int)f[i.C]); continue;
                case Op.I32ShrU: f[i.A] = (uint)f[i.B] >> (int)f[i.C]; continue;
                case Op.I32Rotl: f[i.A] = BitOperations.RotateLeft((uint)f[i.B], (int)f[i.C]); continue;
                case Op.I32Rotr: f[i.A] = BitOperations.RotateRight((uint)f[i.B], (int)f[i.C]); continue;

                case Op.I64Add: f[i.A] = f[i.B] + f[i.C]; continue;
                case Op.I64Sub: f[i.A] = f[i.B] - f[i.C]; continue;
                case Op.I64Mul: f[i.A] = f[i.B] * f[i.C]; continue;
                case Op.I64DivS: f[i.A] = (ulong)Numerics.DivideSigned((long)f[i.B], (long)f[i.C]); continue;
                case Op.I64DivU: f[i.A] = f[i.B] / Numerics.Divisor(f[i.C]); continue;
                case Op.I64RemS: f[i.A] = (ulong)Numerics.RemainderSigned((long)f[i.B], (long)f[i.C]); continue;
                case Op.I64RemU: f[i.A] = f[i.B] % Numerics.Divisor(f[i.C]); continue;
                case Op.I64And: f[i.A] = f[i.B] & f[i.C]; continue;
                case Op.I64Or: f[i.A] = f[i.B] | f[i.C]; continue;
                case Op.I64Xor: f[i.A] = f[i.B] ^ f[i.C]; continue;
                case Op.I64Shl: f[i.A] = f[i.B] << (int)f[i.C]; continue;
                case Op.I64ShrS: f[i.A] = (ulong)((long)f[i.B] >> (int)f[i.C]); continue;
                case Op.I64ShrU: f[i.A] = f[i.B] >> (int)f[i.C]; continue;
                case Op.I64Rotl: f[i.A] = BitOperations.RotateLeft(f[i.B], (int)f[i.C]); continue;
                case Op.I64Rotr: f[i.A] = BitOperations.RotateRight(f[i.B], (int)f[i.C]); continue;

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

                case Op.F32Eq: f[i.A] = Numerics.Single(f[i.B]) == Numerics.Single(f[i.C]) ? 1UL : 0; continue;
                case Op.F32Ne: f[i.A] = Numerics.Single(f[i.B]) != Numerics.Single(f[i.C]) ? 1UL : 0; continue;
                case Op.F32Lt: f[i.A] = Numerics.Single(f[i.B]) < Numerics.Single(f[i.C]) ? 1UL : 0; continue;
                case Op.F32Gt: f[i.A] = Numerics.Single(f[i.B]) > Numerics.Single(f[i.C]) ? 1UL : 0; continue;
                case Op.F32Le: f[i.A] = Numerics.Single(f[i.B]) <= Numerics.Single(f[i.C]) ? 1UL : 0; continue;
                case Op.F32Ge: f[i.A] = Numerics.Single(f[i.B]) >= Numerics.Single(f[i.C]) ? 1UL : 0; continue;
                case Op.F64Eq: f[i.A] = Numerics.Double(f[i.B]) == Numerics.Double(f[i.C]) ? 1UL : 0; continue;
                case Op.F64Ne: f[i.A] = Numerics.Double(f[i.B]) != Numerics.Double(f[i.C]) ? 1UL : 0; continue;
                case Op.F64Lt: f[i.A] = Numerics.Double(f[i.B]) < Numerics.Double(f[i.C]) ? 1UL : 0; continue;
                case Op.F64Gt: f[i.A] = Numerics.Double(f[i.B]) > Numerics.Double(f[i.C]) ? 1UL : 0; continue;
                case Op.F64Le: f[i.A] = Numerics.Double(f[i.B]) <= Numerics.Double(f[i.C]) ? 1UL : 0; continue;
                case Op.F64Ge: f[i.A] = Numerics.Double(f[i.B]) >= Numerics.Double(f[i.C]) ? 1UL : 0; continue;

                case Op.F32Add: f[i.A] = Numerics.Bits(Numerics.Single(f[i.B]) + Numerics.Single(f[i.C])); continue;
                case Op.F32Sub: f[i.A] = Numerics.Bits(Numerics.Single(f[i.B]) - Numerics.Single(f[i.C])); continue;
                case Op.F32Mul: f[i.A] = Numerics.Bits(Numerics.Single(f[i.B]) * Numerics.Single(f[i.C])); continue;
                case Op.F32Div: f[i.A] = Numerics.Bits(Numerics.Single(f[i.B]) / Numerics.Single(f[i.C])); continue;
                case Op.F32Min: f[i.A] = Numerics.Bits(MathF.Min(Numerics.Single(f[i.B]), Numerics.Single(f[i.C]))); continue;
                case Op.F32Max: f[i.A] = Numerics.Bits(MathF.Max(Numerics.Single(f[i.B]), Numerics.Single(f[i.C]))); continue;
                case Op.F32Copysign: f[i.A] = ((uint)f[i.B] & 0x7FFF_FFFF) | ((uint)f[i.C] & 0x8000_0000); continue;
                case Op.F64Add: f[i.A] = Numerics.Bits(Numerics.Double(f[i.B]) + Numerics.Double(f[i.C])); continue;
                case Op.F64Sub: f[i.A] = Numerics.Bits(Numerics.Double(f[i.B]) - Numerics.Double(f[i.C])); continue;
                case Op.F64Mul: f[i.A] = Numerics.Bits(Numerics.Double(f[i.B]) * Numerics.Double(f[i.C])); continue;
                case Op.F64Div: f[i.A] = Numerics.Bits(Numerics.Double(f[i.B]) / Numerics.Double(f[i.C])); continue;
                case Op.F64Min: f[i.A] = Numerics.Bits(Math.Min(Numerics.Double(f[i.B]), Numerics.Double(f[i.C]))); continue;
                case Op.F64Max: f[i.A] = Numerics.Bits(Math.Max(Numerics.Double(f[i.B]), Numerics.Double(f[i.C]))); continue;
                case Op.F64Copysign: f[i.A] = (f[i.B] & 0x7FFF_FFFF_FFFF_FFFF) | (f[i.C] & 0x8000_0000_0000_0000); continue;

                case Op.I32AddImm: f[i.A] = (uint)f[i.B] + (uint)i.C; continue;
                case Op.I32SubImm: f[i.A] = (uint)f[i.B] - (uint)i.C; continue;
                case Op.I32MulImm: f[i.A] = (uint)f[i.B] * (uint)i.C; continue;
                case Op.I32AndImm: f[i.A] = (uint)f[i.B] & (uint)i.C; continue;
                case Op.I32OrImm: f[i.A] = (uint)f[i.B] | (uint)i.C; continue;
                case Op.I32XorImm: f[i.A] = (uint)f[i.B] ^ (uint)i.C; continue;
                case Op.I32ShlImm: f[i.A] = (uint)f[i.B] << i.C; continue;
                case Op.I32ShrSImm: f[i.A] = (uint)((int)f[i.B] >> i.C); continue;
                case Op.I32ShrUImm: f[i.A] = (uint)f[i.B] >> i.C; continue;
                case Op.I64AddImm: f[i.A] = f[i.B] + (ulong)(long)i.C; continue;
                case Op.I64SubImm: f[i.A] = f[i.B] - (ulong)(long)i.C; continue;
                case Op.I64MulImm: f[i.A] = f[i.B] * (ulong)(long)i.C; continue;
                case Op.I64AndImm: f[i.A] = f[i.B] & (ulong)(long)i.C; continue;
                case Op.I64OrImm: f[i.A] = f[i.B] | (ulong)(long)i.C; continue;
                case Op.I64XorImm: f[i.A] = f[i.B] ^ (ulong)(long)i.C; continue;
                case Op.I64ShlImm: f[i.A] = f[i.B] << i.C; continue;
                case Op.I64ShrSImm: f[i.A] = (ulong)((long)f[i.B] >> i.C); continue;
                case Op.I64ShrUImm: f[i.A] = f[i.B] >> i.C; continue;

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
                case Op.I32Clz: f[i.A] = (uint)BitOperations.LeadingZeroCount((uint)f[i.B]); continue;
                case Op.I32Ctz: f[i.A] = (uint)BitOperations.TrailingZeroCount((uint)f[i.B] | 0x1_0000_0000UL); continue;
                case Op.I32Popcnt: f[i.A] = (uint)BitOperations.PopCount((uint)f[i.B]); continue;
                case Op.I64Clz: f[i.A] = (uint)BitOperations.LeadingZeroCount(f[i.B]); continue;
                case Op.I64Ctz: f[i.A] = f[i.B] == 0 ? 64UL : (uint)BitOperations.TrailingZeroCount(f[i.B]); continue;
                case Op.I64Popcnt: f[i.A] = (uint)BitOperations.PopCount(f[i.B]); continue;
                case Op.Extend8S: f[i.A] = (ulong)(sbyte)f[i.B]; continue;
                case Op.Extend16S: f[i.A] = (ulong)(short)f[i.B]; continue;
                case Op.Extend32S: f[i.A] = (ulong)(int)f[i.B]; continue;
                case Op.Extend32U: f[i.A] = (uint)f[i.B]; continue;
                case Op.F32Abs: f[i.A] = (uint)f[i.B] & 0x7FFF_FFFF; continue;
                case Op.F32Neg: f[i.A] = (uint)f[i.B] ^ 0x8000_0000; continue;
                case Op.F32Ceil: f[i.A] = Numerics.Bits(MathF.Ceiling(Numerics.Single(f[i.B]))); continue;
                case Op.F32Floor: f[i.A] = Numerics.Bits(MathF.Floor(Numerics.Single(f[i.B]))); continue;
                case Op.F32Trunc: f[i.A] = Numerics.Bits(MathF.Truncate(Numerics.Single(f[i.B]))); continue;
                case Op.F32Nearest: f[i.A] = Numerics.Bits(MathF.Round(Numerics.Single(f[i.B]), MidpointRounding.ToEven)); continue;
                case Op.F32Sqrt: f[i.A] = Numerics.Bits(MathF.Sqrt(Numerics.Single(f[i.B]))); continue;
                case Op.F64Abs: f[i.A] = f[i.B] & 0x7FFF_FFFF_FFFF_FFFF; continue;
                case Op.F64Neg: f[i.A] = f[i.B] ^ 0x8000_0000_0000_0000; continue;
                case Op.F64Ceil: f[i.A] = Numerics.Bits(Math.Ceiling(Numerics.Double(f[i.B]))); continue;
                case Op.F64Floor: f[i.A] = Numerics.Bits(Math.Floor(Numerics.Double(f[i.B]))); continue;
                case Op.F64Trunc: f[i.A] = Numerics.Bits(Math.Truncate(Numerics.Double(f[i.B]))); continue;
                case Op.F64Nearest: f[i.A] = Numerics.Bits(Math.Round(Numerics.Double(f[i.B]), MidpointRounding.ToEven)); continue;
                case Op.F64Sqrt: f[i.A] = Numerics.Bits(Math.Sqrt(Numerics.Double(f[i.B]))); continue;
                case Op.I32TruncF32S: f[i.A] = (uint)Numerics.ToInt32(Numerics.Single(f[i.B])); continue;
                case Op.I32TruncF32U: f[i.A] = Numerics.ToUInt32(Numerics.Single(f[i.B])); continue;
                case Op.I32TruncF64S: f[i.A] = (uint)Numerics.ToInt32(Numerics.Double(f[i.B])); continue;
                case Op.I32TruncF64U: f[i.A] = Numerics.ToUInt32(Numerics.Double(f[i.B])); continue;
                case Op.I64TruncF32S: f[i.A] = (ulong)Numerics.ToInt64(Numerics.Single(f[i.B])); continue;
                case Op.I64TruncF32U: f[i.A] = Numerics.ToUInt64(Numerics.Single(f[i.B])); continue;
                case Op.I64TruncF64S: f[i.A] = (ulong)Numerics.ToInt64(Numerics.Double(f[i.B])); continue;
                case Op.I64TruncF64U: f[i.A] = Numerics.ToUInt64(Numerics.Double(f[i.B])); continue;
                case Op.I32TruncSatF32S: f[i.A] = (uint)(int)Numerics.Single(f[i.B]); continue;
                case Op.I32TruncSatF32U: f[i.A] = (uint)Numerics.Single(f[i.B]); continue;
                case Op.I32TruncSatF64S: f[i.A] = (uint)(int)Numerics.Double(f[i.B]); continue;
                case Op.I32TruncSatF64U: f[i.A] = (uint)Numerics.Double(f[i.B]); continue;
                case Op.I64TruncSatF32S: f[i.A] = (ulong)(long)Numerics.Single(f[i.B]); continue;
                case Op.I64TruncSatF32U: f[i.A] = (ulong)Numerics.Single(f[i.B]); continue;
                case Op.I64TruncSatF64S: f[i.A] = (ulong)(long)Numerics.Double(f[i.B]); continue;
                case Op.I64TruncSatF64U: f[i.A] = (ulong)Numerics.Double(f[i.B]); continue;
                case Op.F32ConvertI32S: f[i.A] = BitConverter.SingleToUInt32Bits((int)f[i.B]); continue;
                case Op.F32ConvertI32U: f[i.A] = BitConverter.SingleToUInt32Bits((uint)f[i.B]); continue;
                case Op.F32ConvertI64S: f[i.A] = BitConverter.SingleToUInt32Bits((long)f[i.B]); continue;
                case Op.F32ConvertI64U: f[i.A] = BitConverter.SingleToUInt32Bits(f[i.B]); continue;
                case Op.F32DemoteF64: f[i.A] = Numerics.Bits((float)Numerics.Double(f[i.B])); continue;
                case Op.F64ConvertI32S: f[i.A] = BitConverter.DoubleToUInt64Bits((int)f[i.B]); continue;
                case Op.F64ConvertI32U: f[i.A] = BitConverter.DoubleToUInt64Bits((uint)f[i.B]); continue;
                case Op.F64ConvertI64S: f[i.A] = BitConverter.DoubleToUInt64Bits((long)f[i.B]); continue;
                case Op.F64ConvertI64U: f[i.A] = BitConverter.DoubleToUInt64Bits(f[i.B]); continue;
                case Op.F64PromoteF32: f[i.A] = Numerics.Bits((double)Numerics.Single(f[i.B])); continue;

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

                case Op.Load8S: f[i.A] = (ulong)(sbyte)memory[Address(memory, f[i.B], i.C, 1)]; continue;
                case Op.Load8U: f[i.A] = memory[Address(memory, f[i.B], i.C, 1)]; continue;
                case Op.Load16S: f[i.A] = (ulong)BinaryPrimitives.ReadInt16LittleEndian(memory.AsSpan(Address(memory, f[i.B], i.C, 2))); continue;
                case Op.Load16U: f[i.A] = BinaryPrimitives.ReadUInt16LittleEndian(memory.AsSpan(Address(memory, f[i.B], i.C, 2))); continue;
                case Op.Load32: f[i.A] = BinaryPrimitives.ReadUInt32LittleEndian(memory.AsSpan(Address(memory, f[i.B], i.C, 4))); continue;
                case Op.Load32S: f[i.A] = (ulong)BinaryPrimitives.ReadInt32LittleEndian(memory.AsSpan(Address(memory, f[i.B], i.C, 4))); continue;
                case Op.Load64: f[i.A] = BinaryPrimitives.ReadUInt64LittleEndian(memory.AsSpan(Address(memory, f[i.B], i.C, 8))); continue;
                case Op.Store8: memory[Address(memory, f[i.A], i.C, 1)] = (byte)f[i.B]; continue;
                case Op.Store16: BinaryPrimitives.WriteUInt16LittleEndian(memory.AsSpan(Address(memory, f[i.A], i.C, 2)), (ushort)f[i.B]); continue;
                case Op.Store32: BinaryPrimitives.WriteUInt32LittleEndian(memory.AsSpan(Address(memory, f[i.A], i.C, 4)), (uint)f[i.B]); continue;
                case Op.Store64: BinaryPrimitives.WriteUInt64LittleEndian(memory.AsSpan(Address(memory, f[i.A], i.C, 8)), f[i.B]); continue;
                case Op.Store8Imm: memory[Address(memory, f[i.A], i.C, 1)] = (byte)i.B; continue;
                case Op.Store32Imm: BinaryPrimitives.WriteInt32LittleEndian(memory.AsSpan(Address(memory, f[i.A], i.C, 4)), i.B); continue;

                case Op.MemorySize: f[i.A] = (uint)(memory.Length / WasmMemory.PageSize); continue;
                case Op.MemoryGrow:
                    // The host's code runs during the growth and may replace the stack, so its slot is found after.
                    int before = GrowMemory(instance, (uint)f[i.B]);
                    _stack[fp + i.A] = (uint)before;
                    goto Reload;

                case Op.Select: if ((uint)f[i.C] == 0) { f[i.A] = f[i.B]; } continue;
                case Op.SelectReference: if ((uint)f[i.C] == 0) { refs[fp + i.A] = refs[fp + i.B]; } continue;
                case Op.CopyReference: refs[fp + i.A] = refs[fp + i.B]; continue;
                case Op.CopyMany:
                    f.Slice(i.B, i.C).CopyTo(f[i.A..]);
                    refs.AsSpan(fp + i.B, i.C).CopyTo(refs.AsSpan(fp + i.A));
                    continue;

                case Op.GlobalGet: f[i.A] = instance.Globals[i.B].Low; continue;
                case Op.GlobalSet: instance.Globals[i.B].Low = f[i.A]; continue;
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

                case Op.Jump: target = i.C; goto Taken;
                case Op.MoveJump: f[i.A] = f[i.B]; target = i.C; goto Taken;
                case Op.BranchIfNonZero: if ((uint)f[i.A] == 0) { continue; } target = i.C; goto Taken;
                case Op.BranchIfZero: if ((uint)f[i.A] != 0) { continue; } target = i.C; goto Taken;

                // The entry taken runs like any other instruction.
                case Op.BranchTable: pc += (int)Math.Min((uint)f[i.A], (uint)i.B); continue;

                case Op.Unreachable: Traps.Throw(WasmTrapKind.Unreachable); continue;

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

                case Op.RefNull: refs[fp + i.A] = null; continue;
                case Op.RefIsNull: f[i.A] = refs[fp + i.B] is null ? 1UL : 0; continue;
                case Op.RefFunc: refs[fp + i.A] = instance.Functions[i.B]; continue;

                default:
                    Bulk(instance, in i, fp);
                    goto Reload;
            }

        Taken:
            // A jump backwards is a turn of a loop.
            if (target < pc)
            {
                Count();
                if (--function.LoopCountdown < 0 && TryEnterLoop(instance, function, target, fp))
                {
                    goto Return;
                }
            }

            pc = target;
            continue;

        Call:
            if (callee.Instance is { } calleeInstance)
            {
                next = Enter(callee, calleeInstance, calleeBase);
                if (TryRunCompiled(callee, calleeInstance, next, calleeBase))
                {
                    goto Reload;
                }

                PushFrame(instance, function, pc, fp);
                function = next;
                code = next.Instructions;
                instance = calleeInstance;
                fp = calleeBase;
                pc = 0;
            }
            else
            {
                CallHost(callee, calleeBase, instance);
            }

            goto Reload;

        Return:
            _depth--;
            if (_frameCount == baseFrames)
            {
                return;
            }

            ref Frame frame = ref _frames[--_frameCount];
            instance = frame.Instance;
            function = frame.Code;
            code = function.Instructions;
            pc = frame.Pc;
            fp = frame.Base;
            goto Reload;
        }
    }
}
