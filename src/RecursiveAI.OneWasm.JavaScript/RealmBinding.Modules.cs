using System.Runtime.CompilerServices;
using RecursiveAI.OneEcma;
using RecursiveAI.OneWasm.Validation;
using RecursiveAI.OneWasm.Binary;

namespace RecursiveAI.OneWasm.JavaScript;

// validate, compile, instantiate, Module and Instance.
internal sealed partial class RealmBinding
{
    // What script may compile. Threads need shared memories that script can make: until then validate says no,
    // and pages use what they have without them.
    private const WasmFeatures ScriptFeatures = WasmFeatures.Gc;

    private JsValue Validate(ReadOnlySpan<JsValue> args)
    {
        Require(args, 1, "WebAssembly.validate");
        RequireBufferSource(args[0], "WebAssembly.validate");
        CompileOptions options = ReadCompileOptions(Argument(args, 1), "WebAssembly.validate");
        byte[] bytes = CopyBytes(args[0], "WebAssembly.validate", compiles: false);
        WasmModule module;
        try
        {
            module = CompileNow(bytes);
        }
        catch (WasmException error) when (error is WasmCompileException or WasmLimitException)
        {
            return JsValue.False;
        }

        return JsValue.FromBoolean(options.Problem(module) is null);
    }

    private JsValue Compile(ReadOnlySpan<JsValue> args)
    {
        const string member = "WebAssembly.compile";
        Require(args, 1, member);
        RequireBufferSource(args[0], member);
        CompileOptions options = ReadCompileOptions(Argument(args, 1), member);
        return CompileLater(CopyBytes(args[0], member), options);
    }

    // "Construct a WebAssembly module object", once the imports suit the options.
    private JsHostObject NewModule(WasmModule module, CompileOptions options, JsObject? newTarget = null)
    {
        if (options.Problem(module) is { } problem)
        {
            throw CompileError(problem);
        }

        // What script can keep is charged to the store, until the module is collected.
        try
        {
            _engine.Store.ChargeModule(module);
        }
        catch (WasmLimitException error)
        {
            throw CompileError(error.Message);
        }

        var box = new ModuleBox(module, options);
        return newTarget is null ? _module.NewObject(box) : _module.NewObject(box, newTarget);
    }

    // A module another realm compiled. The host's RefuseCompile is about compiling from bytes, which this is not.
    public JsObject NewModule(WasmModulePayload payload)
    {
        ModuleData data = payload.Module.Data;

        // Kept alive by this engine from now on, so charged to it, as CopyBytes charges a compile. The engine
        // adopts the array, which nothing writes to, and script never sees the buffer.
        _realm.NewArrayBuffer(data.Bytes);

        // What was allowed where it was compiled is allowed here, or else only validating it again can tell.
        if ((data.Features & ~ScriptFeatures) != 0 || !CompilesAllThat(_engine.Limits, data.Limits))
        {
            WasmModule.CompileOwned(data.Bytes, _engine.Limits, ScriptFeatures);
        }

        // The host's caller is told of the limit as it is, not as a CompileError.
        _engine.Store.ChargeModule(payload.Module);
        return NewModule(payload.Module, payload.Options);
    }

    // Whether every module within the other limits is within these, as far as compiling goes.
    private static bool CompilesAllThat(WasmLimits these, WasmLimits other) =>
        these.MaxModuleSize >= other.MaxModuleSize
        && these.MaxFunctions >= other.MaxFunctions
        && these.MaxLocals >= other.MaxLocals
        && these.MaxParameters >= other.MaxParameters
        && these.MaxNestingDepth >= other.MaxNestingDepth
        && these.MaxStackSlots >= other.MaxStackSlots;

