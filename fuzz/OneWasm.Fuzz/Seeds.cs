using RecursiveAI.OneWasm.Text;

namespace RecursiveAI.OneWasm.Fuzz;

/// <summary>Valid modules to mutate, which between them use every section and most instructions.</summary>
internal static class Seeds
{
    private const byte I32 = 0x7F;
    private const byte I64 = 0x7E;
    private const byte F32 = 0x7D;
    private const byte F64 = 0x7C;
    private const byte FuncRef = 0x70;
    private const byte ExternRef = 0x6F;

    public static byte[][] All() => [Everything(), Numbers(), Vectors(), Exceptions(), Objects(), Many(), Addresses(), Atomics()];

    // Several memories, and memories and tables with 64-bit addresses.
    private static byte[] Addresses() => WasmText.ToBinary(
        """
        (module
          (type $t (func (param i32) (result i32)))
          (memory $a 1 2)
          (memory $b i64 1 0x1_0000_0000)
          (memory $c 1)
          (table $f i64 2 8 funcref)
          (data (memory $b) (i64.const 8) "abcdefgh")
          (data $p "passive")
          (elem (table $f) (i64.const 0) func $run)
          (func $run (export "run") (type $t) (local $l i64) (local $v v128)
            (local.set $l (i64.extend_i32_u (local.get 0)))
            (i32.store $b (local.get $l) (i32.load $c offset=4 (local.get 0)))
            (i64.store32 $c offset=65532 (local.get 0) (i64.load8_s $b offset=0x1_0000_0000 (local.get $l)))
            (local.set $v (v128.load $b (local.get $l)))
            (v128.store $c (local.get 0) (local.get $v))
            (local.set $v (v128.load16_lane $b 3 (local.get $l) (local.get $v)))
            (v128.store64_lane $c 1 (local.get 0) (local.get $v))
            (memory.copy $b $b (local.get $l) (i64.const 0) (i64.const 16))
            (memory.copy $a $b (local.get 0) (local.get $l) (local.get 0))
            (memory.copy $b $c (local.get $l) (local.get 0) (i32.const 4))
            (memory.fill $b (local.get $l) (local.get 0) (local.get $l))
            (memory.init $b $p (local.get $l) (i32.const 0) (i32.const 4))
            (drop (memory.grow $b (local.get $l)))
            (drop (memory.grow $c (i32.const 1)))
            (drop (table.grow $f (ref.null func) (local.get $l)))
            (table.copy $f $f (local.get $l) (i64.const 0) (i64.const 1))
            (table.fill $f (local.get $l) (table.get $f (i64.const 0)) (table.size $f))
            (drop (call_indirect $f (type $t) (i32.const 0) (local.get $l)))
            (i32.add (memory.size $c) (i32.wrap_i64 (memory.size $b)))))
        """);

    // Structures, arrays, casts, typed references and tail calls.
    private static byte[] Objects() => WasmText.ToBinary(
        """
        (module
          (rec
            (type $node (sub (struct (field (mut i8)) (field i16) (field (mut i64)) (field (mut (ref null $node))))))
            (type $leaf (sub $node (struct (field (mut i8)) (field i16) (field (mut i64)) (field (mut (ref null $node)))
              (field f64) (field v128)))))
          (type $bytes (array (mut i8)))
          (type $refs (array (mut (ref null eq))))
          (type $step (func (param i32) (result i32)))
          (global $g (ref $leaf) (struct.new $leaf (i32.const 1) (i32.const 2) (i64.const 3) (ref.null $node)
            (f64.const 4) (v128.const i64x2 5 6)))
          (global $a (ref $refs) (array.new_fixed $refs 2 (ref.i31 (i32.const 7)) (global.get $g)))
          (table $t 2 (ref null $step))
          (data $d "abcdefgh")
          (elem $e (ref null eq) (item (ref.i31 (i32.const 1))) (item (struct.new_default $node)))
          (elem declare func $count)
          (func $count (type $step)
            (if (i32.eqz (local.get 0)) (then (return (i32.const 1))))
            (return_call_ref $step (i32.sub (local.get 0) (i32.const 1)) (ref.func $count)))
          (func (export "run") (param i32) (result i32) (local $n (ref null $node)) (local $b (ref $bytes)) (local $l (ref $refs))
            (local.set $n (struct.new_default $node))
            (struct.set $node 3 (local.get $n) (global.get $g))
            (struct.set $node 0 (local.get $n) (struct.get_s $node 0 (struct.get $node 3 (local.get $n))))
            (local.set $b (array.new_data $bytes $d (i32.const 0) (i32.const 8)))
            (array.fill $bytes (local.get $b) (i32.const 1) (i32.const 9) (i32.const 3))
            (array.copy $bytes $bytes (local.get $b) (i32.const 0) (local.get $b) (i32.const 2) (i32.const 4))
            (array.init_data $bytes $d (local.get $b) (i32.const 0) (i32.const 0) (i32.const 2))
            (drop (array.new $bytes (i32.const 1) (i32.and (local.get 0) (i32.const 1023))))
            (local.set $l (array.new_elem $refs $e (i32.const 0) (i32.const 2)))
            (array.init_elem $refs $e (local.get $l) (i32.const 0) (i32.const 1) (i32.const 1))
            (array.set $refs (local.get $l) (i32.const 0) (array.get $refs (global.get $a) (i32.const 1)))
            (drop (ref.eq (array.get $refs (local.get $l) (i32.const 0)) (global.get $g)))
            (drop (ref.test (ref $leaf) (local.get $n)))
            (block $miss (result (ref null $node))
              (drop (br_on_cast_fail $miss (ref null $node) (ref $leaf) (local.get $n)))
              (ref.null $node))
            (drop)
            (block $null (drop (ref.as_non_null (br_on_null $null (local.get $n)))))
            (drop (i31.get_s (ref.cast (ref i31) (array.get $refs (global.get $a) (i32.const 0)))))
            (drop (any.convert_extern (extern.convert_any (local.get $n))))
            (table.set $t (i32.const 0) (ref.func $count))
            (drop (call_indirect $t (type $step) (i32.const 3) (i32.const 0)))
            (drop (call_ref $step (i32.const 3) (table.get $t (i32.const 0))))
            (i32.add (array.len (local.get $b)) (array.get_u $bytes (local.get $b) (i32.and (local.get 0) (i32.const 7))))))
        """);

