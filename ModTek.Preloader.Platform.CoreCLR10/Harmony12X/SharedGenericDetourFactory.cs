using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using HarmonyLib.Public.Patching;
using MonoMod.Cil;
using MonoMod.Core;
using MonoMod.Core.Platforms;
using MonoMod.Utils;

namespace ModTek.Preloader.Harmony12X;

// Keeps patches on generic code whose type arguments are reference types. CoreCLR compiles one body for all of them and
// reports it to MonoMod as Foo<__Canon>.M, so MonoMod, which looks for the Foo<MechDef>.M it patched:
// - does not patch the body again when tiered compilation replaces it: the patch silently stops running
// - runs the patched copy, made for MechDef, for every other type argument too
// Here such a body gets one jump to a dispatcher, which finds the real type argument and calls a copy made for it. Every
// recompiled body gets the jump again. Patches still run for all reference type arguments, as Harmony documents: some
// mods patch a type argument the game never uses. Only a type argument with patches of its own runs just those.
// All other methods go to MonoMod unchanged.
internal sealed class SharedGenericDetourFactory : IDetourFactory
{
    private const short NotInline = 0x2000; // MethodDesc flag, see FxCoreBaseRuntime.DisableInlining in MonoMod
    private const int FlagsOffset = 6;

    private static readonly List<Group> Groups = new(); // the dispatchers refer to their group by index

    private readonly IDetourFactory _inner;
    private readonly bool _dispatch;
    private readonly Action<string> _log;
    private readonly PlatformTriple _triple = PlatformTriple.Current;
    private readonly bool _canFlagSharedMethods;
    private readonly ConcurrentDictionary<(Module, int, string), Group> _groups = new();
    private readonly ConcurrentDictionary<(Module, int, string), MethodBase> _unprotected = new();
    // by MethodDesc, which reflection cannot reach: the shared generic methods compiled so far
    private readonly ConcurrentDictionary<IntPtr, MethodBase> _sharedMethods = new();
    private readonly ConcurrentDictionary<string, bool> _logged = new();

    internal static void Install(bool dispatch, Action<string> log)
    {
        DetourFactory.SetCurrentFactory(inner => new SharedGenericDetourFactory(inner, dispatch, log));
    }

    private SharedGenericDetourFactory(IDetourFactory inner, bool dispatch, Action<string> log)
    {
        _inner = inner;
        _dispatch = dispatch;
        _log = log;
        _canFlagSharedMethods = CheckInliningFlag();
        _triple.Runtime.OnMethodCompiled += OnMethodCompiled;
    }

    public bool SupportsNativeDetourOrigEntrypoint => _inner.SupportsNativeDetourOrigEntrypoint;

    public ICoreNativeDetour CreateNativeDetour(CreateNativeDetourRequest request) => _inner.CreateNativeDetour(request);

    public ICoreDetour CreateDetour(CreateDetourRequest request)
    {
        var source = _triple.GetIdentifiable(request.Source);
        if (!IsShared(source))
        {
            return _inner.CreateDetour(request);
        }

        var key = Key(source);
        if (_dispatch)
        {
            try
            {
                if (CanDispatch(source, request.Target))
                {
                    var group = _groups.GetOrAdd(key, _ => new Group(this, source));
                    DisableInlining(source, key);
                    var detour = new Detour(group, source, request.Target);
                    if (request.ApplyByDefault)
                    {
                        detour.Apply();
                    }
                    LogLater("kept", source);
                    return detour;
                }
            }
            catch (Exception e)
            {
                _log($"[generic-patch] Could not dispatch {Describe(source)}, leaving it to MonoMod: {e}");
            }
        }

        // compiled only once, so there is no recompiled body to lose the patch in
        var compiledOnce = ((int)source.GetMethodImplementationFlags() & (int)MethodImplOptions.AggressiveOptimization) != 0;
        if (!compiledOnce)
        {
            _triple.Compile(source); // MonoMod would do it next; after this, every body is a replacement
            _unprotected[key] = source;
        }
        LogLater(compiledOnce ? "kept by the injector" : "AT RISK", source);
        return _inner.CreateDetour(request);
    }

