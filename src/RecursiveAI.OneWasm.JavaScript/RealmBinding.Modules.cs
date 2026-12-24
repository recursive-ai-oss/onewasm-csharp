using RecursiveAI.OneEcma;

namespace RecursiveAI.OneWasm.JavaScript;

// validate, compile, instantiate, Module and Instance.
internal sealed partial class RealmBinding
{
    // What script may compile. Threads need shared memories that script can make, and collected objects values
    // that can cross to it: until then validate says no, and pages use what they have without them.
    private const WasmFeatures ScriptFeatures = WasmFeatures.None;

    private JsValue Validate(ReadOnlySpan<JsValue> args)
    {
        Require(args, 1, "WebAssembly.validate");
        byte[] bytes = CopyBytes(args[0], "WebAssembly.validate", compiles: false);
        return JsValue.FromBoolean(WasmModule.Validate(bytes, _engine.Limits, ScriptFeatures));
    }

    private JsValue Compile(ReadOnlySpan<JsValue> args)
    {
        Require(args, 1, "WebAssembly.compile");
        return CompileLater(CopyBytes(args[0], "WebAssembly.compile"));
    }

    // "Asynchronously compile a WebAssembly module": the promise of a Module object.
    private JsValue CompileLater(byte[] bytes)
    {
        return _bridge(
            _realm,
            StartCompile(bytes, _engine.Limits),
            result => result is WasmModule module
                ? JsValue.FromObject(_module.NewObject(new ModuleBox(module)))
                : throw CompileError(((WasmException)result).Message));
    }

    // Static, so that the work on the pool thread cannot hold the realm: a host that abandons a page while a
    // compile runs must be able to let all of it go. A lambda beside one that uses this object would share its
    // captures, and with them this object.
    private static Func<Task<object>> StartCompile(byte[] bytes, WasmLimits limits) => () => Task.Run<object>(() =>
    {
        try
        {
            return WasmModule.CompileOwned(bytes, limits, ScriptFeatures);
        }
        catch (WasmException error)
        {
            // The CompileError has to be made on the engine's thread.
            return error;
        }
    });

    private JsValue Instantiate(ReadOnlySpan<JsValue> args)
    {
        Require(args, 1, "WebAssembly.instantiate");
        JsValue source = args[0];
        JsValue importObject = ImportObject(Argument(args, 1), "WebAssembly.instantiate");
        if (Platform<ModuleBox>(source) is { } box)
        {
            // The imports are read now, the instance is made in a later job.
            List<WasmExtern> imports = ReadImports(box.Module, importObject);
            return Then(_later, default, _ => JsValue.FromObject(NewInstance(box.Module, imports, null)));
        }

        JsValue compiled = CompileLater(CopyBytes(source, "WebAssembly.instantiate"));
        return Then(_chain, compiled, moduleObject =>
        {
            // Script can put a then() on Object.prototype and so choose what the module's promise is resolved with.
            WasmModule module = RequirePlatform<ModuleBox>(moduleObject, "WebAssembly.instantiate", "Module").Module;
            JsObject instance = NewInstance(module, ReadImports(module, importObject), null);
            JsObject result = _realm.NewObject();
            _realm.DefineData(result, "module", moduleObject);
            _realm.DefineData(result, "instance", JsValue.FromObject(instance));
            return JsValue.FromObject(result);
        });
    }

    // promise.then(next), or a resolved promise's when there is no promise yet. The reaction runs again in a
    // replay, as the members of the API do.
    private JsValue Then(JsValue helper, JsValue promise, Func<JsValue, JsValue> next)
    {
        JsValue reaction = JsValue.FromObject(_realm.NewFunction(
            "", 1, (_, a) => next(Argument(a, 0)), runAgainInReplay: true));
        return promise.IsUndefined
            ? _realm.Call(helper, JsValue.Undefined, reaction)
            : _realm.Call(helper, JsValue.Undefined, promise, reaction);
    }

    private JsValue ImportObject(JsValue value, string member) =>
        value.IsUndefined || value.IsObject ? value : throw TypeError($"{member}: the imports must be an object.");