    // "Asynchronously compile a WebAssembly module": the promise of a Module object.
    private JsValue CompileLater(byte[] bytes, CompileOptions options)
    {
        // The module resolves the caller's promise from here, and the bridge's gets nothing: a compile that was
        // cancelled must leave the caller's unsettled, whatever the bridge does with its own.
        JsPromise result = _realm.NewPromise();
        var pending = new PendingCompile(_pending, _engine.Compiles, _realm);

        // Cancelled by whatever stops the engine's run. Asked in the call from script, which has the engine drop
        // what the compile gives once it has fired.
        CancellationToken stop = _realm.Engine.StopToken;
        pending.Charge.Stop = stop;

        // Asked here, on the engine's thread, and not when the work starts.
        byte[]? kept = bytes;
        if (!pending.Charge.TryAdd(bytes.Length))
        {
            pending.Outcome.TrySetResult(new WasmLimitException(WasmLimitKind.Memory, "Too many bytes are waiting to be compiled."));
            kept = null;
        }

        ReleaseOnCancel(pending);
        if (kept is not null)
        {
            pending.Expect();
        }

        Func<object, JsValue> complete = outcome =>
        {
            pending.Release();

            // A released realm hears nothing, whether or not its compile was still going when it was released. Nor
            // does a stopped run, for a host whose bridge brings the outcome all the same.
            if (_compileCancellation.IsCancellationRequested || stop.IsCancellationRequested || _realm.IsReleased)
            {
                return JsValue.Undefined;
            }

            if (outcome is not WasmModule module)
            {
                throw CompileError(((WasmException)outcome).Message);
            }

            result.Resolve(JsValue.FromObject(NewModule(module, options)));
            return JsValue.Undefined;
        };
        pending.Charge.Watch(complete);
        try
        {
            JsValue compiled = _bridge(
                _realm,
                StartCompile(
                    kept, _engine.Limits, pending.Outcome, _engine.Compiles.Owner,
                    new WeakReference<ScriptEngine>(_realm.Engine), pending.Charge, _compileCancellation, stop),
                complete);
            React(compiled, static _ => { }, error =>
            {
                pending.Release();
                RejectCompile(result, error);
            });
        }
        catch
        {
            // A host's bridge can throw, and a stop can come here: nothing will deal with this compile.
            pending.Release();
            throw;
        }

        return result.Value;
    }

    // A cancelled compile may never reach its promise, and its bytes are not held any more. Its outcome stays until
    // the promise is dealt with, as whatever waits for it may still have to be told.
    private void ReleaseOnCancel(PendingCompile pending)
    {
        if (_compileCancellation.CanBeCanceled)
        {
            // Not disposed as the outcome arrives: cancelling can give it one, and another thread would then take this
            // away before the token has come to it.
            pending.OnCancel = _compileCancellation.UnsafeRegister(
                static state => ((CompileCharge)state!).Release(), pending.Charge);
        }
    }

    // Compiling while script waits. It can be stopped as running code can: the same looks, at the same places for
    // the same bytes, so that a replay makes them too.
    private WasmModule CompileNow(byte[] bytes) =>
        WasmModule.CompileOwned(bytes, _engine.Limits, ScriptFeatures, _engine.Store.Checkpoint, onThisThread: true);

    // Nothing waits for the module of an engine that was stopped or dropped, or of a released realm. A stream that
    // has not ended is otherwise left until it is collected with its realm: ending it would queue a completion that
    // holds the realm until the engine takes it.
    // Nor for one whose outcome was collected: its stream's body was dropped with its realm. The stop token is asked
    // as well as listened to: it says it is cancelled at once, and its callbacks run a little later.
    private static Func<bool> Abandoned(
        WeakReference<ScriptEngine> engine, WeakReference<TaskCompletionSource<object>> outcome, CompileCharge charge,
        CancellationToken stop) =>
        () => stop.IsCancellationRequested
            || !engine.TryGetTarget(out ScriptEngine? running) || running.IsTerminated
            || (charge.Expected && charge.RealmReleased) || !outcome.TryGetTarget(out _);

    // Settling a promise runs what the page hung on it, which a page that is gone must not have run.
    private void RejectCompile(JsPromise result, JsValue reason)
    {
        if (!_compileCancellation.IsCancellationRequested)
        {
            result.Reject(reason);
        }
    }

    // What a cancelled compile ends with, which nothing reads: its task must not fail, or a bridge would reject.
    private static readonly object Cancelled = new();