    // Many small functions, for the threads that validate them to share.
    private static byte[] Many() => WasmText.ToBinary(
        "(module (memory 1) " + string.Concat(Enumerable.Range(0, 200).Select(i =>
            $"(func (param i32) (result i32) (local i64) (block (br_if 0 (local.get 0))) (i32.add (local.get 0) (i32.load offset={i} (i32.const 0))))")) + ")");

    // Atomic instructions of every kind, on a shared memory.
    private static byte[] Atomics() => WasmText.ToBinary(
        """
        (module
          (memory 1 4 shared)
          (func (export "run") (param i32) (result i64)
            (atomic.fence)
            (i32.atomic.store16 (local.get 0) (i32.atomic.load8_u offset=1 (local.get 0)))
            (drop (i32.atomic.rmw.add (i32.const 0) (i32.atomic.load (local.get 0))))
            (drop (i32.atomic.rmw8.xchg_u (i32.const 1) (local.get 0)))
            (drop (i64.atomic.rmw16.xor_u (i32.const 2) (i64.const 3)))
            (drop (i32.atomic.rmw.cmpxchg (i32.const 4) (local.get 0) (i32.const 9)))
            (drop (memory.atomic.notify (i32.const 0) (i32.const 1)))
            (drop (memory.atomic.wait32 (i32.const 0) (local.get 0) (i64.const 1000)))
            (drop (memory.atomic.wait64 (i32.const 8) (i64.const 0) (i64.const 0)))
            (drop (memory.grow (i32.const 1)))
            (i64.atomic.store (i32.const 65536) (i64.atomic.rmw.sub (i32.const 8) (i64.const 1)))
            (i64.atomic.load32_u (i32.const 65536))))
        """);

    // Vector instructions of every shape.
    private static byte[] Vectors() => WasmText.ToBinary(
        """
        (module
          (memory 1)
          (global $g (mut v128) (v128.const i32x4 1 2 3 4))
          (func $f (param i32 v128) (result v128) (local v128)
            (local.set 2 (v128.load offset=3 (local.get 0)))
            (v128.store (local.get 0) (i8x16.add (local.get 1) (local.get 2)))
            (local.set 2 (v128.load8_lane 3 (local.get 0) (local.get 2)))
            (v128.store32_lane offset=8 2 (i32.const 0) (local.get 2))
            (local.set 2 (v128.load32_splat (i32.const 0)))
            (local.set 2 (v128.load8x8_s (i32.const 8)))
            (local.set 2 (i8x16.shuffle 0 16 1 17 2 18 3 19 4 20 5 21 6 22 7 31 (local.get 1) (local.get 2)))
            (local.set 2 (i32x4.replace_lane 1 (local.get 2) (i32x4.extract_lane 2 (local.get 1))))
            (local.set 2 (f64x2.replace_lane 0 (local.get 2) (f64.const 1.5)))
            (local.set 2 (i64x2.shl (i64x2.splat (i64.const 5)) (i32.const 3)))
            (local.set 2 (v128.bitselect (local.get 1) (local.get 2) (global.get $g)))
            (local.set 2 (f32x4.relaxed_madd (local.get 1) (local.get 2) (f32x4.splat (f32.const 2))))
            (local.set 2 (i32x4.trunc_sat_f64x2_u_zero (f64x2.sqrt (local.get 2))))
            (global.set $g (i16x8.narrow_i32x4_u (local.get 2) (i16x8.q15mulr_sat_s (local.get 1) (local.get 2))))
            (select (global.get $g) (local.get 2) (v128.any_true (local.get 1))))
          (func (export "run") (param i32) (result v128)
            (call $f (local.get 0) (v128.const i8x16 0 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15))))
        """);

