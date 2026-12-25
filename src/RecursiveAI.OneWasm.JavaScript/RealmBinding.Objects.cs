using RecursiveAI.OneEcma;

namespace RecursiveAI.OneWasm.JavaScript;

// Memory, Table and Global.
internal sealed partial class RealmBinding
{
    // The most pages a 32-bit memory may declare (core specification, "Memory Types").
    private const uint MaxPages = 65536;

    private JsObject Wrap(WasmExtern value) => value switch
    {
        WasmFunction function => ExportedFunction(function),
        WasmMemory memory => MemoryObject(memory),
        WasmTable table => _engine.Tables.TryGetValue(table, out JsObject? t)
            ? t
            : Remember(_engine.Tables, table, _table.NewObject(new TableBox(table))),
        WasmGlobal global => _engine.Globals.TryGetValue(global, out JsObject? g)
            ? g
            : Remember(_engine.Globals, global, _global.NewObject(new GlobalBox(global))),
        WasmTag tag => TagObject(tag),
        _ => throw new InvalidOperationException("Unknown kind of export."),
    };

    private static JsObject Remember<TKey>(
        System.Runtime.CompilerServices.ConditionalWeakTable<TKey, JsObject> cache, TKey key, JsObject value)
        where TKey : class
    {
        cache.Add(key, value);
        return value;
    }

    private JsObject MemoryObject(WasmMemory memory)
    {
        if (memory.Shared is not null)
        {
            throw TypeError("A shared WebAssembly.Memory is not supported yet.");
        }

        if (_engine.Memories.TryGetValue(memory, out MemoryBox? existing))
        {
            return existing.Object!;
        }

        var box = new MemoryBox(_realm, memory);
        box.Object = _memory.NewObject(box);
        _engine.Memories.Add(memory, box);
        return box.Object;
    }

    // ---- descriptors (Web IDL dictionaries; members are read in the order of their names) ----------------

    private JsObject Descriptor(ReadOnlySpan<JsValue> args, string member)
    {
        Require(args, 1, member);
        return args[0].IsObject ? args[0].AsObject! : throw TypeError($"{member}: the descriptor must be an object.");
    }

    // "AddressValueToU64": [EnforceRange] unsigned long for i32, and a BigInt for i64.
    private ulong AddressValue(JsValue value, bool wide, string member)
    {
        if (wide)
        {
            System.Numerics.BigInteger big = value.IsBigInt
                ? value.AsBigInt : _realm.Call(_exactBigInt, JsValue.Undefined, value).AsBigInt;
            return big >= 0 && big <= ulong.MaxValue
                ? (ulong)big
                : throw TypeError($"{member}: the value must be an integer from 0 to 2^64 - 1.");
        }

        double number = _realm.ToNumber(value);
        double whole = Math.Truncate(number);
        return double.IsFinite(number) && whole >= 0 && whole <= uint.MaxValue
            ? (uint)whole
            : throw TypeError($"{member}: the value must be an integer from 0 to 4294967295.");
    }

    // "U64ToAddressValue".
    private static JsValue ToAddressValue(long value, bool wide) =>
        wide ? JsValue.FromBigInt(value) : JsValue.FromNumber(value);

    // Whether the descriptor's "address" is "i64".
    private bool IsWide(JsObject descriptor, string member)
    {
        JsValue address = _realm.Get(descriptor, "address");
        return !address.IsUndefined && ToStringValue(address) switch
        {
            "i32" => false,
            "i64" => true,
            _ => throw TypeError($"{member}: \"address\" must be \"i32\" or \"i64\"."),
        };
    }

    private (ulong Initial, ulong? Maximum) Limits(JsObject descriptor, bool wide, string member)
    {
        JsValue initial = _realm.Get(descriptor, "initial");
        if (initial.IsUndefined)
        {
            throw TypeError($"{member}: the descriptor needs \"initial\".");
        }

        ulong minimum = AddressValue(initial, wide, member);
        JsValue maximum = _realm.Get(descriptor, "maximum");
        return (minimum, maximum.IsUndefined ? null : AddressValue(maximum, wide, member));
    }

    private T Create<T>(Func<T> create)
    {
        try
        {
            return create();
        }
        catch (WasmException error)
        {
            throw Translate(error);
        }
        catch (ArgumentException error)
        {
            throw RangeError(error.Message);
        }
    }

    // ---- Memory ----------------------------------------------------------------------------------------