    private static bool CanDispatch(MethodBase source, MethodBase target)
    {
        return source.DeclaringType is { IsInterface: false }
            && source.GetMethodBody() != null
            && (source.CallingConvention & CallingConventions.VarArgs) == 0
            && target is MethodInfo { IsStatic: true }
            && target.GetParameters().Length == source.GetParameters().Length + (source.IsStatic ? 0 : 1);
    }

    #region identity of a shared body

    internal static bool IsShared(MethodBase method)
    {
        return IsGeneric(method) && !method.ContainsGenericParameters && GenericArguments(method).Any(IsSharedArgument);
    }

    private static bool IsGeneric(MethodBase method)
    {
        return method is not DynamicMethod && (method.IsGenericMethod || method.DeclaringType is { IsGenericType: true });
    }

    private static IEnumerable<Type> GenericArguments(MethodBase method)
    {
        var ofType = method.DeclaringType is { IsGenericType: true } type ? type.GetGenericArguments() : Type.EmptyTypes;
        return method.IsGenericMethod ? ofType.Concat(method.GetGenericArguments()) : ofType;
    }

    private static bool IsSharedArgument(Type type)
    {
        return !type.IsValueType || (type.IsGenericType && type.GetGenericArguments().Any(IsSharedArgument));
    }

    // the same for all instantiations that share a body, __Canon included
    private static (Module, int, string) Key(MethodBase method)
    {
        return (method.Module, method.MetadataToken, string.Join(",", GenericArguments(method).Select(Canonical)));
    }

    private static string Canonical(Type type)
    {
        if (!type.IsValueType)
        {
            return "*";
        }
        return IsSharedArgument(type)
            ? $"{type.GetGenericTypeDefinition().TypeHandle.Value}<{string.Join(",", type.GetGenericArguments().Select(Canonical))}>"
            : type.TypeHandle.Value.ToString();
    }

    private static bool IsSameInstantiation(MethodBase a, MethodBase b)
    {
        return a.MetadataToken == b.MetadataToken
            && a.Module == b.Module
            && a.DeclaringType == b.DeclaringType
            && GenericArguments(a).SequenceEqual(GenericArguments(b));
    }

    #endregion

    #region inlining

    // MonoMod flags the method handed out by reflection. For a generic method that is a wrapper, while the JIT asks the
    // shared method if it may be inlined.
    private void DisableInlining(MethodBase source, (Module, int, string) key)
    {
        _triple.TryDisableInlining(source);
        if (!source.IsGenericMethod)
        {
            return;
        }
        foreach (var (desc, method) in _sharedMethods)
        {
            if (method.MetadataToken == source.MetadataToken && Key(method) == key)
            {
                FlagNotInline(desc);
            }
        }
    }

    private void FlagNotInline(IntPtr desc)
    {
        if (_canFlagSharedMethods)
        {
            Marshal.WriteInt16(desc, FlagsOffset, (short)(Marshal.ReadInt16(desc, FlagsOffset) | NotInline));
        }
    }

    [MethodImpl(MethodImplOptions.NoOptimization)]
    private static void InliningProbe()
    {
    }

    // does MonoMod set the flag where this class would set it?
    private bool CheckInliningFlag()
    {
        var method = typeof(SharedGenericDetourFactory).GetMethod(nameof(InliningProbe), BindingFlags.Static | BindingFlags.NonPublic)!;
        var desc = method.MethodHandle.Value;
        var before = Marshal.ReadInt16(desc, FlagsOffset);
        if (!_triple.TryDisableInlining(method) || Marshal.ReadInt16(desc, FlagsOffset) != (short)(before | NotInline))
        {
            _log("[generic-patch] Unknown method flags: patches on small generic methods might be inlined away.");
            return false;
        }
        return true;
    }

    #endregion