    private static byte[] Everything()
    {
        byte[] code =
        [
            // Blocks of every kind of type, with each branch.
            0x02, 0x40, 0x03, 0x40, 0x20, 0, 0x0D, 1, 0x20, 0, 0x0E, 2, 0, 1, 1, 0x0B, 0x0B,
            0x41, 1, 0x41, 2, 0x02, 2, 0x6A, 0x41, 0, 0x0D, 0, 0x0B, 0x1A,
            0x20, 0, 0x04, I32, 0x41, 1, 0x05, 0x41, 2, 0x0B, 0x1A,
            0x02, I32, 0x41, 3, 0x0C, 0, 0x00, 0x6A, 0x02, 0x40, 0x0B, 0x0B, 0x1A,
            // Locals, globals, calls, select.
            0x20, 1, 0x21, 1, 0x20, 1, 0x22, 1, 0x1A, 0x23, 0, 0x1A, 0x41, 5, 0x24, 1,
            0x10, 0, 0x41, 1, 0x41, 0, 0x11, 1, 0, 0x1A,
            0x41, 1, 0x41, 2, 0x20, 0, 0x1B, 0x1A, 0xD0, FuncRef, 0xD0, FuncRef, 0x20, 0, 0x1C, 1, FuncRef, 0xD1, 0x1A,
            0xD2, 1, 0x1A,
            // Memory and tables.
            0x41, 0, 0x28, 2, 4, 0x1A, 0x41, 0, 0x29, 3, 0x80, 0x80, 0x04, 0x1A, 0x41, 0, 0x41, 1, 0x3A, 0, 0,
            0x41, 0, 0x43, 0, 0, 0xC0, 0x7F, 0x38, 2, 0, 0x3F, 0, 0x40, 0, 0x1A,
            0x41, 0, 0x41, 0, 0x41, 0, 0xFC, 8, 1, 0, 0xFC, 9, 1,
            0x41, 0, 0x41, 0, 0x41, 0, 0xFC, 10, 0, 0, 0x41, 0, 0x41, 0, 0x41, 0, 0xFC, 11, 0,
            0x41, 0, 0x41, 0, 0x41, 0, 0xFC, 12, 1, 0, 0xFC, 13, 1, 0x41, 0, 0x41, 0, 0x41, 0, 0xFC, 14, 0, 0,
            0x41, 0, 0x25, 0, 0x1A, 0x41, 0, 0xD0, FuncRef, 0x26, 0,
            0xD0, ExternRef, 0x41, 1, 0xFC, 15, 1, 0x1A, 0xFC, 16, 1, 0x1A, 0x41, 0, 0xD0, ExternRef, 0x41, 0, 0xFC, 17, 1,
            0x0F,
            0x0B,
        ];
        byte[] body = [2, 1, I64, 3, F32, .. code];
        return Module(
            Section(0, 4, (byte)'n', (byte)'a', (byte)'m', (byte)'e', 1, 2, 3),
            Section(1, 3, 0x60, 1, I32, 0, 0x60, 0, 1, I32, 0x60, 2, I32, I32, 1, I32),
            Section(2, 2, 1, (byte)'m', 1, (byte)'f', 0, 1, 1, (byte)'m', 1, (byte)'g', 3, I32, 0),
            Section(3, 1, 0),
            Section(4, 2, FuncRef, 1, 1, 8, ExternRef, 0, 0),
            Section(5, 1, 1, 1, 2),
            Section(6, 2, I32, 1, 0x23, 0, 0x0B, FuncRef, 0, 0xD2, 1, 0x0B),
            Section(7, 2, 1, (byte)'f', 0, 1, 1, (byte)'m', 2, 0),
            Section(
                9, 8,
                0, 0x41, 0, 0x0B, 1, 1,
                1, 0, 1, 0,
                2, 0, 0x41, 0, 0x0B, 0, 1, 1,
                3, 0, 1, 1,
                4, 0x41, 0, 0x0B, 1, 0xD2, 0, 0x0B,
                5, FuncRef, 1, 0xD0, FuncRef, 0x0B,
                6, 0, 0x41, 0, 0x0B, FuncRef, 1, 0xD2, 1, 0x0B,
                7, FuncRef, 1, 0xD2, 0, 0x0B),
            Section(12, 3),
            Section(10, [1, .. Leb(body.Length), .. body]),
            Section(11, 3, 0, 0x41, 0, 0x0B, 1, 7, 1, 2, 7, 8, 2, 0, 0x41, 1, 0x0B, 0));
    }