    // Static, so that nothing here holds the realm: a host that abandons a page while a compile runs must be able to
    // let all of it go. A lambda beside one that uses this object would share its captures, and with them this object.
    private static Func<Task<object>> StartCompile(
        byte[]? bytes, WasmLimits limits, TaskCompletionSource<object> outcome, CompileOwner owner,
        WeakReference<ScriptEngine> engine, CompileCharge charge, CancellationToken cancellation, CancellationToken stop)
    {
        // Emptied by whichever comes first, the start or the cancellation.
        var waiting = new StrongBox<byte[]?>(bytes);
        return () =>
        {
            var weak = new WeakReference<TaskCompletionSource<object>>(outcome);
            // The page going away or a stop of the engine's. Disposed when the compile has ended, so that the
            // engine's token does not gather one of these for every compile.
            var either = CancellationTokenSource.CreateLinkedTokenSource(cancellation, stop);
            CancellationToken ends = either.Token;
            CancellationTokenRegistration registration = ends.UnsafeRegister(
                _ =>
                {
                    Interlocked.Exchange(ref waiting.Value, null);
                    if (weak.TryGetTarget(out TaskCompletionSource<object>? target))
                    {
                        target.TrySetResult(Cancelled);
                    }
                },
                null);
            if (Interlocked.Exchange(ref waiting.Value, null) is { } taken)
            {
                Task<WasmModule> compiled = WasmStreamingCompiler.CompileOwnedAsync(
                    taken, limits, ScriptFeatures, ends, Abandoned(engine, weak, charge, stop), owner);
                Forward(compiled, weak, registration, either, stop);
            }
            else
            {
                registration.Dispose();
                either.Dispose();
            }

            return outcome.Task;
        };
    }

