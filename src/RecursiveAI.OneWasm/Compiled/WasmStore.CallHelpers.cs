using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using RecursiveAI.OneWasm.Runtime.Compiled;

namespace RecursiveAI.OneWasm;

/// <content>
/// The call compiled code makes when it has no direct method to go to. Writing the arguments to the frame, the call
/// through the store and reading the result back are one method for each signature, made once by the .NET compiler,
/// so that a call site passes its values and no more.
/// </content>
public sealed partial class WasmStore
{
    // The most parameters there are helpers for. A call with more, or with several results, does the same in line.
    // What .NET makes of a helper for one signature stays as long as the process does and is charged to no store, so
    // this bounds what modules can leave behind: compiled code has six types of value, a reference of any kind being
    // one, which makes at most 1,813 signatures of up to three parameters and one result.
    internal const int MaxCallHelperParameters = 3;

    // Kept out of line, or each site would have it all again, and compiled in full at once, so that the tests of
    // the type cost nothing.
    private const MethodImplOptions Helper = MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization;

    [MethodImpl(Helper)]
    private void CallForNothing0(WasmInstance instance, int table, int element, int index, int fp)
    {
        CallInStore(instance, table, element, index, fp);
    }

    [MethodImpl(Helper)]
    private void CallForNothing1<T1>(WasmInstance instance, int table, int element, int index, int fp, T1 a1)
    {
        int slot = fp;
        Put(ref slot, a1);
        CallInStore(instance, table, element, index, fp);
    }

    [MethodImpl(Helper)]
    private void CallForNothing2<T1, T2>(
        WasmInstance instance, int table, int element, int index, int fp, T1 a1, T2 a2)
    {
        int slot = fp;
        Put(ref slot, a1);
        Put(ref slot, a2);
        CallInStore(instance, table, element, index, fp);
    }

    [MethodImpl(Helper)]
    private void CallForNothing3<T1, T2, T3>(
        WasmInstance instance, int table, int element, int index, int fp, T1 a1, T2 a2, T3 a3)
    {
        int slot = fp;
        Put(ref slot, a1);
        Put(ref slot, a2);
        Put(ref slot, a3);
        CallInStore(instance, table, element, index, fp);
    }

    [MethodImpl(Helper)]
    private TResult CallForResult0<TResult>(WasmInstance instance, int table, int element, int index, int fp)
    {
        CallInStore(instance, table, element, index, fp);
        return Get<TResult>(fp);
    }

    [MethodImpl(Helper)]
    private TResult CallForResult1<T1, TResult>(
        WasmInstance instance, int table, int element, int index, int fp, T1 a1)
    {
        int slot = fp;
        Put(ref slot, a1);
        CallInStore(instance, table, element, index, fp);
        return Get<TResult>(fp);
    }

    [MethodImpl(Helper)]
    private TResult CallForResult2<T1, T2, TResult>(
        WasmInstance instance, int table, int element, int index, int fp, T1 a1, T2 a2)
    {
        int slot = fp;
        Put(ref slot, a1);
        Put(ref slot, a2);
        CallInStore(instance, table, element, index, fp);
        return Get<TResult>(fp);
    }

    [MethodImpl(Helper)]
    private TResult CallForResult3<T1, T2, T3, TResult>(
        WasmInstance instance, int table, int element, int index, int fp, T1 a1, T2 a2, T3 a3)
    {
        int slot = fp;
        Put(ref slot, a1);
        Put(ref slot, a2);
        Put(ref slot, a3);
        CallInStore(instance, table, element, index, fp);
        return Get<TResult>(fp);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CallInStore(WasmInstance instance, int table, int element, int index, int fp)
    {
        if (table < 0)
        {
            CallDirect(instance, index, fp);
        }
        else
        {
            CallTable(instance, table, element, index, fp);
        }
    }

    // A value as the frame holds it (see FrameLayout); references are all held as objects.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Put<T>(ref int slot, T value)
    {
        if (typeof(T) == typeof(int))
        {
            _stack[slot++] = (uint)(int)(object)value!;
        }
        else if (typeof(T) == typeof(long))
        {
            _stack[slot++] = (ulong)(long)(object)value!;
        }
        else if (typeof(T) == typeof(float))
        {
            _stack[slot++] = (uint)Operations.I32ReinterpretF32((float)(object)value!);
        }
        else if (typeof(T) == typeof(double))
        {
            _stack[slot++] = (ulong)Operations.I64ReinterpretF64((double)(object)value!);
        }
        else if (typeof(T) == typeof(Vector128<byte>))
        {
            var vector = (Vector128<byte>)(object)value!;
            _stack[slot++] = (ulong)VectorOperations.Low(vector);
            _stack[slot++] = (ulong)VectorOperations.High(vector);
        }
        else
        {
            _references[slot++] = value;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private T Get<T>(int slot)
    {
        if (typeof(T) == typeof(int))
        {
            return (T)(object)(int)_stack[slot];
        }

        if (typeof(T) == typeof(long))
        {
            return (T)(object)(long)_stack[slot];
        }

        if (typeof(T) == typeof(float))
        {
            return (T)(object)Operations.F32ReinterpretI32((int)_stack[slot]);
        }

        if (typeof(T) == typeof(double))
        {
            return (T)(object)Operations.F64ReinterpretI64((long)_stack[slot]);
        }

        if (typeof(T) == typeof(Vector128<byte>))
        {
            return (T)(object)VectorOperations.Join((long)_stack[slot], (long)_stack[slot + 1]);
        }

        return (T)_references[slot]!;
    }
}