    // Both forms of exception handling and both tail calls.
    private static byte[] Exceptions()
    {
        byte[] code =
        [
            0,
            0x02, 0x40, 0x02, I32, 0x02, 0x69,
            0x1F, 0x40, 3, 0, 1, 1, 2, 2, 3, 0, 0x41, 5, 0x08, 1, 0x0B,
            0x00, 0x0B, 0x0A, 0x0B, 0x1A, 0x0B,
            0x06, I32, 0x06, 0x40, 0x08, 0, 0x18, 0, 0x41, 1,
            0x07, 1, 0x06, 0x40, 0x08, 0, 0x19, 0x09, 1, 0x0B,
            0x19, 0x41, 2, 0x0B, 0x1A,
            0x12, 1,
            0x0B,
        ];
        byte[] callee = [0, 0x41, 0, 0x13, 0, 0, 0x0B];
        return Module(
            Section(1, 3, 0x60, 0, 1, I32, 0x60, 1, I32, 0, 0x60, 0, 0),
            Section(3, 2, 0, 0),
            Section(4, 1, FuncRef, 0, 1),
            Section(13, 2, 0, 2, 0, 1),
            Section(7, 1, 1, (byte)'t', 4, 0),
            Section(9, 1, 0, 0x41, 0, 0x0B, 1, 0),
            Section(10, [2, .. Leb(code.Length), .. code, .. Leb(callee.Length), .. callee]));
    }

    private static byte[] Numbers()
    {
        // Each instruction gets constants of its operand type and has its result dropped.
        var code = new List<byte> { 0 };
        void Add(int first, int last, byte operand, int operands)
        {
            for (int opcode = first; opcode <= last; opcode++)
            {
                for (int i = 0; i < operands; i++)
                {
                    code.AddRange(operand switch
                    {
                        I32 => [0x41, 0x7F],
                        I64 => [0x42, 0x80, 0x7F],
                        F32 => [0x43, 0, 0, 0x80, 0x3F],
                        _ => (byte[])[0x44, 0, 0, 0, 0, 0, 0, 0xF0, 0x3F],
                    });
                }

                code.AddRange(opcode > 0xFF ? [0xFC, (byte)opcode] : [(byte)opcode]);
                code.Add(0x1A);
            }
        }

        Add(0x45, 0x45, I32, 1);
        Add(0x46, 0x4F, I32, 2);
        Add(0x50, 0x50, I64, 1);
        Add(0x51, 0x5A, I64, 2);
        Add(0x5B, 0x60, F32, 2);
        Add(0x61, 0x66, F64, 2);
        Add(0x67, 0x69, I32, 1);
        Add(0x6A, 0x78, I32, 2);
        Add(0x79, 0x7B, I64, 1);
        Add(0x7C, 0x8A, I64, 2);
        Add(0x8B, 0x91, F32, 1);
        Add(0x92, 0x98, F32, 2);
        Add(0x99, 0x9F, F64, 1);
        Add(0xA0, 0xA6, F64, 2);
        Add(0xC0, 0xC1, I32, 1);
        Add(0xC2, 0xC4, I64, 1);
        Add(0x100, 0x101, F32, 1);
        Add(0x102, 0x103, F64, 1);
        Add(0x104, 0x105, F32, 1);
        Add(0x106, 0x107, F64, 1);
        code.Add(0x0B);
        return Module(
            Section(1, 1, 0x60, 0, 0),
            Section(3, 1, 0),
            Section(10, [1, .. Leb(code.Count), .. code]));
    }

    private static byte[] Module(params byte[][] sections) =>
        [0, (byte)'a', (byte)'s', (byte)'m', 1, 0, 0, 0, .. sections.SelectMany(s => s)];

    private static byte[] Section(byte id, params byte[] content) => [id, .. Leb(content.Length), .. content];

    private static byte[] Leb(int value)
    {
        var bytes = new List<byte>();
        for (; value >= 0x80; value >>= 7)
        {
            bytes.Add((byte)(value | 0x80));
        }

        bytes.Add((byte)value);
        return [.. bytes];
    }
}