    private JsInterface DefineModule()
    {
        JsInterface module = Interface(ModuleBrand, 1, (args, newTarget) =>
        {
            Require(args, 1, "WebAssembly.Module");
            byte[] bytes = CopyBytes(args[0], "WebAssembly.Module");
            WasmModule compiled;
            try
            {
                compiled = WasmModule.CompileOwned(bytes, _engine.Limits, ScriptFeatures);
            }
            catch (WasmException error)
            {
                throw CompileError(error.Message);
            }

            return JsValue.FromObject(_module!.NewObject(new ModuleBox(compiled), newTarget));
        });

        module.StaticOperation("exports", 1, (_, args) =>
        {
            Require(args, 1, "WebAssembly.Module.exports");
            WasmModule m = RequirePlatform<ModuleBox>(args[0], "WebAssembly.Module.exports", "Module").Module;
            return Array(m.Exports.Select(e => Record(("name", e.Name), ("kind", Kind(e.Type)))));
        });
        module.StaticOperation("imports", 1, (_, args) =>
        {
            Require(args, 1, "WebAssembly.Module.imports");
            WasmModule m = RequirePlatform<ModuleBox>(args[0], "WebAssembly.Module.imports", "Module").Module;
            return Array(m.Imports.Select(i => Record(("module", i.Module), ("name", i.Name), ("kind", Kind(i.Type)))));
        });
        module.StaticOperation("customSections", 2, (_, args) =>
        {
            Require(args, 2, "WebAssembly.Module.customSections");
            WasmModule m = RequirePlatform<ModuleBox>(args[0], "WebAssembly.Module.customSections", "Module").Module;
            string name = ToStringValue(args[1]);
            return Array(m.CustomSections.Where(s => s.Name == name)
                .Select(s => JsValue.FromObject(_realm.NewArrayBuffer(s.Data.Span))));
        });
        return module;
    }

    private JsValue Array(IEnumerable<JsValue> items) => JsValue.FromObject(_realm.NewArray(items.ToArray()));

    private JsValue Record(params ReadOnlySpan<(string Key, string Value)> members)
    {
        JsObject record = _realm.NewObject();
        foreach ((string key, string value) in members)
        {
            _realm.DefineData(record, key, JsValue.FromString(value));
        }

        return JsValue.FromObject(record);
    }

    private static string Kind(WasmExternType type) => type.Kind switch
    {
        WasmExternalKind.Function => "function",
        WasmExternalKind.Table => "table",
        WasmExternalKind.Memory => "memory",
        WasmExternalKind.Tag => "tag",
        _ => "global",
    };

    private JsInterface DefineInstance()
    {
        JsInterface instance = Interface(InstanceBrand, 1, (args, newTarget) =>
        {
            Require(args, 1, "WebAssembly.Instance");
            WasmModule module = RequirePlatform<ModuleBox>(args[0], "WebAssembly.Instance", "Module").Module;
            JsValue importObject = ImportObject(Argument(args, 1), "WebAssembly.Instance");
            return JsValue.FromObject(NewInstance(module, ReadImports(module, importObject), newTarget));
        });
        instance.Attribute("exports", self => JsValue.FromObject(((InstanceBox)self.Target).Exports));
        return instance;
    }

    // "Instantiate the core of a WebAssembly module" and "create an exports object".
    private JsHostObject NewInstance(WasmModule module, List<WasmExtern> imports, JsObject? newTarget)
    {
        WasmInstance instance;
        try
        {
            instance = _engine.Store.Instantiate(module, imports);
        }
        catch (WasmException error)
        {
            throw Translate(error);
        }

        JsObject exports = _realm.NewObject(null);
        foreach (WasmExport export in instance.Exports)
        {
            _realm.DefineData(exports, export.Name, JsValue.FromObject(Wrap(export.Value)));
        }

        _realm.Call(_freeze, JsValue.Undefined, JsValue.FromObject(exports));
        var box = new InstanceBox(exports);
        return newTarget is null ? _instance.NewObject(box) : _instance.NewObject(box, newTarget);
    }

    // "Read the imports".
    private List<WasmExtern> ReadImports(WasmModule module, JsValue importObject)
    {
        IReadOnlyList<WasmImportDescriptor> descriptors = module.Imports;
        if (descriptors.Count > 0 && importObject.IsUndefined)
        {
            throw TypeError("The module has imports, so an imports object is required.");
        }

        var imports = new List<WasmExtern>(descriptors.Count);
        int functions = 0;
        foreach ((string moduleName, string name, WasmExternType type) in descriptors)
        {
            JsValue space = _realm.Get(importObject.AsObject!, moduleName);
            if (!space.IsObject)
            {
                throw TypeError($"Import \"{moduleName}\" \"{name}\": the imports object has no object \"{moduleName}\".");
            }

            JsValue value = _realm.Get(space.AsObject!, name);
            WasmExtern? import = type switch
            {
                WasmFunctionType function => ImportFunction(value, function, functions++),
                WasmGlobalType global => ImportGlobal(value, global),
                WasmMemoryType => Platform<MemoryBox>(value)?.Memory,
                WasmTagType => Platform<TagBox>(value)?.Tag,
                _ => Platform<TableBox>(value)?.Table,
            };
            imports.Add(import ?? throw LinkError($"Import \"{moduleName}\" \"{name}\" is not a {Kind(type)} that fits."));
        }

        return imports;
    }
}