    private JsInterface DefineMemory()
    {
        JsInterface memory = Interface(MemoryBrand, 1, (args, newTarget) =>
        {
            const string member = "WebAssembly.Memory";
            JsObject descriptor = Descriptor(args, member);
            bool wide = IsWide(descriptor, member);
            (ulong initial, ulong? maximum) = Limits(descriptor, wide, member);

            bool shared = JsRealm.ToBoolean(_realm.Get(descriptor, "shared"));
            ulong most = wide ? 1UL << 48 : MaxPages;
            if (initial > most || maximum > most || maximum < initial)
            {
                throw RangeError($"{member}: the limits are not valid for a memory.");
            }

            if (shared)
            {
                if (maximum is null)
                {
                    throw TypeError($"{member}: a shared memory needs a \"maximum\".");
                }

                var own = new ScriptSharedMemory(SharedBuffer(initial, member), initial, wide);
                return JsValue.FromObject(_memory!.NewObject(own, newTarget));
            }

            WasmMemory created = Create(() => _engine.Store.CreateMemory(new WasmMemoryType(initial, maximum) { Is64 = wide }));
            var box = new MemoryBox(_realm, created);
            box.Object = _memory!.NewObject(box, newTarget);
            _engine.Memories.Add(created, box);
            return JsValue.FromObject(box.Object);
        });

        memory.Operation("grow", 1, (self, args) =>
        {
            const string member = "WebAssembly.Memory.grow";
            Require(args, 1, member);
            if (self.Target is ScriptSharedMemory own)
            {
                // The longer buffer of a grown memory has the bytes of the shorter one, which cannot be made
                // here, so growing fails, as it may.
                ulong more = AddressValue(args[0], own.Is64, member);
                return more == 0
                    ? ToAddressValue((long)own.Pages, own.Is64)
                    : throw RangeError($"{member}: the memory cannot grow by {more} pages.");
            }

            WasmMemory grown = ((MemoryBox)self.Target).Memory;
            bool wide = ((WasmMemoryType)grown.Type).Is64;
            ulong delta = AddressValue(args[0], wide, member);
            long before = Create(() =>
            {
                _engine.Store.ChargeHostGrowth(grown, delta);
                return grown.Grow((long)Math.Min(delta, long.MaxValue));
            });
            return before < 0
                ? throw RangeError($"{member}: the memory cannot grow by {delta} pages.")
                : ToAddressValue(before, wide);
        });
        memory.Operation("toFixedLengthBuffer", 0, (self, _) => JsValue.FromObject(BufferOf(self.Target)));
        memory.Attribute("buffer", self => JsValue.FromObject(BufferOf(self.Target)));
        return memory;
    }

    private static JsObject BufferOf(object memory) =>
        memory is ScriptSharedMemory own ? own.Buffer : ((MemoryBox)memory).Buffer;

    // The frozen SharedArrayBuffer of a shared memory (threads proposal, JavaScript API, "create a fixed length
    // memory buffer").
    private JsObject SharedBuffer(ulong pages, string member)
    {
        if (pages > (ulong)(int.MaxValue / WasmMemory.PageSize))
        {
            throw RangeError($"{member}: a memory could not be allocated.");
        }

        JsObject buffer = _realm.NewSharedArrayBuffer((int)pages * WasmMemory.PageSize);
        _realm.Call(_freeze, JsValue.Undefined, JsValue.FromObject(buffer));
        return buffer;
    }

    // ---- Table -----------------------------------------------------------------------------------------

    private JsInterface DefineTable()
    {
        JsInterface table = Interface(TableBrand, 1, (args, newTarget) =>
        {
            const string member = "WebAssembly.Table";
            JsObject descriptor = Descriptor(args, member);
            bool wide = IsWide(descriptor, member);
            JsValue element = _realm.Get(descriptor, "element");
            WasmValueType type = (element.IsUndefined ? null : ToStringValue(element)) switch
            {
                "anyfunc" => WasmValueType.FuncRef,
                "externref" => WasmValueType.ExternRef,
                _ => throw TypeError($"{member}: \"element\" must be \"anyfunc\" or \"externref\"."),
            };
            (ulong initial, ulong? maximum) = Limits(descriptor, wide, member);
            if (maximum < initial)
            {
                throw RangeError($"{member}: \"maximum\" is below \"initial\".");
            }

            WasmValue value = ElementValue(args, 1, type);
            WasmTable created = Create(() => _engine.Store.CreateTable(new WasmTableType(type, initial, maximum) { Is64 = wide }, value));
            JsHostObject wrapper = _table!.NewObject(new TableBox(created), newTarget);
            _engine.Tables.Add(created, wrapper);
            return JsValue.FromObject(wrapper);
        });

        table.Operation("grow", 1, (self, args) =>
        {
            const string member = "WebAssembly.Table.grow";
            Require(args, 1, member);
            WasmTable t = ((TableBox)self.Target).Table;
            bool wide = ((WasmTableType)t.Type).Is64;
            ulong delta = AddressValue(args[0], wide, member);
            WasmValue value = ElementValue(args, 1, ElementType(t));
            long before = Create(() => t.Grow((long)Math.Min(delta, long.MaxValue), value));
            return before < 0
                ? throw RangeError($"{member}: the table cannot grow by {delta} elements.")
                : ToAddressValue(before, wide);
        });
        table.Operation("get", 1, (self, args) =>
        {
            const string member = "WebAssembly.Table.get";
            Require(args, 1, member);
            WasmTable t = ((TableBox)self.Target).Table;
            return ToJs(t.Get(Index(t, args[0], member)));
        });
        table.Operation("set", 1, (self, args) =>
        {
            const string member = "WebAssembly.Table.set";
            Require(args, 1, member);
            WasmTable t = ((TableBox)self.Target).Table;
            long index = Index(t, args[0], member);
            t.Set(index, ElementValue(args, 1, ElementType(t)));
            return JsValue.Undefined;
        });
        table.Attribute("length", self =>
        {
            WasmTable t = ((TableBox)self.Target).Table;
            return ToAddressValue(t.Length, ((WasmTableType)t.Type).Is64);
        });
        return table;
    }