    // runs inside the JIT, on any thread, for every method: stay cheap and never throw
    private void OnMethodCompiled(RuntimeMethodHandle handle, MethodBase method, IntPtr code, IntPtr codeRw, ulong size)
    {
        try
        {
            if (method == null || !IsGeneric(method))
            {
                return;
            }

            if (method.IsGenericMethod && IsShared(method))
            {
                _sharedMethods[handle.Value] = method;
            }
            var key = Key(method);
            if (_groups.TryGetValue(key, out var group))
            {
                if (method.IsGenericMethod)
                {
                    FlagNotInline(handle.Value);
                }
                group.Redirect(code, codeRw, (int)size);
            }
            if (_unprotected.TryGetValue(key, out var patched))
            {
                LogLater("LOST, its method was recompiled", patched);
            }
        }
        catch (Exception e)
        {
            ThreadPool.UnsafeQueueUserWorkItem(_ => _log($"[generic-patch] LOST, could not patch a recompiled body: {e}"), null);
        }
    }

    #region log

    // not right away: Harmony might not list the patch yet, and the JIT must not wait for a file
    private void LogLater(string state, MethodBase method)
    {
        ThreadPool.UnsafeQueueUserWorkItem(
            _ =>
            {
                try
                {
                    var line = $"[generic-patch] {state}: {Describe(method)}; by {Owners(method)}";
                    if (HasPatches(method) && _logged.TryAdd(line, true))
                    {
                        _log(line);
                    }
                }
                catch (Exception e)
                {
                    _log($"[generic-patch] {state}: {method.Name}; {e.Message}");
                }
            },
            null
        );
    }

    private static string Describe(MethodBase method)
    {
        var arguments = method.IsGenericMethod ? $" with <{string.Join(", ", method.GetGenericArguments().Select(a => a.FullDescription()))}>" : "";
        return method.FullDescription() + arguments;
    }

    // Harmony leaves a detour without any patches behind when the last one is removed
    private static bool HasPatches(MethodBase method)
    {
        var info = PatchManager.GetPatchInfo(method);
        return info == null || info.prefixes.Length + info.postfixes.Length + info.transpilers.Length + info.finalizers.Length + info.ilmanipulators.Length > 0;
    }