    // Not ContinueWith, which would take the caller's execution context to the pool, and the engine may be in it.
    private static void Forward(
        Task<WasmModule> compiled, WeakReference<TaskCompletionSource<object>> weak,
        CancellationTokenRegistration registration, CancellationTokenSource either, CancellationToken stop) =>
        compiled.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(() =>
        {
            bool cancelled = either.IsCancellationRequested || stop.IsCancellationRequested;
            registration.Dispose();
            either.Dispose();
            if (!weak.TryGetTarget(out TaskCompletionSource<object>? outcome))
            {
                return;
            }

            if (compiled.IsCompletedSuccessfully)
            {
                outcome.TrySetResult(compiled.Result);
            }
            else if (compiled.IsCanceled)
            {
                // The CompileError has to be made on the engine's thread.
                outcome.TrySetResult(cancelled
                    ? Cancelled
                    : new WasmLimitException(WasmLimitKind.Terminated, "The engine was terminated."));
            }
            else if (compiled.Exception!.InnerException is WasmException error)
            {
                outcome.TrySetResult(error);
            }
            else
            {
                outcome.TrySetException(compiled.Exception.InnerException!);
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
            List<WasmExtern> imports = ReadImports(box, importObject);
            return Then(_later, default, _ => JsValue.FromObject(NewInstance(box.Module, imports, null)));
        }

        RequireBufferSource(source, "WebAssembly.instantiate");
        CompileOptions options = ReadCompileOptions(Argument(args, 2), "WebAssembly.instantiate");
        JsValue compiled = CompileLater(CopyBytes(source, "WebAssembly.instantiate"), options);
        return InstantiateCompiled(compiled, importObject, "WebAssembly.instantiate");
    }

    // "Instantiate a promise of a module".
    private JsValue InstantiateCompiled(JsValue compiled, JsValue importObject, string member) =>
        Then(_chain, compiled, moduleObject =>
        {
            // Script can put a then() on Object.prototype and so choose what the module's promise is resolved with.
            ModuleBox made = RequirePlatform<ModuleBox>(moduleObject, member, "Module");
            JsObject instance = NewInstance(made.Module, ReadImports(made, importObject), null);
            JsObject result = _realm.NewObject();
            _realm.DefineData(result, "module", moduleObject);
            _realm.DefineData(result, "instance", JsValue.FromObject(instance));
            return JsValue.FromObject(result);
        });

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
            RequireBufferSource(args[0], "WebAssembly.Module");
            CompileOptions options = ReadCompileOptions(Argument(args, 1), "WebAssembly.Module");
            byte[] bytes = CopyBytes(args[0], "WebAssembly.Module");
            WasmModule compiled;
            try
            {
                compiled = CompileNow(bytes);
            }
            catch (WasmException error)
            {
                throw CompileError(error.Message);
            }

            return JsValue.FromObject(NewModule(compiled, options, newTarget));
        });

        module.StaticOperation("exports", 1, (_, args) =>
        {
            Require(args, 1, "WebAssembly.Module.exports");
            WasmModule m = RequirePlatform<ModuleBox>(args[0], "WebAssembly.Module.exports", "Module").Module;
            return Array(m.Exports.Select(e =>
            {
                _engine.Passing(1);
                return Record(("name", e.Name), ("kind", Kind(e.Type)));
            }));
        });
        module.StaticOperation("imports", 1, (_, args) =>
        {
            Require(args, 1, "WebAssembly.Module.imports");
            ModuleBox box = RequirePlatform<ModuleBox>(args[0], "WebAssembly.Module.imports", "Module");

            // What the options supply is no import of the module as far as script can tell.
            return Array(box.Module.Imports.Where(i => !box.Options.Supplies(i.Module, i.Name)).Select(i =>
            {
                _engine.Passing(1);
                return Record(("module", i.Module), ("name", i.Name), ("kind", Kind(i.Type)));
            }));
        });
        module.StaticOperation("customSections", 2, (_, args) =>
        {
            Require(args, 2, "WebAssembly.Module.customSections");
            WasmModule m = RequirePlatform<ModuleBox>(args[0], "WebAssembly.Module.customSections", "Module").Module;
            string name = ToStringValue(args[1]);
            _engine.Passing(m.CustomSections.Count);
            return Array(m.CustomSections.Where(s => s.Name == name)
                .Select(s =>
                {
                    // A buffer is far more work than a name passed over.
                    _engine.Passing(16);
                    return JsValue.FromObject(_realm.NewArrayBuffer(s.Data.Span));
                }));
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
            ModuleBox box = RequirePlatform<ModuleBox>(args[0], "WebAssembly.Instance", "Module");
            JsValue importObject = ImportObject(Argument(args, 1), "WebAssembly.Instance");
            return JsValue.FromObject(NewInstance(box.Module, ReadImports(box, importObject), newTarget));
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
            _engine.Passing(1);
            _realm.DefineData(exports, export.Name, JsValue.FromObject(Wrap(export.Value)));
        }

        _realm.Call(_freeze, JsValue.Undefined, JsValue.FromObject(exports));
        var box = new InstanceBox(exports);
        return newTarget is null ? _instance.NewObject(box) : _instance.NewObject(box, newTarget);
    }

    // "Read the imports".
    private List<WasmExtern> ReadImports(ModuleBox box, JsValue importObject)
    {
        IReadOnlyList<WasmImportDescriptor> descriptors = box.Module.Imports;
        if (descriptors.Count > 0 && importObject.IsUndefined)
        {
            throw TypeError("The module has imports, so an imports object is required.");
        }

        CompileOptions options = box.Options;
        var imports = new List<WasmExtern>(descriptors.Count);
        int functions = 0;
        foreach ((string moduleName, string name, WasmExternType type) in descriptors)
        {
            _engine.Passing(1);

            // A string constant is its own name; a builtin is a new function for each instance.
            if (moduleName == options.StringModule)
            {
                var constant = (WasmGlobalType)type;
                imports.Add(_engine.Store.CreateGlobal(
                    constant, WasmValue.FromReference(constant.ValueType, JsValue.FromString(name))));
                continue;
            }

            if (options.Builtin(moduleName, name) is { } builtin)
            {
                WasmFunction made = _engine.Store.CreateFunction(builtin.Type, builtin.Bind(_engine.MaxStringLength));
                _engine.HostFunctionNames.Add(
                    made, functions++.ToString(System.Globalization.CultureInfo.InvariantCulture));
                imports.Add(made);
                continue;
            }

            JsValue space = _realm.Get(importObject.AsObject!, moduleName);
            if (!space.IsObject)
            {
                throw TypeError($"Import \"{moduleName}\" \"{name}\": the imports object has no object \"{moduleName}\".");
            }

            JsValue value = _realm.Get(space.AsObject!, name);
            WasmExtern? import = type switch
            {
                WasmFunctionType function => ImportFunction(value, function, functions++),
                WasmGlobalType global => Create(() => ImportGlobal(value, global)),
                WasmMemoryType => Platform<MemoryBox>(value)?.Memory,
                WasmTagType => Platform<TagBox>(value)?.Tag,
                _ => Platform<TableBox>(value)?.Table,
            };
            imports.Add(import ?? throw LinkError($"Import \"{moduleName}\" \"{name}\" is not a {Kind(type)} that fits."));
        }

        return imports;
    }
}