    private static WasmValueType ElementType(WasmTable table) => ((WasmTableType)table.Type).ElementType;

    private long Index(WasmTable table, JsValue value, string member)
    {
        ulong index = AddressValue(value, ((WasmTableType)table.Type).Is64, member);
        return index < (ulong)table.Length ? (long)index : throw RangeError($"{member}: index {index} is out of bounds.");
    }

    // An optional value: when it is left out, DefaultValue (undefined for externref, else the null reference,
    // which a type that is never null does not have).
    private WasmValue ElementValue(ReadOnlySpan<JsValue> args, int position, WasmValueType type) =>
        args.Length > position ? Convert(args[position], type)
        : type == WasmValueType.ExternRef ? Convert(JsValue.Undefined, type)
        : type.IsNullable ? WasmValue.Default(type)
        : throw TypeError($"A value of type {type} is required.");

    // ToWasm from a member of the API, where a refused allocation has to become the script error.
    private WasmValue Convert(JsValue value, WasmValueType type) => Create(() => ToWasm(value, type));

    // ---- Global ----------------------------------------------------------------------------------------

    private JsInterface DefineGlobal()
    {
        JsInterface global = Interface(GlobalBrand, 1, (args, newTarget) =>
        {
            const string member = "WebAssembly.Global";
            JsObject descriptor = Descriptor(args, member);
            bool mutable = JsRealm.ToBoolean(_realm.Get(descriptor, "mutable"));
            JsValue named = _realm.Get(descriptor, "value");
            WasmValueType type = (named.IsUndefined ? null : ToStringValue(named)) switch
            {
                "i32" => WasmValueType.I32,
                "i64" => WasmValueType.I64,
                "f32" => WasmValueType.F32,
                "f64" => WasmValueType.F64,
                "externref" => WasmValueType.ExternRef,
                "anyfunc" => WasmValueType.FuncRef,
                _ => throw TypeError($"{member}: \"value\" is not a type a global can be made with."),
            };

            // For an optional argument, undefined means it was left out.
            JsValue initial = Argument(args, 1);
            WasmValue value = !initial.IsUndefined ? Convert(initial, type)
                : type == WasmValueType.ExternRef ? Convert(JsValue.Undefined, type)
                : WasmValue.Default(type);
            WasmGlobal created = _engine.Store.CreateGlobal(new WasmGlobalType(type, mutable), value);
            JsHostObject wrapper = _global!.NewObject(new GlobalBox(created), newTarget);
            _engine.Globals.Add(created, wrapper);
            return JsValue.FromObject(wrapper);
        });

        global.Operation("valueOf", 0, (self, _) => GlobalValue(self));
        global.Attribute("value", GlobalValue, (self, value) =>
        {
            WasmGlobal g = ((GlobalBox)self.Target).Global;
            if (!g.GlobalType.Mutable)
            {
                throw TypeError("WebAssembly.Global.value: the global is immutable.");
            }

            g.Value = Convert(value, g.GlobalType.ValueType);
        });
        return global;
    }

    private JsValue GlobalValue(JsHostObject self)
    {
        WasmGlobal global = ((GlobalBox)self.Target).Global;
        return global.GlobalType.ValueType == WasmValueType.V128
            ? throw TypeError("WebAssembly.Global: a v128 value cannot be read from JavaScript.")
            : ToJs(global.Value);
    }
}
