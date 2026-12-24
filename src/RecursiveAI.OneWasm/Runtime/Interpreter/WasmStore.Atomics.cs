using System.Buffers.Binary;
using System.Diagnostics;
using RecursiveAI.OneWasm.Binary;
using RecursiveAI.OneWasm.Runtime;
using RecursiveAI.OneWasm.Runtime.Interpreter;

namespace RecursiveAI.OneWasm;

/// <content>The interpreter's atomic instructions, away from the dispatch loop.</content>
public sealed partial class WasmStore
{
    // The longest a blocked thread sleeps between two looks at Terminate, the clock and the checkpoint.
    private const int WaitSliceMilliseconds = 20;

    // A is the slot of the address and of the result, with the other operands after it; B is the number after the
    // prefix with the memory above it; C is the memory offset.
    private void Atomic(WasmInstance instance, in Instruction instruction, int fp)
    {
        int code = instruction.B & 0xFFFF;
        if (code == AtomicCodes.Fence)
        {
            Interlocked.MemoryBarrier();
            return;
        }

        Span<ulong> slots = _stack.AsSpan(fp + instruction.A);
        WasmMemory memory = instance.Memories[instruction.B >> 16];
        WasmSharedMemory? shared = memory.Shared;
        AtomicKind kind = AtomicCodes.Kind(code);
        int width = AtomicCodes.Width(code);

        // Alignment, then for a wait the kind of memory, then bounds (threads proposal, "Execution").
        // A 64-bit address past every memory is cut short, keeping the low bits that the alignment trap depends on.
        ulong start = memory.Is64 ? Math.Min(slots[0], 0xFFFF_FFF0UL | (slots[0] & 15)) : (uint)slots[0];
        ulong effective = start + (uint)instruction.C;
        if ((effective & (uint)(width - 1)) != 0)
        {
            Traps.Throw(WasmTrapKind.UnalignedAtomic);
        }

        if (kind == AtomicKind.Wait && shared is null)
        {
            Traps.Throw(WasmTrapKind.ExpectedSharedMemory);
        }

        if (effective + (uint)width > (ulong)memory.Length)
        {
            Traps.Throw(WasmTrapKind.MemoryOutOfBounds);
        }

        int address = (int)effective;
        if (kind == AtomicKind.Notify)
        {
            // Nothing can wait on a memory that is not shared.
            slots[0] = (uint)(shared?.Notify(address, (uint)slots[1]) ?? 0);
        }
        else if (kind == AtomicKind.Wait)
        {
            ulong expected = width == 4 ? (uint)slots[1] : slots[1];
            slots[0] = Wait(shared!, address, width, expected, (long)slots[2]);
        }
        else if (shared is null)
        {
            Unshared(memory.Bytes.AsSpan(address, width), kind, width, slots);
        }
        else
        {
            switch (kind)
            {
                case AtomicKind.Load:
                    slots[0] = Atomics.Load(shared.Bytes, address, width);
                    break;
                case AtomicKind.Store:
                    Atomics.Store(shared.Bytes, address, width, slots[1]);
                    break;
                case AtomicKind.CompareExchange:
                    // The expected value is wrapped to the width, as the replacement is ("Read-Modify-Write").
                    slots[0] = Atomics.CompareExchange(shared.Bytes, address, width, slots[1], slots[2]);
                    break;
                default:
                    slots[0] = Atomics.Modify(shared.Bytes, address, width, kind, slots[1]);
                    break;
            }
        }
    }

    // No other thread can reach a memory that is not shared, so ordinary accesses do.
    private static void Unshared(Span<byte> access, AtomicKind kind, int width, Span<ulong> slots)
    {
        Span<byte> wide = stackalloc byte[8];
        wide.Clear();
        access.CopyTo(wide);
        ulong found = BinaryPrimitives.ReadUInt64LittleEndian(wide);
        ulong mask = ulong.MaxValue >> (64 - (8 * width));
        ulong next = kind switch
        {
            AtomicKind.Load => found,
            AtomicKind.Add => found + slots[1],
            AtomicKind.Subtract => found - slots[1],
            AtomicKind.And => found & slots[1],
            AtomicKind.Or => found | slots[1],
            AtomicKind.Xor => found ^ slots[1],
            AtomicKind.CompareExchange => found == (slots[1] & mask) ? slots[2] : found,
            _ => slots[1],
        };
        BinaryPrimitives.WriteUInt64LittleEndian(wide, next);
        wide[..width].CopyTo(access);
        if (kind != AtomicKind.Store)
        {
            slots[0] = found;
        }
    }

    // Blocks this thread. 0: notified; 1: the value was not the expected one; 2: timed out. The timeout is in
    // nanoseconds and negative for none.
    private uint Wait(WasmSharedMemory memory, int address, int width, ulong expected, long timeout)
    {
        if (!CanWait)
        {
            Traps.Throw(WasmTrapKind.WaitNotAllowed);
        }

        Count();
        WasmSharedMemory.Waiter? waiter = memory.Enqueue(address, width, expected);
        if (waiter is null)
        {
            return 1;
        }

        bool notified = false;
        try
        {
            long now = Stopwatch.GetTimestamp();
            double ticks = timeout * (Stopwatch.Frequency / 1e9);
            long deadline = timeout < 0 || ticks >= long.MaxValue - now ? long.MaxValue : now + (long)Math.Ceiling(ticks);
            while (true)
            {
                CheckWhileBlocked();
                long left = deadline - Stopwatch.GetTimestamp();
                int sleep = (int)Math.Clamp(Math.Ceiling(left * 1000.0 / Stopwatch.Frequency), 0, WaitSliceMilliseconds);
                lock (waiter)
                {
                    if (!waiter.Notified && sleep > 0)
                    {
                        Monitor.Wait(waiter, sleep);
                    }

                    if (waiter.Notified || left <= 0)
                    {
                        break;
                    }
                }

                // Only for a slice after which the wait goes on.
                Count((long)sleep * Work.PerBlockedMillisecond);
            }
        }
        finally
        {
            // Also when the wait is stopped: no waiter is left behind. A notify that took this one counted it.
            notified = !memory.Remove(waiter);
        }

        return notified ? 0u : 2u;
    }

    // What stops running code stops a blocked thread too. The work budget is charged for the time, in Wait.
    private void CheckWhileBlocked()
    {
        ThrowIfTerminated();
        Checkpoint?.Invoke();
        if (Limits.MaxExecutionTime is not null && Stopwatch.GetTimestamp() >= _deadline)
        {
            Traps.Limit(WasmLimitKind.Time, "The time limit passed.");
        }
    }
}
