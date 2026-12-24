using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using RecursiveAI.OneWasm.Binary;

namespace RecursiveAI.OneWasm.Runtime;

/// <summary>
/// Sequentially consistent accesses to the bytes of a memory, little-endian, for every way of running code. The
/// caller has checked that the address is in bounds and a multiple of the width.
/// <para>
/// Every write is a .NET interlocked operation, a full fence. On x86 and x64 a volatile read is then enough for a
/// load; elsewhere a full fence goes before it, as a volatile read alone only keeps later accesses after it.
/// </para>
/// <para>
/// The wider views of the byte array are bounds-checked. They are aligned because the array's first byte is (the
/// arrays of shared memories are on the pinned object heap, 8-byte aligned) and the address is.
/// </para>
/// </summary>
internal static class Atomics
{
    private static readonly bool LoadsNeedFence =
        RuntimeInformation.ProcessArchitecture is not (Architecture.X86 or Architecture.X64);

    public static ulong Load(byte[] memory, int address, int width)
    {
        if (LoadsNeedFence)
        {
            Interlocked.MemoryBarrier();
        }

        switch (width)
        {
            case 1:
                return Volatile.Read(ref memory[address]);
            case 2:
                return Order(Volatile.Read(ref Cell<ushort>(memory, address)));
            case 4:
                return Order(Volatile.Read(ref Cell<uint>(memory, address)));
            default:
                // A plain 8-byte read may tear on a 32-bit processor.
                return Order(IntPtr.Size == 8
                    ? Volatile.Read(ref Cell<ulong>(memory, address))
                    : Interlocked.Read(ref Cell<ulong>(memory, address)));
        }
    }

    public static void Store(byte[] memory, int address, int width, ulong value)
    {
        switch (width)
        {
            case 1:
                Interlocked.Exchange(ref memory[address], (byte)value);
                break;
            case 2:
                Interlocked.Exchange(ref Cell<ushort>(memory, address), Order((ushort)value));
                break;
            case 4:
                Interlocked.Exchange(ref Cell<uint>(memory, address), Order((uint)value));
                break;
            default:
                Interlocked.Exchange(ref Cell<ulong>(memory, address), Order(value));
                break;
        }
    }

    /// <summary>A read-modify-write. Returns what was there, zero-extended.</summary>
    public static ulong Modify(byte[] memory, int address, int width, AtomicKind kind, ulong operand)
    {
        ulong mask = ulong.MaxValue >> (64 - (8 * width));
        ulong seen = Load(memory, address, width);
        while (true)
        {
            ulong next = kind switch
            {
                AtomicKind.Add => seen + operand,
                AtomicKind.Subtract => seen - operand,
                AtomicKind.And => seen & operand,
                AtomicKind.Or => seen | operand,
                AtomicKind.Xor => seen ^ operand,
                _ => operand,
            };
            ulong found = CompareExchange(memory, address, width, seen, next & mask);
            if (found == seen)
            {
                return seen;
            }

            seen = found;
        }
    }

    /// <summary>
    /// Writes <paramref name="replacement"/> if the bytes hold <paramref name="expected"/>, of which only the
    /// low <paramref name="width"/> bytes count (both are wrapped to it). Returns what was there.
    /// </summary>
    public static ulong CompareExchange(byte[] memory, int address, int width, ulong expected, ulong replacement) =>
        width switch
        {
            1 => Interlocked.CompareExchange(ref memory[address], (byte)replacement, (byte)expected),
            2 => Order(Interlocked.CompareExchange(
                ref Cell<ushort>(memory, address), Order((ushort)replacement), Order((ushort)expected))),
            4 => Order(Interlocked.CompareExchange(
                ref Cell<uint>(memory, address), Order((uint)replacement), Order((uint)expected))),
            _ => Order(Interlocked.CompareExchange(ref Cell<ulong>(memory, address), Order(replacement), Order(expected))),
        };

    private static ref T Cell<T>(byte[] memory, int address)
        where T : unmanaged, IBinaryInteger<T> =>
        ref MemoryMarshal.Cast<byte, T>(memory.AsSpan(address, T.Zero.GetByteCount()))[0];

    private static ushort Order(ushort value) =>
        BitConverter.IsLittleEndian ? value : BinaryPrimitives.ReverseEndianness(value);

    private static uint Order(uint value) =>
        BitConverter.IsLittleEndian ? value : BinaryPrimitives.ReverseEndianness(value);

    private static ulong Order(ulong value) =>
        BitConverter.IsLittleEndian ? value : BinaryPrimitives.ReverseEndianness(value);
}
