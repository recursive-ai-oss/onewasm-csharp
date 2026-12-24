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

    // AddressValueToU64 for i32: [EnforceRange] unsigned long.
    private uint AddressValue(JsValue value, string member)
    {
        double number = _realm.ToNumber(value);
        double whole = Math.Truncate(number);
        return double.IsFinite(number) && whole >= 0 && whole <= uint.MaxValue
            ? (uint)whole
            : throw TypeError($"{member}: the value must be an integer from 0 to 4294967295.");
    }

    private void RequireAddress32(JsObject descriptor, string member)
    {
        JsValue address = _realm.Get(descriptor, "address");
        if (!address.IsUndefined && ToStringValue(address) != "i32")
        {
            throw TypeError($"{member}: only 32-bit addresses are supported.");
        }
    }

    private (uint Initial, uint? Maximum) Limits(JsObject descriptor, string member)
    {
        JsValue initial = _realm.Get(descriptor, "initial");
        if (initial.IsUndefined)
        {
            throw TypeError($"{member}: the descriptor needs \"initial\".");
        }

        uint minimum = AddressValue(initial, member);
        JsValue maximum = _realm.Get(descriptor, "maximum");
        return (minimum, maximum.IsUndefined ? null : AddressValue(maximum, member));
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
            RequireAddress32(descriptor, member);
            (uint initial, uint? maximum) = Limits(descriptor, member);

            // Refused rather than ignored: a page asks for a shared memory to learn whether there is one.
            if (JsRealm.ToBoolean(_realm.Get(descriptor, "shared")))
            {
                throw TypeError($"{member}: shared memory is not supported.");
            }

            if (initial > MaxPages || maximum > MaxPages || maximum < initial)
            {
                throw RangeError($"{member}: the limits are not valid for a memory.");
            }

            WasmMemory created = Create(() => _engine.Store.CreateMemory(new WasmMemoryType(initial, maximum)));
            var box = new MemoryBox(_realm, created);
            box.Object = _memory!.NewObject(box, newTarget);
            _engine.Memories.Add(created, box);
            return JsValue.FromObject(box.Object);
        });

        memory.Operation("grow", 1, (self, args) =>
        {
            const string member = "WebAssembly.Memory.grow";
            Require(args, 1, member);
            uint delta = AddressValue(args[0], member);
            long before = Create(() => ((MemoryBox)self.Target).Memory.Grow(delta));
            return before < 0
                ? throw RangeError($"{member}: the memory cannot grow by {delta} pages.")
                : JsValue.FromNumber(before);
        });
        memory.Operation("toFixedLengthBuffer", 0, (self, _) => JsValue.FromObject(((MemoryBox)self.Target).Buffer));
        memory.Attribute("buffer", self => JsValue.FromObject(((MemoryBox)self.Target).Buffer));
        return memory;
    }

    // ---- Table -----------------------------------------------------------------------------------------

    private JsInterface DefineTable()
    {
        JsInterface table = Interface(TableBrand, 1, (args, newTarget) =>
        {
            const string member = "WebAssembly.Table";
            JsObject descriptor = Descriptor(args, member);
            RequireAddress32(descriptor, member);
            JsValue element = _realm.Get(descriptor, "element");
            WasmValueType type = (element.IsUndefined ? null : ToStringValue(element)) switch
            {
                "anyfunc" => WasmValueType.FuncRef,
                "externref" => WasmValueType.ExternRef,
                _ => throw TypeError($"{member}: \"element\" must be \"anyfunc\" or \"externref\"."),
            };
            (uint initial, uint? maximum) = Limits(descriptor, member);
            if (maximum < initial)
            {
                throw RangeError($"{member}: \"maximum\" is below \"initial\".");
            }

            WasmValue value = ElementValue(args, 1, type);
            WasmTable created = Create(() => _engine.Store.CreateTable(new WasmTableType(type, initial, maximum), value));
            JsHostObject wrapper = _table!.NewObject(new TableBox(created), newTarget);
            _engine.Tables.Add(created, wrapper);
            return JsValue.FromObject(wrapper);
        });

        table.Operation("grow", 1, (self, args) =>
        {
            const string member = "WebAssembly.Table.grow";
            Require(args, 1, member);
            WasmTable t = ((TableBox)self.Target).Table;
            uint delta = AddressValue(args[0], member);
            WasmValue value = ElementValue(args, 1, ElementType(t));
            long before = Create(() => t.Grow(delta, value));
            return before < 0
                ? throw RangeError($"{member}: the table cannot grow by {delta} elements.")
                : JsValue.FromNumber(before);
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
        table.Attribute("length", self => JsValue.FromNumber(((TableBox)self.Target).Table.Length));
        return table;
    }

    private static WasmValueType ElementType(WasmTable table) => ((WasmTableType)table.Type).ElementType;

    private long Index(WasmTable table, JsValue value, string member)
    {
        uint index = AddressValue(value, member);
        return index < table.Length ? index : throw RangeError($"{member}: index {index} is out of bounds.");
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