    private static string Owners(MethodBase method)
    {
        var info = HarmonyLib.Harmony.GetPatchInfo(method);
        if (info == null)
        {
            return "a MonoMod hook";
        }
        return string.Join(
            ", ",
            info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers)
                .Select(p => $"{p.owner} ({p.PatchMethod.DeclaringType?.Assembly.GetName().Name}: {p.PatchMethod.DeclaringType?.FullName}.{p.PatchMethod.Name})")
                .Distinct()
                .OrderBy(s => s, StringComparer.Ordinal)
        );
    }

    #endregion

    #region copies for type arguments without patches of their own

    private MethodInfo BuildShared(MethodBase method, IReadOnlyList<MethodBase> patchedMethods)
    {
        var infos = patchedMethods.Select(PatchManager.GetPatchInfo).Where(i => i != null).ToArray();
        if (infos.Length > 0)
        {
            try
            {
                var merged = new PatchInfo
                {
                    prefixes = Merge(infos, i => i.prefixes, method),
                    postfixes = Merge(infos, i => i.postfixes, method),
                    transpilers = Merge(infos, i => i.transpilers, method),
                    finalizers = Merge(infos, i => i.finalizers, method),
                    ilmanipulators = Merge(infos, i => i.ilmanipulators, method)
                };
                using var definition = new DynamicMethodDefinition(method);
                using var context = new ILContext(definition.Definition);
                context.Invoke(il => HarmonyManipulator.Manipulate(method, merged, il));
                return definition.Generate();
            }
            catch (Exception e)
            {
                _log($"[generic-patch] Patches of {Describe(patchedMethods[0])} do not fit {Describe(method)}, which runs without them: {e.GetBaseException().Message}");
            }
        }
        using var unpatched = new DynamicMethodDefinition(method);
        return unpatched.Generate();
    }

    // several type arguments patched by the same mod with the same patch count once
    private static Patch[] Merge(PatchInfo[] infos, Func<PatchInfo, Patch[]> select, MethodBase method)
    {
        return infos.SelectMany(i => select(i) ?? []).Where(p => Fits(p, method)).GroupBy(p => (p.owner, p.PatchMethod)).Select(g => g.First()).ToArray();
    }

    // `ref GameObject __result` must not receive a Shader variable. An __instance of another type argument is fine, it
    // always was: mods patch Foo<object> to reach every Foo.
    private static bool Fits(Patch patch, MethodBase method)
    {
        foreach (var parameter in patch.PatchMethod.GetParameters())
        {
            if (!parameter.ParameterType.IsByRef)
            {
                continue;
            }
            var actual = parameter.Name == "__result"
                ? (method as MethodInfo)?.ReturnType
                : method.GetParameters().FirstOrDefault(p => p.Name == parameter.Name)?.ParameterType;
            if (actual is { IsByRef: true })
            {
                actual = actual.GetElementType();
            }
            if (actual != null && !parameter.ParameterType.GetElementType()!.IsAssignableFrom(actual))
            {
                return false;
            }
        }
        return true;
    }

    #endregion

    // called by the dispatchers
    public static IntPtr ResolveByThis(int group, object instance) => Groups[group].Resolve(instance.GetType().TypeHandle.Value);

    public static IntPtr ResolveByContext(int group, IntPtr context) => Groups[group].Resolve(context);

    // one shared body and everything patched on it
    private sealed class Group
    {
        private readonly SharedGenericDetourFactory _factory;
        private readonly MethodBase _sample;
        private readonly IntPtr _dispatcher;
        private readonly List<object> _keepAlive = new(); // dynamic methods that a thread might still run
        private readonly List<Detour> _detours = new();
        private readonly Dictionary<IntPtr, SimpleNativeDetour> _redirects = new();
        private int _version; // guarded by _detours, like _functions when written
        private volatile Dictionary<IntPtr, IntPtr> _functions = new(); // by context; replaced, never changed
        private volatile Detour _newest; // still set after it is removed: a thread might be on its way here
        private volatile bool _active;

        [ThreadStatic]
        private static bool t_building;

        internal Group(SharedGenericDetourFactory factory, MethodBase sample)
        {
            _factory = factory;
            _sample = sample;
            int id;
            lock (Groups)
            {
                id = Groups.Count;
                Groups.Add(this);
            }

            var dispatcher = CreateDispatcher(id);
            _keepAlive.Add(dispatcher);
            _dispatcher = FunctionOf(dispatcher);
        }

        // Takes the arguments where the runtime passes them to the shared body, hidden ones included, and calls the copy
        // as an ordinary static method.
        private DynamicMethod CreateDispatcher(int id)
        {
            var triple = _factory._triple;
            var returnType = (_sample as MethodInfo)?.ReturnType ?? typeof(void);
            var order = triple.Abi.ArgumentOrder.ToArray();
            var hasContext = triple.Runtime.RequiresGenericContext(_sample);
            // ARM64 has a register of its own for the return buffer: not in the order, nothing to do
            var hasBuffer = order.Contains(SpecialArgumentKind.ReturnBuffer)
                && returnType != typeof(void)
                && returnType.IsValueType
                && triple.Abi.Classify(returnType, true) == TypeClassification.ByReference;

            var parameters = new List<Type>();
            var forwarded = new List<int>();
            var thisIndex = -1;
            var contextIndex = -1;
            var bufferIndex = -1;
            foreach (var kind in order)
            {
                switch (kind)
                {
                    case SpecialArgumentKind.ThisPointer when !_sample.IsStatic:
                        thisIndex = parameters.Count;
                        parameters.Add(_sample.DeclaringType!.IsValueType ? _sample.DeclaringType.MakeByRefType() : typeof(object));
                        break;
                    case SpecialArgumentKind.ReturnBuffer when hasBuffer:
                        bufferIndex = parameters.Count;
                        parameters.Add(returnType.MakeByRefType());
                        break;
                    case SpecialArgumentKind.GenericContext when hasContext:
                        contextIndex = parameters.Count;
                        parameters.Add(typeof(IntPtr));
                        break;
                    case SpecialArgumentKind.UserArguments:
                        foreach (var parameter in _sample.GetParameters())
                        {
                            forwarded.Add(parameters.Count);
                            parameters.Add(Erase(parameter.ParameterType));
                        }
                        break;
                }
            }
            if (thisIndex >= 0)
            {
                forwarded.Insert(0, thisIndex);
            }
            if (hasContext ? contextIndex < 0 : thisIndex < 0)
            {
                throw new NotSupportedException("nothing tells the type arguments apart");
            }

            var bufferReturn = triple.Abi.ReturnsReturnBuffer ? returnType.MakeByRefType() : typeof(void);
            var dispatcher = new DynamicMethod(
                $"SharedGenericDispatcher<{_sample.DeclaringType?.Name}.{_sample.Name}>",
                hasBuffer ? bufferReturn : Erase(returnType),
                parameters.ToArray(),
                typeof(SharedGenericDetourFactory).Module,
                true
            );
            var il = dispatcher.GetILGenerator();
            if (hasBuffer)
            {
                il.Emit(OpCodes.Ldarg, (short)bufferIndex);
            }
            foreach (var index in forwarded)
            {
                il.Emit(OpCodes.Ldarg, (short)index);
            }
            il.Emit(OpCodes.Ldc_I4, id);
            il.Emit(OpCodes.Ldarg, (short)(hasContext ? contextIndex : thisIndex));
            il.Emit(OpCodes.Call, typeof(SharedGenericDetourFactory).GetMethod(hasContext ? nameof(ResolveByContext) : nameof(ResolveByThis))!);
            il.EmitCalli(OpCodes.Calli, CallingConventions.Standard, Erase(returnType), forwarded.Select(i => parameters[i]).ToArray(), null);
            if (hasBuffer)
            {
                il.Emit(OpCodes.Stobj, returnType);
                if (triple.Abi.ReturnsReturnBuffer)
                {
                    il.Emit(OpCodes.Ldarg, (short)bufferIndex);
                }
            }
            il.Emit(OpCodes.Ret);
            return dispatcher;
        }

        // the sample's type argument must not tell the JIT anything about the others
        private static Type Erase(Type type) => type.IsValueType || type.IsByRef || type.IsPointer ? type : typeof(object);

        internal IntPtr FunctionOf(MethodBase method)
        {
            var target = _factory._triple.GetIdentifiable(method);
            _factory._triple.Compile(target);
            return _factory._triple.Runtime.GetMethodHandle(target).GetFunctionPointer();
        }

        internal IntPtr Resolve(IntPtr context) => _functions.TryGetValue(context, out var function) ? function : Build(context);

        // Runs where the game calls the method, so it has to return something to call.
        private IntPtr Build(IntPtr context)
        {
            // Harmony and MonoMod use generic code themselves, List<T>.Add for one. If that is patched, building a copy
            // gets here again: it has to use a copy that exists, even if made for another type argument.
            if (t_building)
            {
                return _newest.Function;
            }
            t_building = true;
            try
            {
                var method = MethodOf(context);
                while (true)
                {
                    int version;
                    Detour own;
                    MethodBase[] patched;
                    lock (_detours)
                    {
                        version = _version;
                        own = _detours.LastOrDefault(d => IsSameInstantiation(d.Source, method) && HasPatches(d.Source));
                        patched = _detours.Select(d => d.Source).Distinct().ToArray();
                    }

                    var target = own?.Target ?? _factory.BuildShared(method, patched);
                    var function = own?.Function ?? FunctionOf(target);
                    lock (_detours)
                    {
                        _keepAlive.Add(target);
                        if (version == _version)
                        {
                            _functions = new Dictionary<IntPtr, IntPtr>(_functions) { [context] = function };
                            return function;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                _factory._log($"[generic-patch] Could not build {Describe(_sample)} for another type argument, using the patched one as is: {e}");
                var function = _newest.Function;
                lock (_detours)
                {
                    _functions = new Dictionary<IntPtr, IntPtr>(_functions) { [context] = function };
                }
                return function;
            }
            finally
            {
                t_building = false;
            }
        }

        // context: the MethodDesc of a generic method, else the MethodTable of the object or of the declaring type
        private MethodBase MethodOf(IntPtr context)
        {
            if (_sample.IsGenericMethod)
            {
                var handle = RuntimeMethodHandle.FromIntPtr(context);
                return _sample.DeclaringType!.IsGenericType
                    ? MethodBase.GetMethodFromHandle(handle, DeclaringTypeOf(handle).TypeHandle)
                    : MethodBase.GetMethodFromHandle(handle);
            }

            var type = Type.GetTypeFromHandle(RuntimeTypeHandle.FromIntPtr(context));
            var definition = _sample.DeclaringType!.GetGenericTypeDefinition();
            while (type != null && !(type.IsGenericType && type.GetGenericTypeDefinition() == definition))
            {
                type = type.BaseType;
            }
            return MethodBase.GetMethodFromHandle(_sample.MethodHandle, type!.TypeHandle);
        }

        internal void Add(Detour detour)
        {
            lock (_detours)
            {
                _newest = detour;
                _detours.Add(detour);
                _keepAlive.Add(detour.Target);
                Invalidate();
                if (_active)
                {
                    return;
                }
                _active = true; // from here on a body compiled on another thread is redirected by OnMethodCompiled
            }
            _factory._triple.Compile(detour.Source);
            var body = _factory._triple.GetNativeMethodBody(detour.Source);
            // already redirected while it was compiled: the walk to the body ends in the dispatcher
            if (body != _dispatcher)
            {
                Redirect(body, body, -1);
            }
        }

        internal void Remove(Detour detour)
        {
            lock (_detours)
            {
                _detours.Remove(detour);
                Invalidate();
                if (_detours.Count > 0)
                {
                    return;
                }
                _active = false;
            }
            lock (_redirects)
            {
                foreach (var redirect in _redirects.Values)
                {
                    redirect.Dispose();
                }
                _redirects.Clear();
            }
        }

        private void Invalidate()
        {
            _version++;
            _functions = new Dictionary<IntPtr, IntPtr>();
        }

        internal void Redirect(IntPtr code, IntPtr codeRw, int size)
        {
            lock (_redirects)
            {
                if (_active && !_redirects.ContainsKey(code))
                {
                    _redirects[code] = _factory._triple.CreateSimpleDetour(code, _dispatcher, size, codeRw);
                }
            }
        }
    }

    private static readonly FieldInfo s_handleValue = AccessTools.Field(typeof(RuntimeMethodHandle), "m_value");
    private static readonly MethodInfo s_getDeclaringType = typeof(RuntimeMethodHandle)
        .GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
        .First(m => m.Name == "GetDeclaringType" && m.GetParameters()[0].ParameterType.Name == "IRuntimeMethodInfo");

    private static Type DeclaringTypeOf(RuntimeMethodHandle handle)
    {
        return (Type)s_getDeclaringType.Invoke(null, [s_handleValue.GetValue(handle)]);
    }

    private sealed class Detour : ICoreDetour
    {
        private readonly Group _group;

        internal Detour(Group group, MethodBase source, MethodBase target)
        {
            _group = group;
            Source = source;
            Target = target;
            Function = group.FunctionOf(target);
        }

        public MethodBase Source { get; }
        public MethodBase Target { get; }
        internal IntPtr Function { get; }
        public bool IsApplied { get; private set; }

        public void Apply()
        {
            if (IsApplied)
            {
                throw new InvalidOperationException("Detour is already applied");
            }
            try
            {
                _group.Add(this);
            }
            catch
            {
                _group.Remove(this);
                throw;
            }
            IsApplied = true;
        }

        public void Undo()
        {
            if (!IsApplied)
            {
                throw new InvalidOperationException("Detour is not applied");
            }
            _group.Remove(this);
            IsApplied = false;
        }

        public void Dispose()
        {
            if (IsApplied)
            {
                Undo();
            }
        }
    }
}
