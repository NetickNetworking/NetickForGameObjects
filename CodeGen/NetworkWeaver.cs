using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

namespace Netick.Unity.CodeGen
{
    internal sealed class NetworkWeaver
    {
        public const string  NetworkBehaviourFullName = "Netick.Unity.NetworkBehaviour";
        public const string  NetickBehaviourFullName  = "Netick.Unity.NetickBehaviour";
        public const string  NetworkObjectFullName    = "Netick.Unity.NetworkObject";
        public const string  NetworkedAttrFullName    = "Netick.Unity.Networked";
        public const string  CollectionAttrFullName   = "Netick.NetworkCollectionAttribute";
        public const string  RpcAttrFullName          = "Netick.Unity.Rpc";
        public const string  RpcTargetAttrFullName    = "Netick.Unity.RpcTarget";
        public const string  RpcContextFullName       = "Netick.Unity.RpcContext";
        public const string  OnChangedAttrFullName    = "Netick.Unity.OnChangedAttribute";
        public const string  OnChangedDataFullName    = "Netick.Unity.OnChangedData`1";
        public const string  SmoothAttrFullName       = "Netick.Unity.Smooth";
        public const string  IgnoreAttrFullName       = "Netick.Unity.IgnoreCodeGen";
        public const string  ExecutionOrderFullName   = "Netick.Unity.ExecutionOrder";
        public const string  ExecuteAfterFullName     = "Netick.Unity.ExecuteAfter";
        public const string  ExecuteBeforeFullName    = "Netick.Unity.ExecuteBefore";
        public const string  UnityOrderFullName       = "UnityEngine.DefaultExecutionOrder";
        public const string  InputInterfaceFullName   = "Netick.INetworkInput";
        public const string  CodeGenRegistryFullName  = "Netick.Unity.CodeGenRegistry";
        private const string ExecutionOrderField      = "__netickExecutionOrder";
        private const string WovenMarker              = "___NetickWoven";
        private const string OnChangedTableField      = "__netickOnChangedTable";
        private const string SmoothTableField         = "__netickSmoothTable";

        private readonly Action<string>                      _error;
        private MethodReference                              _getStateBasePtr;
        private MethodReference                              _getPrivBasePtr;
        private MethodReference                              _getSooBasePtr;
        private MethodReference                              _serializeFieldCtor;
        private MethodReference                              _encFloat, _decFloat;
        private readonly Dictionary<string, MethodReference> _compRead  = new Dictionary<string, MethodReference>();
        private readonly Dictionary<string, MethodReference> _compWrite = new Dictionary<string, MethodReference>();

        private MethodReference _getObjRef, _setObjRef, _getBehRef, _setBehRef, _resetRef, _getStr, _setStr;
        private MethodReference _writeObj, _writeBeh, _readObj, _readBeh;
        private TypeReference   _refCacheType, _objRefType;
        private TypeDefinition  _behRefDef;

        private TypeDefinition  _onChangedDataDef;
        private TypeReference   _onChangedEntryType;
        private MethodReference _onChangedEntryCtor, _onChangedInvokerCtor;

        private TypeReference           _smoothEntryType;
        private MethodReference         _smoothEntryCtor, _getRender, _useRenderValue;
        private Dictionary<string, int> _renderFloatOf = new Dictionary<string, int>();

        private MethodReference _beginRpc, _endRpc, _beginStaticRpc, _endStaticRpc;
        private MethodReference _writeBlit, _readBlit, _writeStr, _readStr, _writeArr, _readArr;
        private MethodReference _writeWord, _readWord, _writeUInt, _readUInt;
        private MethodReference _writeBool, _readBool, _readContext;
        private FieldReference  _rpcExecuting;
        private TypeReference   _rpcWriterType, _rpcReaderType, _rpcContextType, _sandboxType;

        private readonly List<(uint key, MethodDefinition run, MethodDefinition info)> _staticRpcs = new();
        private readonly bool                                                          _excludeSchema;
        private ulong                                                                  _assemblySchema;
        private bool                                                                   _hasAssemblySchema;

        // Per-assembly caches (avoid redundant Cecil resolves, hierarchy walks, and struct sizing).
        private readonly Dictionary<string, int>            _baseKind      = new(StringComparer.Ordinal);
        private readonly Dictionary<string, TypeDefinition> _resolvedTypes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int>            _sizeCache     = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int>            _alignCache    = new(StringComparer.Ordinal);

        // Current behaviour chain (built once per ProcessType call).
        private List<TypeDefinition>                                        _curChain;
        private TypeDefinition                                              _curTeleportHolder;
        private int                                                         _curTeleportWord = -1;
        private readonly int[]                                              _curBaseWords = new int[3];
        private List<(PropertyDefinition prop, int off, int size, int rel)> _curNetworked;

        private struct Comp { public bool On; public bool IsFloat; public int Q; public MethodReference Read, Write; }

        public NetworkWeaver(Action<string> error, bool excludeSchema = false)
        {
            _error         = error;
            _excludeSchema = excludeSchema;
        }

        public bool ProcessAssembly(AssemblyDefinition asm, Action onWillModify = null)
        {
            var module = asm.MainModule;
            if (module == null)
                return false;
            if (module.Types.Any(t => t.Name == WovenMarker))
                return true;

            // Find all work in a SINGLE pass over module types without touching method bodies or PDBs.
            // Most assemblies merely reference Netick.Unity (autoReferenced) and exit right here.
            var targets    = new List<TypeDefinition>();
            var arrays     = new List<TypeDefinition>();
            var behaviours = new List<TypeDefinition>();
            var inputs     = new List<TypeDefinition>();

            foreach (var t in module.GetTypes())
            {
                if (t.IsValueType)
                {
                    if (t.IsEnum)
                        continue;
                    if (t.HasProperties && HasAnyPropAttr(t, NetworkedAttrFullName))
                        arrays.Add(t);
                    if (IsInputStruct(t))
                        inputs.Add(t);
                    continue;
                }

                if (!t.IsClass)
                    continue;

                int kind = ClassifyBase(t.BaseType);
                if (kind == 0)
                    continue;

                if (t.FullName != NetworkBehaviourFullName)
                    behaviours.Add(t);

                if (kind == 2 && !HasAttr(t, IgnoreAttrFullName) && HasTargetMember(t))
                    targets.Add(t);
            }

            if (targets.Count == 0 && arrays.Count == 0 && behaviours.Count == 0 && inputs.Count == 0)
                return false;

            // Only now that we know this assembly will be woven, load its PDB symbols (if any).
            onWillModify?.Invoke();

            bool any = false;
            foreach (var b in behaviours)
            {
                any |= EmitCallbacks(b);
                any |= EmitExecutionOrder(b);
            }

            // Resolve runtime types by NAME via Cecil (NOT typeof) so this weaver depends on
            // nothing — that lets Unity build it first and weave Netick.Unity itself.
            if ((arrays.Count > 0 || targets.Count > 0) && !ResolveQuantization(module))
                return false;

            // Structs first: a behaviour is laid out by the size of what it holds.
            if (arrays.Count > 0)
            {
                foreach (var s in arrays)
                    any |= ProcessStruct(s);
                _sizeCache.Clear();
                _alignCache.Clear();
            }

            if (targets.Count == 0)
                return Finish(module, inputs, any);

            var nb = Resolve(module, NetworkBehaviourFullName);
            if (nb == null)
            {
                _error($"codegen ({module.Assembly.Name.Name}): could not resolve NetworkBehaviour.");
                return false;
            }

            _getStateBasePtr    = module.ImportReference(Method(nb, "get_StateBasePtr"));
            _getPrivBasePtr     = module.ImportReference(Method(nb, "get_InputOwnerOnlyBasePtr"));
            _getSooBasePtr      = module.ImportReference(Method(nb, "get_StateOwnerOnlyBasePtr"));
            _serializeFieldCtor = MakeSerializeFieldCtor(module); // constructed, not resolved (avoids forwarder issues)
            if (_serializeFieldCtor == null)
            {
                _error($"codegen ({module.Assembly.Name.Name}): no UnityEngine reference for [SerializeField].");
                return false;
            }

            var cache  = Resolve(module, "Netick.Unity.NetworkRefCache");
            var objRef = Resolve(module, "Netick.Unity.NetworkObjectRef");
            _behRefDef = Resolve(module, "Netick.Unity.NetworkBehaviourRef`1");
            if (cache == null || objRef == null || _behRefDef == null)
            {
                _error($"codegen ({module.Assembly.Name.Name}): could not resolve the reference runtime types.");
                return false;
            }

            _refCacheType = module.ImportReference(cache);
            _objRefType   = module.ImportReference(objRef);
            _getObjRef    = module.ImportReference(Method(nb, "GetObjectRef"));
            _setObjRef    = module.ImportReference(Method(nb, "SetObjectRef"));
            _getBehRef    = module.ImportReference(Method(nb, "GetBehaviourRef"));
            _setBehRef    = module.ImportReference(Method(nb, "SetBehaviourRef"));
            _resetRef     = module.ImportReference(nb.Methods.First(m => m.Name == "ResetReference" && m.Parameters.Count == 4));
            _getStr       = module.ImportReference(Method(nb, "GetString"));
            _setStr       = module.ImportReference(Method(nb, "SetString"));

            var rw  = Resolve(module, "Netick.Unity.RpcWriter");
            var rr  = Resolve(module, "Netick.Unity.RpcReader");
            var rcx = Resolve(module, "Netick.Unity.RpcExecution");
            var ctx = Resolve(module, RpcContextFullName);
            if (rw == null || rr == null || rcx == null || ctx == null)
            {
                _error($"codegen ({module.Assembly.Name.Name}): could not resolve RPC runtime types.");
                return false;
            }

            _rpcWriterType  = module.ImportReference(rw);
            _rpcReaderType  = module.ImportReference(rr);
            _rpcContextType = module.ImportReference(ctx);
            _beginRpc       = module.ImportReference(Method(nb, "BeginRpcCall"));
            _endRpc         = module.ImportReference(Method(nb, "EndRpcCall"));
            _beginStaticRpc = module.ImportReference(Method(nb, "BeginStaticRpcCall"));
            _endStaticRpc   = module.ImportReference(Method(nb, "EndStaticRpcCall"));
            _sandboxType    = module.ImportReference(Resolve(module, "Netick.Unity.NetworkSandbox"));
            _writeBlit      = module.ImportReference(Method(rw, "WriteBlittable"));
            _writeStr       = module.ImportReference(Method(rw, "WriteString"));
            _writeObj       = module.ImportReference(Method(rw, "WriteObject"));
            _writeBeh       = module.ImportReference(Method(rw, "WriteBehaviour"));
            _readObj        = module.ImportReference(Method(rr, "ReadObject"));
            _readBeh        = module.ImportReference(Method(rr, "ReadBehaviour"));
            _writeArr       = module.ImportReference(Method(rw, "WriteArray"));
            _writeWord      = module.ImportReference(Method(rw, "WriteWord"));
            _writeUInt      = module.ImportReference(Method(rw, "WriteUInt"));
            _writeBool      = module.ImportReference(Method(rw, "WriteBool"));
            _readBlit       = module.ImportReference(Method(rr, "ReadBlittable"));
            _readStr        = module.ImportReference(Method(rr, "ReadString"));
            _readArr        = module.ImportReference(Method(rr, "ReadArray"));
            _readWord       = module.ImportReference(Method(rr, "ReadWord"));
            _readUInt       = module.ImportReference(Method(rr, "ReadUInt"));
            _readBool       = module.ImportReference(Method(rr, "ReadBool"));
            _readContext    = module.ImportReference(Method(rr, "get_Context"));
            _rpcExecuting   = module.ImportReference(rcx.Fields.First(f => f.Name == "Executing"));

            // [OnChanged] refs. The data struct stays OPEN here — each property instantiates it
            // with its own type when its trampoline is emitted.
            var ocData  = Resolve(module, OnChangedDataFullName);
            var ocEntry = Resolve(module, "Netick.Unity.OnChangedEntry");
            var ocInv   = Resolve(module, "Netick.Unity.OnChangedInvoker");
            if (ocData == null || ocEntry == null || ocInv == null)
            {
                _error($"codegen ({module.Assembly.Name.Name}): could not resolve the [OnChanged] runtime types.");
                return false;
            }

            _onChangedDataDef     = ocData;
            _onChangedEntryType   = module.ImportReference(ocEntry);
            _onChangedEntryCtor   = module.ImportReference(ocEntry.Methods.First(m => m.IsConstructor));
            _onChangedInvokerCtor = module.ImportReference(ocInv.Methods.First(m => m.IsConstructor));

            var smEntry = Resolve(module, "Netick.Unity.SmoothEntry");
            if (smEntry == null)
            {
                _error($"codegen ({module.Assembly.Name.Name}): could not resolve the [Smooth] runtime types.");
                return false;
            }

            _smoothEntryType = module.ImportReference(smEntry);
            _smoothEntryCtor = module.ImportReference(smEntry.Methods.First(m => m.IsConstructor));
            _getRender       = module.ImportReference(Method(nb, "GetRender", "System.Int32"));
            _useRenderValue  = module.ImportReference(Method(nb, "get_UseRenderValue"));

            foreach (var t in targets)
                if (ProcessType(t))
                    any = true;

            return Finish(module, inputs, any);
        }

        private bool Finish(ModuleDefinition module, List<TypeDefinition> inputs, bool any)
        {
            if (!any && inputs.Count == 0)
                return false;
            foreach (var input in inputs)
            {
                var visited = new HashSet<string>();
                MixAssemblySchema(3UL, input.FullName, HashType(input, FnvBasis64, visited));
            }

            var marker = new TypeDefinition("", WovenMarker,
                TypeAttributes.Public | TypeAttributes.AutoClass | TypeAttributes.AnsiClass | TypeAttributes.BeforeFieldInit,
                module.ImportReference(typeof(object)));
            module.Types.Add(marker);
            bool emitSchema = _hasAssemblySchema && !IsExcludedFromSchema(module);
            if (inputs.Count > 0 || _staticRpcs.Count > 0 || emitSchema)
                EmitRegistration(module, marker, inputs, emitSchema);
            return true;
        }

        private bool IsExcludedFromSchema(ModuleDefinition module)
            => _excludeSchema
            || module.Assembly.Name.Name is "Assembly-CSharp-Editor" or "Assembly-CSharp-Editor-firstpass"
            || module.AssemblyReferences.Any(r => r.Name is "nunit.framework" or "UnityEngine.TestRunner" or "UnityEditor.TestRunner");

        // A value type implementing INetworkInput that typeof can name: not generic, nor inside a generic type.
        private static bool IsInputStruct(TypeDefinition t)
        {
            if (!t.IsValueType || t.IsEnum || !t.HasInterfaces)
                return false;
            bool hasInput = false;
            var  ifaces   = t.Interfaces;
            for (int i = 0; i < ifaces.Count; i++)
                if (ifaces[i].InterfaceType.FullName == InputInterfaceFullName)
                {
                    hasInput = true;
                    break;
                }

            if (!hasInput)
                return false;
            for (TypeDefinition c = t; c != null; c = c.DeclaringType)
                if (c.HasGenericParameters)
                    return false;
            return true;
        }

        // [RuntimeInitializeOnLoadMethod(SubsystemRegistration)] private static void Register(): hands this
        // assembly's input structs, static RPCs, and schema hash to CodeGenRegistry before the first scene loads.
        private void EmitRegistration(ModuleDefinition module, TypeDefinition marker, List<TypeDefinition> inputs, bool emitSchema)
        {
            TypeDefinition registry = Resolve(module, CodeGenRegistryFullName);
            TypeDefinition onLoad   = Resolve(module, "UnityEngine.RuntimeInitializeOnLoadMethodAttribute");
            TypeDefinition loadType = Resolve(module, "UnityEngine.RuntimeInitializeLoadType");
            if (registry == null)
            {
                string owner = inputs.Count > 0 ? inputs[0].FullName : module.Assembly.Name.Name;
                _error($"{owner}: an input struct or static [Rpc] belongs in an assembly that references Netick.Unity, which tells the host about it.");
                return;
            }

            if (onLoad == null || loadType == null)
            {
                _error($"codegen ({module.Assembly.Name.Name}): could not resolve UnityEngine.RuntimeInitializeOnLoadMethodAttribute.");
                return;
            }

            var register = new MethodDefinition("Register", MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig, module.TypeSystem.Void);
            var attr     = new CustomAttribute(module.ImportReference(onLoad.Methods.First(m => m.IsConstructor && m.Parameters.Count == 1)));
            attr.ConstructorArguments.Add(new CustomAttributeArgument(module.ImportReference(loadType), loadType.Fields.First(f => f.Name == "SubsystemRegistration").Constant));
            register.CustomAttributes.Add(attr);
            var il = register.Body.GetILProcessor();

            if (inputs.Count > 0)
            {
                MethodReference typeOf   = module.ImportReference(typeof(Type).GetMethod(nameof(Type.GetTypeFromHandle)));
                MethodReference addInput = module.ImportReference(Method(registry, "AddInput"));
                foreach (TypeDefinition t in inputs)
                {
                    il.Append(il.Create(OpCodes.Ldtoken, t));
                    il.Append(il.Create(OpCodes.Call, typeOf));
                    il.Append(il.Create(OpCodes.Call, addInput));
                }
            }

            if (_staticRpcs.Count > 0)
            {
                MethodDefinition add      = Method(registry, "AddStaticRpcs");
                MethodReference  dispatch = module.ImportReference(registry.NestedTypes.First(n => n.Name == "StaticRpcDispatch").Methods.First(m => m.IsConstructor));
                var              info     = new MethodReference(".ctor", module.TypeSystem.Void, module.ImportReference(add.Parameters[2].ParameterType)) { HasThis = true };
                info.Parameters.Add(new ParameterDefinition(module.TypeSystem.Object));
                info.Parameters.Add(new ParameterDefinition(module.TypeSystem.IntPtr));
                MethodReference addRef = module.ImportReference(add);
                foreach (var (key, run, infoOf) in _staticRpcs)
                {
                    il.Append(il.Create(OpCodes.Ldc_I4, unchecked((int)key)));
                    il.Append(il.Create(OpCodes.Ldnull));
                    il.Append(il.Create(OpCodes.Ldftn, run));
                    il.Append(il.Create(OpCodes.Newobj, dispatch));
                    il.Append(il.Create(OpCodes.Ldnull));
                    il.Append(il.Create(OpCodes.Ldftn, infoOf));
                    il.Append(il.Create(OpCodes.Newobj, info));
                    il.Append(il.Create(OpCodes.Call, addRef));
                }
            }

            if (emitSchema)
            {
                ulong           schema    = _assemblySchema == 0 ? 1UL : _assemblySchema;
                MethodReference addSchema = module.ImportReference(Method(registry, "AddSchema"));
                il.Append(il.Create(OpCodes.Ldstr, module.Assembly.Name.Name));
                il.Append(il.Create(OpCodes.Ldc_I8, unchecked((long)schema)));
                il.Append(il.Create(OpCodes.Call, addSchema));
            }

            il.Append(il.Create(OpCodes.Ret));
            marker.Methods.Add(register);
        }

        private bool ProcessType(TypeDefinition t)
        {
            if (t.HasGenericParameters)
            {
                _error($"{t.FullName}: a generic NetworkBehaviour cannot declare [Networked], [Rpc], [OnChanged] or [Smooth] members.");
                return false;
            }

            // Build the inheritance chain, networked layout, base slice offsets, and teleport holder ONCE.
            BuildTypeChain(t);

            // The [Smooth] layout is computed FIRST because ProcessNetworked needs it: a smoothed
            // property's getter branches to its render slot during NetworkRender, so it has to know
            // that slot's offset while it is emitting the getter.
            _renderFloatOf = SmoothLayout();

            bool did = ProcessNetworked(t);
            did |= ProcessOnChanged(t);   // NOT inside ProcessNetworked: a type may declare no
            did |= ProcessSmooth(t);      // state of its own and only observe (or extend) a base's
            did |= ProcessRpcs(t);

            if (did)
            {
                ulong schema = ComputeBehaviourSchema();
                OverrideSchemaHash(t, schema);
                MixAssemblySchema(1UL, t.FullName, schema);
            }

            return did;
        }

        private bool ProcessNetworked(TypeDefinition t)
        {
            if (!t.HasProperties)
                return false;
            var props = new List<PropertyDefinition>();
            foreach (var p in t.Properties)
                if (HasAttr(p, NetworkedAttrFullName))
                    props.Add(p);
            if (props.Count == 0)
                return false;

            // Base offsets are summed from [Networked] declarations, so a base laid out by hand would overlap.
            for (int i = 0; i < _curChain.Count - 1; i++)
            {
                var b = _curChain[i];
                if (b.HasMethods && b.Methods.Any(m => m.Name is "get_StateSizeBytes" or "get_InputOwnerOnlySizeBytes" or "get_StateOwnerOnlySizeBytes")
                    && !(b.HasProperties && HasAnyPropAttr(b, NetworkedAttrFullName)))
                {
                    _error($"{t.FullName}: {b.Name} lays out its state by hand, so a class derived from it cannot declare [Networked] properties.");
                    return false;
                }
            }

            // [Networked] words declared in base classes come first, in each slice.
            var offs   = new[] { _curBaseWords[0], _curBaseWords[1], _curBaseWords[2] };
            var woven  = new List<(PropertyDefinition prop, FieldDefinition backing, int offset, int rel)>();
            var arrays = new List<(PropertyDefinition prop, FieldDefinition starting, int offset, int rel)>();
            foreach (var p in props)
            {
                if ((p.GetMethod != null && p.GetMethod.IsStatic) || (p.SetMethod != null && p.SetMethod.IsStatic))
                {
                    _error($"{p.FullName}: [Networked] properties cannot be static.");
                    continue;
                }

                int rel = RelevancyOf(p);
                if (rel != DeclaredRelevancy(p))
                {
                    _error($"{p.FullName}: [Networked] relevancy is Everyone, InputOwner or StateOwner.");
                    continue;
                }

                if (CollectionLayout(p.PropertyType) != null)
                {
                    bool unfitArg = false;
                    foreach (var argument in ((GenericInstanceType)p.PropertyType).GenericArguments)
                        if (Unfit(argument) is string held)
                        {
                            _error($"{p.FullName}: a collection holds plain values only; {held}.");
                            unfitArg = true;
                        }

                    if (unfitArg)
                        continue;
                    var starting = EmitCollectionGetter(t, p, offs[rel], rel);
                    if (starting != null)
                        arrays.Add((p, starting, offs[rel], rel));
                    offs[rel] += PropertyWords(p);
                    continue;
                }

                if (IsSpan(p.PropertyType, out _))
                {
                    _error($"{p.FullName}: a Span<T> array belongs in a struct; on a behaviour declare a NetworkArray<T>.");
                    continue;
                }

                if (p.GetMethod == null || p.SetMethod == null)
                {
                    _error($"{p.FullName}: [Networked] requires an auto-property with both get and set.");
                    continue;
                }

                int    reference = RefKind(p.PropertyType);
                string unfit     = reference != 0 || IsString(p.PropertyType) ? null : Unfit(p.PropertyType);
                if (unfit != null)
                {
                    _error($"{p.FullName}: [Networked] state holds plain values only; {unfit}.");
                    continue;
                }

                var backing = t.Fields.FirstOrDefault(f => f.Name == $"<{p.Name}>k__BackingField");
                if (backing == null)
                {
                    _error($"{p.FullName}: [Networked] must be an auto-property ({{ get; set; }}).");
                    continue;
                }

                if (!backing.CustomAttributes.Any(a => a.AttributeType.FullName == "UnityEngine.SerializeField"))
                    backing.CustomAttributes.Add(new CustomAttribute(_serializeFieldCtor));

                int size = PropertyWords(p);
                var comp = ResolveComp(p);
                if (reference != 0)
                    EmitReference(t, p, backing, offs[rel], rel, reference);
                else if (IsString(p.PropertyType))
                {
                    if (Array.IndexOf(StringCapacities, StringCapacity(p)) < 0)
                    {
                        _error($"{p.FullName}: a string's capacity is 8, 16, 32, 64, 128 or 256 characters, as a NetworkString's; 32 if none is given.");
                        continue;
                    }

                    EmitString(t, p, backing, offs[rel], rel);
                }
                else
                {
                    EmitGetter(p, backing, offs[rel], comp, rel);
                    EmitSetter(p, backing, offs[rel], size, comp, rel);
                }

                woven.Add((p, backing, offs[rel], rel));
                offs[rel] += size;
            }

            // If this type HOLDS the chain's teleport word, it sits right here — after its own
            // [Networked] words — and counts toward its state size. Derived types pick it up through
            // BaseChainWords, so both sides agree without either knowing about the other.
            if (_curTeleportHolder != null && _curTeleportHolder.FullName == t.FullName)
                offs[0]++;

            OverrideStateSize(t, "get_StateSizeBytes", offs[0]);
            if (offs[1] > 0)
                OverrideStateSize(t, "get_InputOwnerOnlySizeBytes", offs[1]);
            if (offs[2] > 0)
                OverrideStateSize(t, "get_StateOwnerOnlySizeBytes", offs[2]);
            GenerateReset(t, woven);
            if (arrays.Count > 0)
                GenerateResetArrays(t, arrays);
            return true;
        }

        // Which slice a [Networked] property lives in, as Netick.Unity.Relevancy: 0 Everyone, 1 InputOwner, 2 StateOwner.
        private static int RelevancyOf(PropertyDefinition p)
        {
            int r = DeclaredRelevancy(p);
            return r >= 0 && r <= 2 ? r : 0;
        }

        private static int DeclaredRelevancy(PropertyDefinition p)
        {
            var a = p.CustomAttributes.First(x => x.AttributeType.FullName == NetworkedAttrFullName);
            return a.ConstructorArguments.Count > 1 ? Convert.ToInt32(a.ConstructorArguments[1].Value) : 0;
        }

        private bool ProcessOnChanged(TypeDefinition t)
        {
            var handlers = ChainOnChanged();
            if (handlers.Count == 0)
                return false;

            var networked = _curNetworked;
            var claimed   = new Dictionary<string, MethodDefinition>();
            var entries   = new List<(int off, int size, int source, MethodDefinition tramp, int rel)>();

            foreach (var (m, propName, src) in handlers)
            {
                if (string.IsNullOrEmpty(propName))
                {
                    _error($"{m.FullName}: [OnChanged] needs the property name, e.g. [OnChanged(nameof(Health))].");
                    continue;
                }
                // ONE handler per property: the change detector remembers one value per property
                // and updates it the moment a handler fires, so a second handler would compare
                // against the updated value and silently never run. Fail loudly instead.
                if (claimed.TryGetValue(propName, out var first))
                {
                    _error($"{m.FullName}: [OnChanged(nameof({propName}))] duplicates " +
                           $"{first.DeclaringType.Name}.{first.Name} — a property may have only ONE handler " +
                           $"(a second would never fire, since change detection remembers one value per " +
                           $"property). Merge them, or have one call the other.");
                    continue;
                }

                int i = networked.FindIndex(e => e.prop.Name == propName);
                if (i < 0)
                {
                    _error($"{m.FullName}: [OnChanged] names '{propName}', which is not a [Networked] " +
                           $"property on {t.Name} or its base classes.");
                    continue;
                }

                var (p, off, size, rel) = networked[i];
                if (!ValidateOnChangedHandler(t, m, p))
                    continue;

                claimed[propName] = m;
                var comp  = ResolveComp(p);
                var tramp = CollectionLayout(p.PropertyType) != null ? EmitCollectionOnChangedTrampoline(t, p, m)
                                                                     : EmitOnChangedTrampoline(t, p, m, comp.On ? comp.Q : 0);
                entries.Add((off, size, src, tramp, rel));
            }

            if (entries.Count == 0)
                return false;

            // state order, shared slice first — deterministic output
            entries.Sort((a, b) => a.rel != b.rel ? a.rel.CompareTo(b.rel) : a.off.CompareTo(b.off));
            EmitOnChangedTable(t, entries);
            return true;
        }

        private bool ValidateOnChangedHandler(TypeDefinition t, MethodDefinition m, PropertyDefinition p)
        {
            if (m.IsStatic || m.HasGenericParameters || m.Parameters.Count != 1 || m.ReturnType.FullName != "System.Void")
            {
                _error($"{m.FullName}: an [OnChanged] handler must be a non-generic instance method returning void " +
                       $"and taking exactly one OnChangedData<{p.PropertyType.Name}>.");
                return false;
            }

            var pt    = m.Parameters[0].ParameterType as GenericInstanceType;
            var state = StateType(t.Module, p);
            if (pt == null || pt.ElementType.FullName != OnChangedDataFullName
                || pt.GenericArguments[0].FullName != state.FullName)
            {
                string expected = IsString(p.PropertyType) ? $"OnChangedData<NetworkString{StringCapacity(p)}> (the string's layout)"
                                : RefKind(p.PropertyType) == 0 ? $"OnChangedData<{p.PropertyType.Name}> (the property's type)"
                                : RefKind(p.PropertyType) == 1 ? "OnChangedData<NetworkObjectRef> (the reference the property holds)"
                                : $"OnChangedData<NetworkBehaviourRef<{p.PropertyType.Name}>> (the reference the property holds)";
                _error($"{m.FullName}: [OnChanged] handler for '{p.Name}' takes " +
                       $"{m.Parameters[0].ParameterType.Name}, but must take {expected}.");
                return false;
            }

            // The dispatch generated on a derived type calls a base's handler, so a private one in this assembly becomes
            // protected. One in another assembly was woven there and cannot be changed here.
            if (m.DeclaringType != t && m.IsPrivate)
            {
                if (m.Module != t.Module)
                {
                    _error($"{m.FullName}: [OnChanged] handler is private on base type {m.DeclaringType.Name}, in another assembly; " +
                           $"make it protected so the dispatch generated on {t.Name} can reach it.");
                    return false;
                }

                m.IsFamily = true;
            }

            return true;
        }

        private void EmitOnChangedTable(TypeDefinition t, List<(int off, int size, int source, MethodDefinition tramp, int rel)> entries)
        {
            var field = new FieldDefinition(OnChangedTableField,
                FieldAttributes.Private | FieldAttributes.Static, new ArrayType(_onChangedEntryType));
            t.Fields.Add(field);

            // fill it in .cctor, PREPENDED so any pre-existing static init still runs after
            var body  = new List<Instruction>();
            var cctor = GetOrCreateCctor(t);
            var cil   = cctor.Body.GetILProcessor();
            body.Add(cil.Create(OpCodes.Ldc_I4, entries.Count));
            body.Add(cil.Create(OpCodes.Newarr, _onChangedEntryType));
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                body.Add(cil.Create(OpCodes.Dup));
                body.Add(cil.Create(OpCodes.Ldc_I4, i));
                body.Add(cil.Create(OpCodes.Ldc_I4, e.off));
                body.Add(cil.Create(OpCodes.Ldc_I4, e.size));
                body.Add(cil.Create(OpCodes.Ldc_I4, e.source));
                body.Add(cil.Create(OpCodes.Ldnull));
                body.Add(cil.Create(OpCodes.Ldftn, e.tramp));
                body.Add(cil.Create(OpCodes.Newobj, _onChangedInvokerCtor));
                body.Add(cil.Create(OpCodes.Ldc_I4, e.rel));
                body.Add(cil.Create(OpCodes.Newobj, _onChangedEntryCtor));
                body.Add(cil.Create(OpCodes.Stelem_Any, _onChangedEntryType));
            }

            body.Add(cil.Create(OpCodes.Stsfld, field));
            var first = cctor.Body.Instructions[0];
            foreach (var ins in body)
                cil.InsertBefore(first, ins);

            var existing = t.Methods.FirstOrDefault(x => x.Name == "get_OnChangedTable");
            if (existing != null)
                t.Methods.Remove(existing);
            var getter = new MethodDefinition("get_OnChangedTable",
                MethodAttributes.Public | MethodAttributes.ReuseSlot | MethodAttributes.HideBySig |
                MethodAttributes.Virtual | MethodAttributes.SpecialName,
                new ArrayType(_onChangedEntryType));
            var gil    = getter.Body.GetILProcessor();
            gil.Append(gil.Create(OpCodes.Ldsfld, field));
            gil.Append(gil.Create(OpCodes.Ret));
            t.Methods.Add(getter);
        }

        // every [OnChanged] method in the chain, DERIVED first (so a duplicate is reported against
        // the most-derived declaration). An `override` of a virtual handler carries no attribute of
        // its own, so it is not a duplicate — the trampoline's callvirt lands on it anyway.
        private List<(MethodDefinition m, string prop, int src)> ChainOnChanged()
        {
            var list = new List<(MethodDefinition, string, int)>();
            for (int i = _curChain.Count - 1; i >= 0; i--)
            {
                var ty = _curChain[i];
                if (!ty.HasMethods)
                    continue;
                foreach (var m in ty.Methods)
                {
                    var a = FindAttr(m, OnChangedAttrFullName);
                    if (a == null)
                        continue;
                    string prop = a.ConstructorArguments.Count > 0 ? a.ConstructorArguments[0].Value as string : null;
                    int    src  = a.ConstructorArguments.Count > 1 ? Convert.ToInt32(a.ConstructorArguments[1].Value) : 0;
                    list.Add((m, prop, src));
                }
            }

            return list;
        }

        private MethodDefinition EmitOnChangedTrampoline(TypeDefinition t, PropertyDefinition p, MethodDefinition handler, int q)
        {
            var module = t.Module;
            var nbRef  = module.ImportReference(Resolve(module, NetworkBehaviourFullName));
            var intPtr = new PointerType(module.TypeSystem.Int32);

            var name = $"__netickOnChanged_{p.Name}";
            var old  = t.Methods.FirstOrDefault(m => m.Name == name);
            if (old != null)
                t.Methods.Remove(old);

            var m2 = new MethodDefinition(name,
                MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig,
                module.TypeSystem.Void);
            m2.Parameters.Add(new ParameterDefinition("b", ParameterAttributes.None, nbRef));
            m2.Parameters.Add(new ParameterDefinition("prev", ParameterAttributes.None, intPtr));
            m2.Parameters.Add(new ParameterDefinition("cur", ParameterAttributes.None, intPtr));
            m2.Parameters.Add(new ParameterDefinition("catchingUp", ParameterAttributes.None, module.TypeSystem.Boolean));

            var data = new GenericInstanceType(module.ImportReference(_onChangedDataDef));
            data.GenericArguments.Add(StateType(module, p));
            var dataCtor = new MethodReference(".ctor", module.TypeSystem.Void, data) { HasThis = true };
            dataCtor.Parameters.Add(new ParameterDefinition(intPtr));
            dataCtor.Parameters.Add(new ParameterDefinition(intPtr));
            dataCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
            dataCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));

            var il = m2.Body.GetILProcessor();
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Castclass, t));
            il.Append(il.Create(OpCodes.Ldarg_1));
            il.Append(il.Create(OpCodes.Ldarg_2));
            il.Append(il.Create(OpCodes.Ldc_I4, q));
            il.Append(il.Create(OpCodes.Ldarg_3));
            il.Append(il.Create(OpCodes.Newobj, module.ImportReference(dataCtor)));
            il.Append(il.Create(OpCodes.Callvirt, module.ImportReference(handler)));
            il.Append(il.Create(OpCodes.Ret));
            t.Methods.Add(m2);
            return m2;
        }

        // [Smooth] emits a base-chain table. Render offsets follow the same base-first order as state;
        // own-property accessors and getter branches share that layout calculation.
        private Dictionary<string, int> SmoothLayout()
        {
            var map         = new Dictionary<string, int>();
            int renderFloat = 0;
            foreach (var (p, _, size, _) in _curNetworked)
            {
                if (!HasAttr(p, SmoothAttrFullName))
                    continue;
                // Angle changes arithmetic, not width. Promote here too if Angle ever differs from
                // Float width.
                int kind = KindOf(p.PropertyType);
                if (kind < 0 || size != KindWords(kind))
                    continue;
                map[p.FullName] = renderFloat;
                renderFloat     += KindWords(kind);
            }

            return map;
        }

        private bool ProcessSmooth(TypeDefinition t)
        {
            var  entries = new List<(int off, int render, int kind, int src, int q, bool corr, float decay, float tp, string name, int rel, bool own)>();
            bool any     = false;

            foreach (var (p, off, size, rel) in _curNetworked)
            {
                var a = FindAttr(p, SmoothAttrFullName);
                if (a == null)
                    continue;
                any = true;

                int kind = KindOf(p.PropertyType);
                if (kind < 0)
                {
                    _error($"{p.FullName}: [Smooth] needs a float, double, Vector2/3/4, Color, Quaternion, Angle, " +
                           $"a whole number of up to four bytes, an enum of one, bool or NetworkBool — it cannot interpolate {p.PropertyType.Name}.");
                    continue;
                }
                // angle: true promotes Float to the Angle kind (same one word, short-way-round lerp).
                // Refused on anything wider, because "which of these components is the angle" has no
                // answer — a yaw/pitch pair is two [Smooth(angle: true)] floats, not one Vector2.
                if (a.ConstructorArguments.Count > 4 && Convert.ToBoolean(a.ConstructorArguments[4].Value))
                {
                    if (kind != 0 && kind != 5)
                    {
                        _error($"{p.FullName}: [Smooth(angle: true)] needs a float — " +
                               $"a {p.PropertyType.Name} is not one angle.");
                        continue;
                    }

                    kind = 5;
                }

                int words = KindWords(kind);
                // The property's state size must match the kind, or a draw would read past it.
                // Only reachable if [Networked]'s sizing and this mapping ever disagree.
                if (size != words)
                {
                    _error($"{p.FullName}: [Smooth] expects {words} state word(s) for " +
                           $"{p.PropertyType.Name} but [Networked] sized it at {size}.");
                    continue;
                }

                bool  corr  = kind != 6 && (a.ConstructorArguments.Count == 0 || Convert.ToBoolean(a.ConstructorArguments[0].Value));
                int   src   = a.ConstructorArguments.Count > 1 ? Convert.ToInt32(a.ConstructorArguments[1].Value) : 0;
                float decay = a.ConstructorArguments.Count > 2 ? Convert.ToSingle(a.ConstructorArguments[2].Value) : 0f;
                float tp    = a.ConstructorArguments.Count > 3 ? Convert.ToSingle(a.ConstructorArguments[3].Value) : 0f;
                bool  own   = a.ConstructorArguments.Count <= 5 || Convert.ToBoolean(a.ConstructorArguments[5].Value);

                var comp = ResolveComp(p);
                int q    = comp.On ? comp.Q : 0;
                int rf   = _renderFloatOf[p.FullName];

                // The NAME is what a caller can actually hold onto — see SmoothEntry.Name. Offsets are
                // ours and shift when a base gains a property; the name does not.
                entries.Add((off, rf, kind, src, q, corr, decay, tp, p.Name, rel, own));
            }

            foreach (var p in t.Properties)
                if (p.CustomAttributes.Any(x => x.AttributeType.FullName == SmoothAttrFullName)
                    && !p.CustomAttributes.Any(x => x.AttributeType.FullName == NetworkedAttrFullName))
                    _error($"{p.FullName}: [Smooth] without [Networked] — there is no replicated state " +
                           $"to interpolate. Add [Networked], or drop [Smooth].");

            if (entries.Count == 0)
                return any;
            EmitSmoothTable(t, entries);
            return true;
        }

        // -1 = not interpolatable. Color shares Vector4's layout and arithmetic. Angle (5) is the Angle
        // type, or a float that [Smooth(angle: true)] promotes.
        private static int KindOf(TypeReference t)
        {
            switch (t.FullName)
            {
                case "System.Single":
                    return 0;
                case "UnityEngine.Vector2":
                    return 1;
                case "UnityEngine.Vector3":
                    return 2;
                case "UnityEngine.Vector4":
                    return 3;
                case "UnityEngine.Color":
                    return 3;
                case "UnityEngine.Quaternion":
                    return 4;
                case "Netick.Unity.Angle":
                    return 5;
                case "System.Int32":
                case "System.UInt32":
                case "System.Int16":
                case "System.UInt16":
                case "System.Byte":
                case "System.SByte":
                case "System.Boolean":
                case "Netick.NetworkBool":
                    return 6;
                case "System.Double":
                    return 7;
                default:
                    return IsWordEnum(t) ? 6 : -1;
            }
        }

        private static bool IsWordEnum(TypeReference t)
        {
            var td    = t.Resolve();
            var value = td is { IsEnum: true } ? td.Fields.FirstOrDefault(f => !f.IsStatic) : null;
            return value != null && value.FieldType.FullName is not ("System.Int64" or "System.UInt64");
        }

        private static int KindWords(int kind) => kind == 0 || kind == 5 || kind == 6 ? 1 : kind == 1 || kind == 7 ? 2 : kind == 2 ? 3 : 4;

        private void EmitSmoothTable(
            TypeDefinition t,
            List<(int off, int render, int kind, int src, int q, bool corr, float decay, float tp, string name, int rel, bool own)> entries)
        {
            var field = new FieldDefinition(SmoothTableField,
                FieldAttributes.Private | FieldAttributes.Static, new ArrayType(_smoothEntryType));
            t.Fields.Add(field);

            // fill it in .cctor, PREPENDED so any pre-existing static init still runs after
            var body  = new List<Instruction>();
            var cctor = GetOrCreateCctor(t);
            var cil   = cctor.Body.GetILProcessor();
            body.Add(cil.Create(OpCodes.Ldc_I4, entries.Count));
            body.Add(cil.Create(OpCodes.Newarr, _smoothEntryType));
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                body.Add(cil.Create(OpCodes.Dup));
                body.Add(cil.Create(OpCodes.Ldc_I4, i));
                body.Add(cil.Create(OpCodes.Ldc_I4, e.off));
                body.Add(cil.Create(OpCodes.Ldc_I4, e.render));
                body.Add(cil.Create(OpCodes.Ldc_I4, e.kind));
                body.Add(cil.Create(OpCodes.Ldc_I4, e.src));
                body.Add(cil.Create(OpCodes.Ldc_I4, e.q));
                body.Add(cil.Create(e.corr ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0));
                body.Add(cil.Create(OpCodes.Ldc_R4, e.decay));
                body.Add(cil.Create(OpCodes.Ldc_R4, e.tp));
                body.Add(cil.Create(OpCodes.Ldstr, e.name));
                body.Add(cil.Create(OpCodes.Ldc_I4, e.rel));
                body.Add(cil.Create(OpCodes.Ldc_I4_0));
                body.Add(cil.Create(e.own ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0));
                body.Add(cil.Create(OpCodes.Newobj, _smoothEntryCtor));
                body.Add(cil.Create(OpCodes.Stelem_Any, _smoothEntryType));
            }

            body.Add(cil.Create(OpCodes.Stsfld, field));
            var first = cctor.Body.Instructions[0];
            foreach (var ins in body)
                cil.InsertBefore(first, ins);

            var existing = t.Methods.FirstOrDefault(x => x.Name == "get_SmoothTable");
            if (existing != null)
                t.Methods.Remove(existing);
            var getter = new MethodDefinition("get_SmoothTable",
                MethodAttributes.Public | MethodAttributes.ReuseSlot | MethodAttributes.HideBySig |
                MethodAttributes.Virtual | MethodAttributes.SpecialName,
                new ArrayType(_smoothEntryType));
            var gil    = getter.Body.GetILProcessor();
            gil.Append(gil.Create(OpCodes.Ldsfld, field));
            gil.Append(gil.Create(OpCodes.Ret));
            t.Methods.Add(getter);

            OverrideConstInt(t, "get_TeleportWord", _curTeleportWord);
        }

        private static void OverrideConstInt(TypeDefinition t, string name, int value)
        {
            var existing = t.Methods.FirstOrDefault(x => x.Name == name);
            if (existing != null)
                t.Methods.Remove(existing);
            var m  = new MethodDefinition(name,
                MethodAttributes.Public | MethodAttributes.ReuseSlot | MethodAttributes.HideBySig |
                MethodAttributes.Virtual | MethodAttributes.SpecialName,
                t.Module.TypeSystem.Int32);
            var il = m.Body.GetILProcessor();
            il.Append(il.Create(OpCodes.Ldc_I4, value));
            il.Append(il.Create(OpCodes.Ret));
            t.Methods.Add(m);
        }

        private static MethodDefinition GetOrCreateCctor(TypeDefinition t)
        {
            var cctor = t.Methods.FirstOrDefault(m => m.IsConstructor && m.IsStatic);
            if (cctor != null)
                return cctor;
            cctor = new MethodDefinition(".cctor",
                MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig |
                MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                t.Module.TypeSystem.Void);
            var il = cctor.Body.GetILProcessor();
            il.Append(il.Create(OpCodes.Ret));
            t.Methods.Add(cctor);
            return cctor;
        }

        // Every [Networked] property in the chain as (property, localWord, words, relevancy), BASE
        // FIRST — the same order ProcessNetworked assigns offsets in, one counter per slice.
        // Also computes the chain list, base slice word counts, teleport holder, and teleport word offset in one walk.
        private void BuildTypeChain(TypeDefinition t)
        {
            var chain = new List<TypeDefinition>();
            for (var b = t; b != null && b.FullName != NetworkBehaviourFullName; b = b.BaseType?.Resolve())
                chain.Add(b);
            chain.Reverse();

            TypeDefinition holder = null;
            for (int i = 0; i < chain.Count; i++)
                if (chain[i].HasProperties && HasAnyPropAttr(chain[i], SmoothAttrFullName))
                {
                    holder = chain[i];
                    break;
                }

            var list         = new List<(PropertyDefinition, int, int, int)>();
            var offs         = new int[3];
            int teleportWord = -1;
            int last         = chain.Count - 1;
            for (int i = 0; i < chain.Count; i++)
            {
                var ty = chain[i];
                if (i == last)
                {
                    _curBaseWords[0] = offs[0];
                    _curBaseWords[1] = offs[1];
                    _curBaseWords[2] = offs[2];
                }

                if (ty.HasProperties)
                {
                    foreach (var p in ty.Properties)
                        if (HasAttr(p, NetworkedAttrFullName))
                        {
                            int size = PropertyWords(p);
                            int rel  = RelevancyOf(p);
                            list.Add((p, offs[rel], size, rel));
                            offs[rel] += size;
                        }
                }

                // Skip the hidden teleport word, or every property declared BELOW its holder would
                // report an offset one short of where ProcessNetworked actually put it.
                if (holder != null && ty.FullName == holder.FullName)
                {
                    teleportWord = offs[0];
                    offs[0]++;
                }
            }

            _curChain          = chain;
            _curTeleportHolder = holder;
            _curTeleportWord   = teleportWord;
            _curNetworked      = list;
        }

        // InternalReset: base.InternalReset(); then flush each own backing field through its
        // setter (which writes state + dirties, since this runs on the spawned state owner).
        private void GenerateReset(TypeDefinition t, List<(PropertyDefinition prop, FieldDefinition backing, int offset, int rel)> woven)
        {
            var existing = t.Methods.FirstOrDefault(x => x.Name == "InternalReset" && x.Parameters.Count == 0);
            if (existing != null)
                t.Methods.Remove(existing);

            var m  = new MethodDefinition("InternalReset",
                MethodAttributes.Public | MethodAttributes.ReuseSlot | MethodAttributes.HideBySig | MethodAttributes.Virtual,
                t.Module.TypeSystem.Void);
            var il = m.Body.GetILProcessor();

            var baseRef = new MethodReference("InternalReset", t.Module.TypeSystem.Void, t.BaseType) { HasThis = true };
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Call, t.Module.ImportReference(baseRef)));

            foreach (var (p, backing, offset, rel) in woven)
            {
                int refKind = RefKind(p.PropertyType);
                if (refKind != 0)
                {
                    il.Append(il.Create(OpCodes.Ldarg_0));
                    il.Append(il.Create(OpCodes.Ldc_I4, offset * 4));
                    il.Append(il.Create(OpCodes.Ldc_I4, rel));
                    il.Append(il.Create(OpCodes.Ldarg_0));
                    il.Append(il.Create(OpCodes.Ldfld, backing));
                    il.Append(il.Create(refKind == 2 ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0));
                    il.Append(il.Create(OpCodes.Call, _resetRef));
                    continue;
                }

                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldfld, backing));
                il.Append(il.Create(OpCodes.Callvirt, p.SetMethod));
            }

            il.Append(il.Create(OpCodes.Ret));
            t.Methods.Add(m);
        }

        private void GenerateResetArrays(TypeDefinition t, List<(PropertyDefinition prop, FieldDefinition starting, int offset, int rel)> arrays)
        {
            const string name   = "InternalResetArrays";
            var          module = t.Module;
            var          intPtr = new PointerType(module.TypeSystem.Int32);
            var          m      = new MethodDefinition(name,
                MethodAttributes.Public | MethodAttributes.ReuseSlot | MethodAttributes.HideBySig | MethodAttributes.Virtual,
                module.TypeSystem.Void);
            m.Parameters.Add(new ParameterDefinition("shared", ParameterAttributes.None, intPtr));
            m.Parameters.Add(new ParameterDefinition("inputOwnerOnly", ParameterAttributes.None, intPtr));
            m.Parameters.Add(new ParameterDefinition("stateOwnerOnly", ParameterAttributes.None, intPtr));

            var il      = m.Body.GetILProcessor();
            var baseRef = new MethodReference(name, module.TypeSystem.Void, t.BaseType) { HasThis = true };
            baseRef.Parameters.Add(new ParameterDefinition(intPtr));
            baseRef.Parameters.Add(new ParameterDefinition(intPtr));
            baseRef.Parameters.Add(new ParameterDefinition(intPtr));
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldarg_1));
            il.Append(il.Create(OpCodes.Ldarg_2));
            il.Append(il.Create(OpCodes.Ldarg_3));
            il.Append(il.Create(OpCodes.Call, module.ImportReference(baseRef)));

            var reset = Resolve(module, NetworkBehaviourFullName).Methods.First(x => x.Name == "ResetArray");
            foreach (var (p, starting, offset, rel) in arrays)
            {
                CollectionQuantization(p, out int q, out int format0, out _);
                var call = new GenericInstanceMethod(module.ImportReference(reset));
                call.GenericArguments.Add(module.ImportReference(((GenericInstanceType)p.PropertyType).GenericArguments[0]));
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(rel == 2 ? OpCodes.Ldarg_3 : rel == 1 ? OpCodes.Ldarg_2 : OpCodes.Ldarg_1));
                il.Append(il.Create(OpCodes.Ldc_I4, offset * 4));
                il.Append(il.Create(OpCodes.Ldc_I4, CapacityOf(p)));
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldfld, starting));
                il.Append(il.Create(OpCodes.Ldc_I4, q));
                il.Append(il.Create(OpCodes.Ldc_I4, format0));
                il.Append(il.Create(OpCodes.Call, call));
            }

            il.Append(il.Create(OpCodes.Ret));
            t.Methods.Add(m);
        }

        private bool ProcessRpcs(TypeDefinition t)
        {
            if (!t.HasMethods)
                return false;
            var all = new List<MethodDefinition>();
            foreach (var m in t.Methods)
                if (HasAttr(m, RpcAttrFullName))
                    all.Add(m);
            if (all.Count == 0)
                return false;

            bool woven      = ProcessStaticRpcs(t, all.Where(m => m.IsStatic).ToList());
            var  rpcs       = all.Where(m => !m.IsStatic).ToList();
            int  baseCount  = BaseRpcCount();
            var  dispatched = new List<(MethodDefinition m, int id, int info)>();
            for (int i = 0; i < rpcs.Count; i++)
            {
                var m = rpcs[i];
                if (m.ReturnType.FullName != "System.Void")
                {
                    _error($"{m.FullName}: [Rpc] must return void.");
                    continue;
                }

                if (m.IsVirtual && (!m.IsFinal || !m.IsNewSlot))
                {
                    _error($"{m.FullName}: [Rpc] cannot be virtual or an override; call a virtual method from its body instead.");
                    continue;
                }

                if (m.HasGenericParameters)
                {
                    _error($"{m.FullName}: [Rpc] cannot be generic.");
                    continue;
                }

                if (!m.HasBody)
                {
                    _error($"{m.FullName}: [Rpc] must have a method body.");
                    continue;
                }

                if (!ParamsSupported(m))
                    continue;

                int id = baseCount + i;
                if (id > 255)
                {
                    _error($"{m.FullName}: too many RPCs (max 256 per behaviour chain).");
                    continue;
                }

                if (!ReadRpcAttribute(m, out int info, out _, out _, out var peer))
                    continue;
                PrependSend(m, (byte)id, info, peer, staticKey: null);
                dispatched.Add((m, id, info));
            }

            if (dispatched.Count == 0)
                return woven;
            GenerateDispatch(t, dispatched);
            GenerateRpcInfo(t, dispatched);
            return true;
        }

        private const int Everyone = 3;

        // What an [Rpc] declares, packed as RpcDispatcher reads it: target, who may call it, reliable, run
        // on the caller, has a target peer; and the parameter naming that peer, if one does.
        private bool ReadRpcAttribute(MethodDefinition m, out int info, out int target, out int source, out ParameterDefinition peer)
        {
            var attr = m.CustomAttributes.First(a => a.AttributeType.FullName == RpcAttrFullName);
            source = attr.ConstructorArguments.Count > 0 ? (int)attr.ConstructorArguments[0].Value : Everyone;
            target = attr.ConstructorArguments.Count > 1 ? (int)attr.ConstructorArguments[1].Value : Everyone;
            bool reliable = attr.ConstructorArguments.Count <= 2 || (bool)attr.ConstructorArguments[2].Value;
            bool local    = attr.ConstructorArguments.Count > 3 && (bool)attr.ConstructorArguments[3].Value;
            info = 0;
            peer = null;

            var peers = m.Parameters.Where(x => x.CustomAttributes.Any(a => a.AttributeType.FullName == RpcTargetAttrFullName)).ToList();
            if (peers.Count > 1 || (peers.Count == 1 && peers[0].ParameterType.FullName != "Netick.NetworkPlayerId"))
            {
                _error($"{m.FullName}: [RpcTarget] goes on one NetworkPlayerId parameter, the peer the RPC is for.");
                return false;
            }

            peer = peers.Count == 1 ? peers[0] : null;
            info = target | (source << 2) | (reliable ? 16 : 0) | (local ? 32 : 0) | (peer != null ? 64 : 0);
            return true;
        }

        private bool ProcessStaticRpcs(TypeDefinition t, List<MethodDefinition> rpcs)
        {
            if (rpcs.Count == 0)
                return false;
            if (t.HasGenericParameters)
            {
                _error($"{t.FullName}: a static [Rpc] cannot be declared in a generic type.");
                return false;
            }

            uint key        = StaticRpcKey(t);
            var  dispatched = new List<(MethodDefinition m, int id, int info)>();
            for (int i = 0; i < rpcs.Count; i++)
            {
                var m = rpcs[i];
                if (m.ReturnType.FullName != "System.Void")
                    _error($"{m.FullName}: [Rpc] must return void.");
                else if (m.HasGenericParameters)
                    _error($"{m.FullName}: [Rpc] cannot be generic.");
                else if (!m.HasBody)
                    _error($"{m.FullName}: [Rpc] must have a method body.");
                else if (m.Parameters.Count == 0 || m.Parameters[0].ParameterType.FullName != _sandboxType.FullName)
                    _error($"{m.FullName}: a static [Rpc] takes the NetworkSandbox it is sent in as its first parameter.");
                else if (m.Parameters.Skip(1).Any(p => RefKind(p.ParameterType) != 0))
                    _error($"{m.FullName}: a static [Rpc] cannot take an object or a behaviour: pass a NetworkObjectRef and resolve it with sandbox.TryGetObject.");
                else if (i > 255)
                    _error($"{m.FullName}: too many static RPCs (max 256 per type).");
                else if (ParamsSupported(m, skip: 1) && ReadRpcAttribute(m, out int info, out int target, out int source, out var peer))
                {
                    if (peer == null && target != Everyone)
                        _error($"{m.FullName}: a static [Rpc] goes to everyone, or to the peer an [RpcTarget] parameter names.");
                    else if (source != Everyone)
                        _error($"{m.FullName}: anyone may call a static [Rpc]: it has no object whose state or input owner could be its only caller.");
                    else
                    {
                        PrependSend(m, (byte)i, info, peer, key);
                        dispatched.Add((m, i, info));
                    }
                }
            }

            if (dispatched.Count == 0)
                return false;
            GenerateStaticDispatch(t, dispatched, key);
            MixAssemblySchema(2UL, t.FullName, ComputeStaticRpcSchema(dispatched, key));
            return true;
        }

        // FNV-1a of the type's name: the same on every peer, and kept in the type for the receiver to find.
        private static uint StaticRpcKey(TypeDefinition t)
        {
            uint h = 2166136261;
            foreach (char c in t.FullName)
                h = (h ^ c) * 16777619;
            return h;
        }

        private void GenerateStaticDispatch(TypeDefinition t, List<(MethodDefinition m, int id, int info)> rpcs, uint key)
        {
            var mod = t.Module;
            foreach (var old in t.Methods.Where(x => x.Name == "__NetickStaticRpc" || x.Name == "__NetickStaticRpcInfo").ToList())
                t.Methods.Remove(old);

            var info  = new MethodDefinition("__NetickStaticRpcInfo", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, mod.TypeSystem.Int32);
            var pInfo = new ParameterDefinition("rpcId", ParameterAttributes.None, mod.TypeSystem.Byte);
            info.Parameters.Add(pInfo);
            var ili = info.Body.GetILProcessor();
            foreach (var (_, id, rpcInfo) in rpcs)
            {
                var next = ili.Create(OpCodes.Nop);
                ili.Append(ili.Create(OpCodes.Ldarg, pInfo));
                ili.Append(ili.Create(OpCodes.Ldc_I4, id));
                ili.Append(ili.Create(OpCodes.Bne_Un, next));
                ili.Append(ili.Create(OpCodes.Ldc_I4, rpcInfo));
                ili.Append(ili.Create(OpCodes.Ret));
                ili.Append(next);
            }

            ili.Append(ili.Create(OpCodes.Ldc_I4_M1));
            ili.Append(ili.Create(OpCodes.Ret));
            t.Methods.Add(info);

            var d        = new MethodDefinition("__NetickStaticRpc", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, mod.TypeSystem.Void);
            var pSandbox = new ParameterDefinition("sandbox", ParameterAttributes.None, _sandboxType);
            var pRpcId   = new ParameterDefinition("rpcId", ParameterAttributes.None, mod.TypeSystem.Byte);
            var pReader  = new ParameterDefinition("reader", ParameterAttributes.None, new ByReferenceType(_rpcReaderType));
            d.Parameters.Add(pSandbox);
            d.Parameters.Add(pRpcId);
            d.Parameters.Add(pReader);
            d.Body.InitLocals = true;
            var il = d.Body.GetILProcessor();
            foreach (var (m, id, _) in rpcs)
            {
                var next = il.Create(OpCodes.Nop);
                il.Append(il.Create(OpCodes.Ldarg, pRpcId));
                il.Append(il.Create(OpCodes.Ldc_I4, id));
                il.Append(il.Create(OpCodes.Bne_Un, next));

                var locals = new List<VariableDefinition>();
                foreach (var p in m.Parameters.Skip(1))
                {
                    var lv = new VariableDefinition(p.ParameterType);
                    d.Body.Variables.Add(lv);
                    locals.Add(lv);
                    EmitReadArg(mod, il, pReader, p, lv);
                }

                il.Append(il.Create(OpCodes.Ldc_I4_1));
                il.Append(il.Create(OpCodes.Stsfld, _rpcExecuting));
                il.Append(il.Create(OpCodes.Ldarg, pSandbox));
                foreach (var lv in locals)
                    il.Append(il.Create(OpCodes.Ldloc, lv));
                il.Append(il.Create(OpCodes.Call, m));
                il.Append(il.Create(OpCodes.Ret));
                il.Append(next);
            }

            il.Append(il.Create(OpCodes.Ret));
            t.Methods.Add(d);
            _staticRpcs.Add((key, d, info));
        }

        private int BaseRpcCount()
        {
            int n = 0;
            for (int i = 0; i < _curChain.Count - 1; i++)
            {
                var b = _curChain[i];
                if (!b.HasMethods)
                    continue;
                foreach (var m in b.Methods)
                    if (!m.IsStatic && HasAttr(m, RpcAttrFullName))
                        n++;
            }

            return n;
        }

        // Replace the method body with: if (!RpcExecution.Executing) { serialize args; send; return; }
        // else { Executing = false; <original body> }  -- so a dispatched call runs the body and
        // nested RPC calls from inside it still send. An RpcContext parameter is not sent; when this
        // peer runs its own call, EndRpcCall sets it to this peer.
        // A static RPC (staticKey set) begins with its sandbox, the first parameter, instead of this.
        private void PrependSend(MethodDefinition m, byte rpcId, int info, ParameterDefinition targetPeer, uint? staticKey)
        {
            var body = m.Body;
            var il   = body.GetILProcessor();
            var old  = body.Instructions.ToArray();
            body.Instructions.Clear();

            var wLocal = new VariableDefinition(_rpcWriterType);
            body.InitLocals = true;
            body.Variables.Add(wLocal);

            var send  = il.Create(OpCodes.Ldarg_0);
            var body0 = old.Length > 0 ? old[0] : il.Create(OpCodes.Ret);

            il.Append(il.Create(OpCodes.Ldsfld, _rpcExecuting));
            il.Append(il.Create(OpCodes.Brfalse, send));
            il.Append(il.Create(OpCodes.Ldc_I4_0));
            il.Append(il.Create(OpCodes.Stsfld, _rpcExecuting));
            il.Append(il.Create(OpCodes.Br, body0));

            il.Append(send);
            if (staticKey.HasValue)
                il.Append(il.Create(OpCodes.Ldc_I4, unchecked((int)staticKey.Value)));
            il.Append(il.Create(OpCodes.Ldc_I4, (int)rpcId));
            il.Append(il.Create(OpCodes.Ldc_I4, info));
            if (targetPeer != null)
                il.Append(il.Create(OpCodes.Ldarg, targetPeer));
            else
            {
                var begin = staticKey.HasValue ? _beginStaticRpc : _beginRpc;
                var none  = new VariableDefinition(begin.Parameters[begin.Parameters.Count - 1].ParameterType);
                body.Variables.Add(none);
                il.Append(il.Create(OpCodes.Ldloca, none));
                il.Append(il.Create(OpCodes.Initobj, none.VariableType));
                il.Append(il.Create(OpCodes.Ldloc, none));
            }

            il.Append(il.Create(OpCodes.Call, staticKey.HasValue ? _beginStaticRpc : _beginRpc));
            il.Append(il.Create(OpCodes.Stloc, wLocal));
            foreach (var p in m.Parameters.Skip(staticKey.HasValue ? 1 : 0).Where(p => !IsContext(p)))
                EmitWriteArg(m.Module, il, wLocal, p);
            il.Append(il.Create(OpCodes.Ldarg_0));
            var ctx = m.Parameters.FirstOrDefault(IsContext);
            if (ctx != null)
                il.Append(il.Create(OpCodes.Ldarga, ctx));
            else
            {
                var unused = new VariableDefinition(_rpcContextType);
                body.Variables.Add(unused);
                il.Append(il.Create(OpCodes.Ldloca, unused));
            }

            il.Append(il.Create(OpCodes.Call, staticKey.HasValue ? _endStaticRpc : _endRpc));
            il.Append(il.Create(OpCodes.Brtrue, body0));
            il.Append(il.Create(OpCodes.Ret));

            if (old.Length > 0)
                foreach (var o in old)
                    il.Append(o);
            else
                il.Append(body0);
        }

        private void GenerateRpcInfo(TypeDefinition t, List<(MethodDefinition m, int id, int info)> rpcs)
        {
            var mod      = t.Module;
            var existing = t.Methods.FirstOrDefault(x => x.Name == "RpcInfo" && x.Parameters.Count == 1);
            if (existing != null)
                t.Methods.Remove(existing);

            var d      = new MethodDefinition("RpcInfo",
                MethodAttributes.Public | MethodAttributes.ReuseSlot | MethodAttributes.HideBySig | MethodAttributes.Virtual,
                mod.TypeSystem.Int32);
            var pRpcId = new ParameterDefinition("rpcId", ParameterAttributes.None, mod.TypeSystem.Byte);
            d.Parameters.Add(pRpcId);
            var il = d.Body.GetILProcessor();
            foreach (var (_, id, info) in rpcs)
            {
                var next = il.Create(OpCodes.Nop);
                il.Append(il.Create(OpCodes.Ldarg, pRpcId));
                il.Append(il.Create(OpCodes.Ldc_I4, id));
                il.Append(il.Create(OpCodes.Bne_Un, next));
                il.Append(il.Create(OpCodes.Ldc_I4, info));
                il.Append(il.Create(OpCodes.Ret));
                il.Append(next);
            }

            var baseRef = new MethodReference("RpcInfo", mod.TypeSystem.Int32, t.BaseType) { HasThis = true };
            baseRef.Parameters.Add(new ParameterDefinition(mod.TypeSystem.Byte));
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldarg, pRpcId));
            il.Append(il.Create(OpCodes.Call, mod.ImportReference(baseRef)));
            il.Append(il.Create(OpCodes.Ret));
            t.Methods.Add(d);
        }

        private void GenerateDispatch(TypeDefinition t, List<(MethodDefinition m, int id, int info)> rpcs)
        {
            var mod      = t.Module;
            var existing = t.Methods.FirstOrDefault(x => x.Name == "DispatchRpc" && x.Parameters.Count == 2);
            if (existing != null)
                t.Methods.Remove(existing);

            var d       = new MethodDefinition("DispatchRpc",
                MethodAttributes.Public | MethodAttributes.ReuseSlot | MethodAttributes.HideBySig | MethodAttributes.Virtual,
                mod.TypeSystem.Void);
            var pRpcId  = new ParameterDefinition("rpcId", ParameterAttributes.None, mod.TypeSystem.Byte);
            var pReader = new ParameterDefinition("reader", ParameterAttributes.None, new ByReferenceType(_rpcReaderType));
            d.Parameters.Add(pRpcId);
            d.Parameters.Add(pReader);
            d.Body.InitLocals = true;
            var il = d.Body.GetILProcessor();

            foreach (var (m, id, _) in rpcs)
            {
                var next = il.Create(OpCodes.Nop);
                il.Append(il.Create(OpCodes.Ldarg, pRpcId));
                il.Append(il.Create(OpCodes.Ldc_I4, id));
                il.Append(il.Create(OpCodes.Bne_Un, next));

                var locals = new List<VariableDefinition>();
                foreach (var p in m.Parameters)
                {
                    var lv = new VariableDefinition(p.ParameterType);
                    d.Body.Variables.Add(lv);
                    locals.Add(lv);
                    EmitReadArg(mod, il, pReader, p, lv);
                }

                il.Append(il.Create(OpCodes.Ldc_I4_1));
                il.Append(il.Create(OpCodes.Stsfld, _rpcExecuting));
                il.Append(il.Create(OpCodes.Ldarg_0));
                foreach (var lv in locals)
                    il.Append(il.Create(OpCodes.Ldloc, lv));
                il.Append(il.Create(OpCodes.Callvirt, m));
                il.Append(il.Create(OpCodes.Ret));
                il.Append(next);
            }

            var baseRef = new MethodReference("DispatchRpc", mod.TypeSystem.Void, t.BaseType) { HasThis = true };
            baseRef.Parameters.Add(new ParameterDefinition(mod.TypeSystem.Byte));
            baseRef.Parameters.Add(new ParameterDefinition(new ByReferenceType(_rpcReaderType)));
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldarg, pRpcId));
            il.Append(il.Create(OpCodes.Ldarg, pReader));
            il.Append(il.Create(OpCodes.Call, mod.ImportReference(baseRef)));
            il.Append(il.Create(OpCodes.Ret));

            t.Methods.Add(d);
        }

        private bool ParamsSupported(MethodDefinition m, int skip = 0)
        {
            if (m.Parameters.Count(IsContext) > 1)
            {
                _error($"{m.FullName}: an [Rpc] takes one RpcContext at most.");
                return false;
            }

            foreach (var p in m.Parameters.Skip(skip))
            {
                var pt = p.ParameterType;
                if (IsString(pt) || RefKind(pt) != 0 || IsContext(p))
                    continue;
                string unfit = Unfit(IsReadOnlySpan(pt, out var elem) ? elem : pt);
                if (unfit == null)
                    continue;
                _error($"{m.FullName}: [Rpc] param '{p.Name}' is unsupported: {unfit}. Use a plain value type, a string, a NetworkObject, a behaviour, or a ReadOnlySpan<T> of plain values.");
                return false;
            }

            return true;
        }

        private void EmitWriteArg(ModuleDefinition mod, ILProcessor il, VariableDefinition w, ParameterDefinition p)
        {
            var pt = p.ParameterType;
            il.Append(il.Create(OpCodes.Ldloc, w));
            if (IsString(pt))
            {
                il.Append(il.Create(OpCodes.Ldarg, p));
                il.Append(il.Create(OpCodes.Call, _writeStr));
            }
            else if (RefKind(pt) != 0)
            {
                il.Append(il.Create(OpCodes.Ldarg, p));
                il.Append(il.Create(OpCodes.Call, RefKind(pt) == 1 ? _writeObj : _writeBeh));
            }
            else if (IsReadOnlySpan(pt, out var elem))
            {
                il.Append(il.Create(OpCodes.Ldarg, p));
                il.Append(il.Create(OpCodes.Call, MakeGeneric(_writeArr, mod.ImportReference(elem))));
            }
            else if (pt.FullName == "System.Int32")
            {
                il.Append(il.Create(OpCodes.Ldarg, p));
                il.Append(il.Create(OpCodes.Call, _writeWord));
            }
            else if (pt.FullName == "System.UInt32")
            {
                il.Append(il.Create(OpCodes.Ldarg, p));
                il.Append(il.Create(OpCodes.Call, _writeUInt));
            }
            else if (pt.FullName == "System.Boolean")
            {
                il.Append(il.Create(OpCodes.Ldarg, p));
                il.Append(il.Create(OpCodes.Call, _writeBool));
            }
            else
            {
                il.Append(il.Create(OpCodes.Ldarga, p));
                il.Append(il.Create(OpCodes.Call, MakeGeneric(_writeBlit, mod.ImportReference(pt))));
            }
        }

        private void EmitReadArg(ModuleDefinition mod, ILProcessor il, ParameterDefinition reader, ParameterDefinition p, VariableDefinition local)
        {
            var pt = p.ParameterType;
            il.Append(il.Create(OpCodes.Ldarg, reader));
            if (IsContext(p))
                il.Append(il.Create(OpCodes.Call, _readContext));
            else if (IsString(pt))
                il.Append(il.Create(OpCodes.Call, _readStr));
            else if (RefKind(pt) != 0)
            {
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Call, RefKind(pt) == 1 ? _readObj : MakeGeneric(_readBeh, mod.ImportReference(pt))));
            }
            else if (IsReadOnlySpan(pt, out var elem))
                il.Append(il.Create(OpCodes.Call, MakeGeneric(_readArr, mod.ImportReference(elem))));
            else if (pt.FullName == "System.Int32")
                il.Append(il.Create(OpCodes.Call, _readWord));
            else if (pt.FullName == "System.UInt32")
                il.Append(il.Create(OpCodes.Call, _readUInt));
            else if (pt.FullName == "System.Boolean")
                il.Append(il.Create(OpCodes.Call, _readBool));
            else
                il.Append(il.Create(OpCodes.Call, MakeGeneric(_readBlit, mod.ImportReference(pt))));
            il.Append(il.Create(OpCodes.Stloc, local));
        }

        private static GenericInstanceMethod MakeGeneric(MethodReference open, TypeReference arg)
        {
            var gi = new GenericInstanceMethod(open);
            gi.GenericArguments.Add(arg);
            return gi;
        }

        private static bool IsString(TypeReference t) => t.FullName == "System.String";

        private static bool IsContext(ParameterDefinition p) => p.ParameterType.FullName == RpcContextFullName;

        private static bool IsReadOnlySpan(TypeReference t, out TypeReference elem)
        {
            elem = null;
            if (t is GenericInstanceType g && g.ElementType.FullName == "System.ReadOnlySpan`1")
            {
                elem = g.GenericArguments[0];
                return true;
            }

            return false;
        }

        private static bool IsSpan(TypeReference t, out TypeReference elem)
        {
            elem = null;
            if (t is GenericInstanceType g && g.ElementType.FullName == "System.Span`1")
            {
                elem = g.GenericArguments[0];
                return true;
            }

            return false;
        }

        private static bool HasAttr(ICustomAttributeProvider provider, string attrFullName)
        {
            if (!provider.HasCustomAttributes)
                return false;
            var attrs = provider.CustomAttributes;
            for (int i = 0; i < attrs.Count; i++)
                if (attrs[i].AttributeType.FullName == attrFullName)
                    return true;
            return false;
        }

        private static CustomAttribute FindAttr(ICustomAttributeProvider provider, string attrFullName)
        {
            if (!provider.HasCustomAttributes)
                return null;
            var attrs = provider.CustomAttributes;
            for (int i = 0; i < attrs.Count; i++)
                if (attrs[i].AttributeType.FullName == attrFullName)
                    return attrs[i];
            return null;
        }

        private static bool HasAnyPropAttr(TypeDefinition t, string attrFullName)
        {
            var props = t.Properties;
            for (int i = 0; i < props.Count; i++)
                if (HasAttr(props[i], attrFullName))
                    return true;
            return false;
        }

        private static bool HasTargetMember(TypeDefinition t)
        {
            if (t.HasProperties)
            {
                var props = t.Properties;
                for (int i = 0; i < props.Count; i++)
                {
                    var p = props[i];
                    if (HasAttr(p, NetworkedAttrFullName) || HasAttr(p, SmoothAttrFullName))
                        return true;
                }
            }

            if (t.HasMethods)
            {
                var methods = t.Methods;
                for (int i = 0; i < methods.Count; i++)
                {
                    var m = methods[i];
                    if (HasAttr(m, RpcAttrFullName) || HasAttr(m, OnChangedAttrFullName))
                        return true;
                }
            }

            return false;
        }

        private static bool IsNetworked(PropertyDefinition p) => HasAttr(p, NetworkedAttrFullName);

        private string UnfitKind(TypeReference t)
        {
            if (CollectionLayout(t) != null)
                return "a network collection, which can only be a [Networked] property of a NetworkBehaviour";
            if (t is PointerType || t is FunctionPointerType)
                return "a pointer";
            if (t is GenericParameter)
                return "an open type parameter";
            int reference = RefKind(t);
            if (reference != 0)
                return (reference == 1 ? "a NetworkObject: hold a NetworkObjectRef" : "a behaviour: hold a NetworkBehaviourRef<T>") +
                       " here; only a [Networked] property or an [Rpc] parameter may be declared as the object itself";
            return !t.IsValueType || t.IsArray ? "a reference type" : null;
        }

        private string Unfit(TypeReference t)
        {
            string kind = UnfitKind(t);
            if (kind != null)
                return $"{t.FullName} is {kind}";
            if (t.IsPrimitive || (t.Namespace == "System" && _primitives.ContainsKey(t.Name)))
                return null;
            var td = t.Resolve();
            if (td == null)
                return $"{t.FullName} could not be read";
            if (td.IsEnum || !_fitting.Add(t.FullName))
                return null;                          // a struct that holds itself: SizeOfStruct reports it
            string unfit = null;
            foreach (var f in td.Fields)
            {
                if (f.IsStatic)
                    continue;
                var field = Close(f.FieldType, t as GenericInstanceType);
                kind  = UnfitKind(field);
                unfit = kind != null ? $"{td.FullName}.{f.Name} is {kind}" : Unfit(field);
                if (unfit != null)
                    break;
            }

            if (unfit == null)
                foreach (var (elem, _) in PendingArrays(td))
                    if ((unfit = Unfit(elem)) != null)
                        break;
            _fitting.Remove(t.FullName);
            return unfit;
        }

        private void EmitGetter(PropertyDefinition p, FieldReference backing, int offset, Comp comp, int rel)
        {
            var basePtr = BasePtrOf(rel);
            var m       = p.GetMethod;
            m.ImplAttributes |= MethodImplAttributes.AggressiveInlining;
            var il = m.Body.GetILProcessor();
            m.Body.Instructions.Clear();
            m.Body.Variables.Clear();
            m.Body.ExceptionHandlers.Clear();

            var unbound = il.Create(OpCodes.Pop);

            // During NetworkRender, [Smooth] getters read the drawn value. Otherwise they
            // follow the ordinary state/backing-field path, which also covers unbound objects.
            var simPath = il.Create(OpCodes.Ldarg_0);
            if (_renderFloatOf.TryGetValue(p.FullName, out int renderFloat))
            {
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Call, _useRenderValue));
                il.Append(il.Create(OpCodes.Brfalse, simPath));
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldc_I4, renderFloat));
                il.Append(il.Create(OpCodes.Call, MakeGeneric(_getRender, m.Module.ImportReference(p.PropertyType))));
                il.Append(il.Create(OpCodes.Ret));
            }

            il.Append(simPath);
            il.Append(il.Create(OpCodes.Call, basePtr));
            il.Append(il.Create(OpCodes.Dup));
            il.Append(il.Create(OpCodes.Brfalse, unbound));

            EmitWordAddress(il, offset);

            if (!comp.On)
                EmitLdind(il, p.PropertyType);
            else if (comp.IsFloat)
            {
                il.Append(il.Create(OpCodes.Ldind_I4));
                il.Append(il.Create(OpCodes.Ldc_I4, comp.Q));
                il.Append(il.Create(OpCodes.Call, _decFloat));
            }
            else
            {
                il.Append(il.Create(OpCodes.Ldc_I4, comp.Q));
                il.Append(il.Create(OpCodes.Call, comp.Read));
            }

            il.Append(il.Create(OpCodes.Ret));

            il.Append(unbound);
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldfld, backing));
            il.Append(il.Create(OpCodes.Ret));
        }

        private void EmitSetter(PropertyDefinition p, FieldReference backing, int offset, int size, Comp comp, int rel)
        {
            var basePtr = BasePtrOf(rel);
            var m       = p.SetMethod;
            m.ImplAttributes |= MethodImplAttributes.AggressiveInlining;
            var il = m.Body.GetILProcessor();
            m.Body.Instructions.Clear();
            m.Body.Variables.Clear();
            m.Body.ExceptionHandlers.Clear();

            var unbound = il.Create(OpCodes.Pop);

            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Call, basePtr));
            il.Append(il.Create(OpCodes.Dup));
            il.Append(il.Create(OpCodes.Brfalse, unbound));

            EmitWordAddress(il, offset);

            if (!comp.On)
            {
                il.Append(il.Create(OpCodes.Ldarg_1));
                EmitStind(il, p.PropertyType);
            }
            else if (comp.IsFloat)
            {
                il.Append(il.Create(OpCodes.Ldarg_1));
                il.Append(il.Create(OpCodes.Ldc_I4, comp.Q));
                il.Append(il.Create(OpCodes.Call, _encFloat));
                il.Append(il.Create(OpCodes.Stind_I4));
            }
            else
            {
                il.Append(il.Create(OpCodes.Ldarg_1));
                il.Append(il.Create(OpCodes.Ldc_I4, comp.Q));
                il.Append(il.Create(OpCodes.Call, comp.Write));
            }

            il.Append(il.Create(OpCodes.Ret));

            il.Append(unbound);
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldarg_1));
            il.Append(il.Create(OpCodes.Stfld, backing));
            il.Append(il.Create(OpCodes.Ret));
        }

        private bool ResolveQuantization(ModuleDefinition module)
        {
            var q = Resolve(module, "Netick.Unity.UnityQuantization");
            if (q == null)
            {
                _error($"codegen ({module.Assembly.Name.Name}): could not resolve UnityQuantization.");
                return false;
            }

            _encFloat = module.ImportReference(Method(q, "Encode"));
            _decFloat = module.ImportReference(Method(q, "Decode"));
            _compRead.Clear();
            _compWrite.Clear();
            void Map(string typeFull, string read, string write)
            {
                _compRead[typeFull]  = module.ImportReference(Method(q, read));
                _compWrite[typeFull] = module.ImportReference(Method(q, write));
            }

            Map("UnityEngine.Vector2", "ReadVector2", "WriteVector2");
            Map("UnityEngine.Vector3", "ReadVector3", "WriteVector3");
            Map("UnityEngine.Quaternion", "ReadQuaternion", "WriteQuaternion");
            Map("UnityEngine.Color", "ReadColor", "WriteColor");
            Map("Netick.Unity.Angle", "ReadAngle", "WriteAngle");
            return true;
        }

        private static int InversePrecisionOf(PropertyDefinition p)
        {
            var attr = p.CustomAttributes.FirstOrDefault(a => a.AttributeType.FullName == NetworkedAttrFullName);
            if (attr == null)
                return 0;
            float precision = 0.001f;
            if (attr.ConstructorArguments.Count > 0 && attr.ConstructorArguments[0].Value is float f)
                precision = f;
            if (!float.IsFinite(precision) || precision <= 0f)
                return 0;
            double inv = Math.Ceiling(1.0 / precision);
            return inv > int.MaxValue ? 0 : Math.Max(1, (int)inv);
        }

        // Matches Netick.QuantizedFormat.
        private static int CollectionQuantizedFormat(TypeReference type) => type.FullName switch
        {
            "System.Single" => 1,
            "UnityEngine.Vector2" => 2,
            "UnityEngine.Vector3" => 3,
            "UnityEngine.Vector4" => 4,
            "UnityEngine.Color" => 4,
            "UnityEngine.Quaternion" => 5,
            "Netick.Unity.Angle" => 6,
            "Netick.Float2" => 2,
            "Netick.Float3" => 3,
            "Netick.Float4" => 4,
            "System.Numerics.Vector2" => 2,
            "System.Numerics.Vector3" => 3,
            "System.Numerics.Vector4" => 4,
            "System.Numerics.Quaternion" => 5,
            _ => 0,
        };

        private static void CollectionQuantization(PropertyDefinition p, out int q, out int format0, out int format1)
        {
            var args = ((GenericInstanceType)p.PropertyType).GenericArguments;
            q       = InversePrecisionOf(p);
            format0 = q > 0 ? CollectionQuantizedFormat(args[0]) : 0;
            format1 = q > 0 && args.Count > 1 ? CollectionQuantizedFormat(args[1]) : 0;
            if (format0 == 0 && format1 == 0)
                q = 0;
        }

        private Comp ResolveComp(PropertyDefinition p)
        {
            int q = InversePrecisionOf(p);
            if (q == 0)
                return default;
            string fn = p.PropertyType.FullName;
            if (fn == "System.Single")
                return new Comp { On = true, IsFloat = true, Q = q };
            if (_compRead.TryGetValue(fn, out var read))
                return new Comp { On = true, IsFloat = false, Q = q, Read = read, Write = _compWrite[fn] };
            return default;
        }

        private static void EmitWordAddress(ILProcessor il, int offset)
        {
            if (offset == 0)
                return;
            il.Append(il.Create(OpCodes.Ldc_I4, checked(offset * 4)));
            il.Append(il.Create(OpCodes.Conv_I));
            il.Append(il.Create(OpCodes.Add));
        }

        private void OverrideStateSize(TypeDefinition t, string getter, int words)
        {
            var existing = t.Methods.FirstOrDefault(x => x.Name == getter);
            if (existing != null)
                t.Methods.Remove(existing);

            var m  = new MethodDefinition(getter,
                MethodAttributes.Public | MethodAttributes.ReuseSlot | MethodAttributes.HideBySig |
                MethodAttributes.Virtual | MethodAttributes.SpecialName,
                t.Module.TypeSystem.Int32);
            var il = m.Body.GetILProcessor();
            il.Append(il.Create(OpCodes.Ldc_I4, checked(words * 4)));
            il.Append(il.Create(OpCodes.Ret));
            t.Methods.Add(m);
        }

        // Compile-time schema hashing: captures every wire-affecting detail of [Networked] state,
        // [Rpc] signatures, and INetworkInput structs so incompatible builds fail the handshake
        // even when byte sizes and GameVersion happen to match.

        private const ulong FnvBasis64 = 14695981039346656037UL;
        private const ulong FnvPrime64 = 1099511628211UL;

        private static ulong HashU64(ulong v, ulong h)
        {
            for (int i = 0; i < 8; i++)
            {
                h = (h ^ (byte)v) * FnvPrime64;
                v >>= 8;
            }

            return h;
        }

        private static ulong HashStr(string s, ulong h)
        {
            if (s == null)
                return HashU64(ulong.MaxValue, h);
            h = HashU64((ulong)s.Length, h);
            for (int i = 0; i < s.Length; i++)
                h = (h ^ s[i]) * FnvPrime64;
            return h;
        }

        private void MixAssemblySchema(ulong tag, string fullName, ulong itemHash)
        {
            ulong h = HashU64(tag, FnvBasis64);
            h                  = HashStr(fullName, h);
            h                  = HashU64(itemHash, h);
            _assemblySchema    ^= h;
            _hasAssemblySchema = true;
        }

        private static int QuantizationOf(PropertyDefinition p)
        {
            if (CollectionLayout(p.PropertyType) != null)
            {
                CollectionQuantization(p, out int cq, out _, out _);
                return cq;
            }

            int q = InversePrecisionOf(p);
            if (q == 0)
                return 0;
            return p.PropertyType.FullName switch
            {
                "System.Single" => q,
                "UnityEngine.Vector2" => q,
                "UnityEngine.Vector3" => q,
                "UnityEngine.Quaternion" => q,
                "UnityEngine.Color" => q,
                "Netick.Unity.Angle" => q,
                _ => 0,
            };
        }

        private ulong HashType(TypeReference t, ulong h, HashSet<string> visited)
        {
            h = HashStr(t.FullName, h);
            if (t is PointerType || t is FunctionPointerType || t is ByReferenceType || t is ArrayType || t is GenericParameter)
                return h;

            if (t is GenericInstanceType g)
            {
                h = HashU64((ulong)g.GenericArguments.Count, h);
                foreach (var arg in g.GenericArguments)
                    h = HashType(arg, h, visited);
                // Collection views and Spans hold runtime-internal pointers/references; their wire layout is fixed by FullName + element types.
                if (CollectionLayout(t) != null || IsReadOnlySpan(t, out _) || IsSpan(t, out _))
                    return h;
            }

            if (t.IsPrimitive || (t.Namespace == "System" && _primitives.ContainsKey(t.Name)))
                return h;

            var td = t.Resolve();
            if (td == null || !td.IsValueType)
                return h;

            if (td.IsEnum)
            {
                h = HashU64(1UL, h);
                return HashStr(td.GetEnumUnderlyingType().FullName, h);
            }

            if (!visited.Add(t.FullName))
                return HashU64(0xCAFEUL, h);

            h = HashU64(2UL, h);
            h = HashU64((ulong)SizeOf(t), h);
            h = HashU64((ulong)AlignOf(t), h);
            h = HashU64(td.IsExplicitLayout ? 1UL : 0UL, h);
            h = HashU64((ulong)td.PackingSize, h);
            h = HashU64((ulong)td.ClassSize, h);

            foreach (var f in td.Fields)
            {
                if (f.IsStatic)
                    continue;
                h = HashStr(f.Name, h);
                if (td.IsExplicitLayout)
                    h = HashU64((ulong)f.Offset, h);
                h = HashType(Close(f.FieldType, t as GenericInstanceType), h, visited);
            }

            if (td.HasProperties)
            {
                foreach (var p in td.Properties)
                {
                    if (!IsNetworked(p))
                        continue;
                    h = HashStr(p.Name, h);
                    h = HashStr(p.PropertyType.FullName, h);
                    h = HashU64((ulong)CapacityOf(p), h);
                    h = HashU64((ulong)QuantizationOf(p), h);
                    if (IsSpan(p.PropertyType, out var elem))
                        h = HashType(elem, h, visited);
                }
            }

            visited.Remove(t.FullName);
            return h;
        }

        private static int ReadRpcInfoForSchema(MethodDefinition m)
        {
            var  attr     = m.CustomAttributes.First(a => a.AttributeType.FullName == RpcAttrFullName);
            int  source   = attr.ConstructorArguments.Count > 0 ? (int)attr.ConstructorArguments[0].Value : Everyone;
            int  target   = attr.ConstructorArguments.Count > 1 ? (int)attr.ConstructorArguments[1].Value : Everyone;
            bool reliable = attr.ConstructorArguments.Count <= 2 || (bool)attr.ConstructorArguments[2].Value;
            bool local    = attr.ConstructorArguments.Count > 3 && (bool)attr.ConstructorArguments[3].Value;
            bool hasPeer  = m.Parameters.Any(x => x.CustomAttributes.Any(a => a.AttributeType.FullName == RpcTargetAttrFullName));
            return target | (source << 2) | (reliable ? 16 : 0) | (local ? 32 : 0) | (hasPeer ? 64 : 0);
        }

        private ulong HashRpcParams(MethodDefinition m, int skip, ulong h, HashSet<string> visited)
        {
            int wireParams = 0;
            for (int i = skip; i < m.Parameters.Count; i++)
            {
                var p = m.Parameters[i];
                if (IsContext(p))
                    continue;
                wireParams++;
                bool isTarget = p.CustomAttributes.Any(a => a.AttributeType.FullName == RpcTargetAttrFullName);
                h = HashU64(isTarget ? 1UL : 0UL, h);
                h = HashType(p.ParameterType, h, visited);
            }

            return HashU64((ulong)wireParams, h);
        }

        private ulong ComputeBehaviourSchema()
        {
            ulong h       = FnvBasis64;
            var   visited = new HashSet<string>();

            var networked = _curNetworked;
            h = HashU64(0x4E455457UL, h);
            h = HashU64((ulong)networked.Count, h);
            foreach (var (p, off, size, rel) in networked)
            {
                h = HashStr(p.Name, h);
                h = HashU64((ulong)off, h);
                h = HashU64((ulong)size, h);
                h = HashU64((ulong)rel, h);
                int cap = IsString(p.PropertyType) ? StringCapacity(p) : CapacityOf(p);
                h = HashU64((ulong)cap, h);
                h = HashU64((ulong)QuantizationOf(p), h);
                h = HashType(p.PropertyType, h, visited);
            }

            h = HashU64(_curTeleportHolder != null ? 1UL : 0UL, h);

            h = HashU64(0x52504353UL, h);
            int rpcId = 0;
            for (int i = 0; i < _curChain.Count; i++)
            {
                var ty = _curChain[i];
                if (!ty.HasMethods)
                    continue;
                foreach (var m in ty.Methods)
                {
                    if (m.IsStatic || !HasAttr(m, RpcAttrFullName))
                        continue;
                    h = HashU64((ulong)rpcId, h);
                    h = HashStr(m.Name, h);
                    h = HashU64((ulong)ReadRpcInfoForSchema(m), h);
                    h = HashRpcParams(m, skip: 0, h, visited);
                    rpcId++;
                }
            }

            h = HashU64((ulong)rpcId, h);
            return h == 0 ? 1UL : h;
        }

        private ulong ComputeStaticRpcSchema(List<(MethodDefinition m, int id, int info)> rpcs, uint key)
        {
            ulong h       = HashU64(key, FnvBasis64);
            var   visited = new HashSet<string>();
            h = HashU64((ulong)rpcs.Count, h);
            foreach (var (m, id, info) in rpcs)
            {
                h = HashU64((ulong)id, h);
                h = HashStr(m.Name, h);
                h = HashU64((ulong)info, h);
                h = HashRpcParams(m, skip: 1, h, visited);
            }

            return h == 0 ? 1UL : h;
        }

        private void OverrideSchemaHash(TypeDefinition t, ulong hash)
        {
            var existing = t.Methods.FirstOrDefault(x => x.Name == "get_SchemaHash");
            if (existing != null)
                t.Methods.Remove(existing);

            var m  = new MethodDefinition("get_SchemaHash",
                MethodAttributes.Public | MethodAttributes.ReuseSlot | MethodAttributes.HideBySig |
                MethodAttributes.Virtual | MethodAttributes.SpecialName,
                t.Module.TypeSystem.UInt64);
            var il = m.Body.GetILProcessor();
            il.Append(il.Create(OpCodes.Ldc_I8, unchecked((long)hash)));
            il.Append(il.Create(OpCodes.Ret));
            t.Methods.Add(m);
        }

        // 0 = neither, 1 = NetickBehaviour (or subclass), 2 = NetworkBehaviour (or subclass).
        // Short-circuits known roots above NetickBehaviour so MonoBehaviour/ScriptableObject/Object
        // subclasses never resolve UnityEngine.CoreModule or mscorlib.
        private int ClassifyBase(TypeReference b)
        {
            if (b == null)
                return 0;
            string fullName = b.FullName;
            if (fullName == NetworkBehaviourFullName)
                return 2;
            if (fullName == NetickBehaviourFullName)
                return 1;
            if (IsKnownNonNetickBase(fullName))
                return 0;
            if (_baseKind.TryGetValue(fullName, out int cached))
                return cached;
            var td   = b.Resolve();
            int kind = td != null && td.IsClass ? ClassifyBase(td.BaseType) : 0;
            _baseKind[fullName] = kind;
            return kind;
        }

        private static bool IsKnownNonNetickBase(string fullName)
            => fullName is "System.Object"
                        or "System.ValueType"
                        or "System.Enum"
                        or "System.Attribute"
                        or "System.Exception"
                        or "System.MulticastDelegate"
                        or "System.Delegate"
                        or "UnityEngine.MonoBehaviour"
                        or "UnityEngine.ScriptableObject"
                        or "UnityEngine.Behaviour"
                        or "UnityEngine.Component"
                        or "UnityEngine.Object";

        private bool IsNetworkBehaviour(TypeDefinition t) => t.IsClass && ClassifyBase(t.BaseType) == 2;

        private bool DerivesFromNetickBehaviour(TypeDefinition t) => t.IsClass && ClassifyBase(t.BaseType) >= 1;

        private static readonly Dictionary<string, int> CallbackBits = new()
        {
            ["NetworkFixedUpdate"]    = 1,
            ["NetworkUpdate"]         = 2,
            ["NetworkRender"]         = 4,
            ["GameEngineIntoNetcode"] = 8,
            ["NetcodeIntoGameEngine"] = 16,
        };

        // A method declared `new` hides the callback instead of overriding it, so it does not count. A base
        // that cannot be resolved leaves the runtime default, every callback.
        private static bool EmitCallbacks(TypeDefinition t)
        {
            if (t.HasMethods && t.Methods.Any(m => m.Name == "get_NetworkCallbacks"))
                return false;
            int            mask = 0;
            TypeDefinition c    = t;
            while (c.FullName != NetickBehaviourFullName && c.FullName != NetworkBehaviourFullName)
            {
                if (c.HasMethods)
                    foreach (MethodDefinition m in c.Methods)
                        if (m.IsVirtual && !m.IsNewSlot && !m.IsStatic && !m.HasParameters && CallbackBits.TryGetValue(m.Name, out int bit))
                            mask |= bit;
                c = c.BaseType?.Resolve();
                if (c == null)
                    return false;
            }

            OverrideConstInt(t, "get_NetworkCallbacks", mask);
            return true;
        }

        // A behaviour type's place in every loop callback: its most derived [ExecutionOrder], else one past
        // every [ExecuteAfter] type, else one below every [ExecuteBefore] type (those two are collected
        // from the type and its bases), else Unity's [DefaultExecutionOrder], inherited as Unity inherits
        // it, else 0. Ordering mistakes are compile errors. The editor adds Project Settings > Script
        // Execution Order, which lives where the weaver cannot see it (ExecutionOrderBaker).

        private readonly Dictionary<string, int> _orders    = new();
        private readonly HashSet<string>         _resolving = new();

        // The constant __netickExecutionOrder is for the editor, which lists types that have no instances.
        private bool EmitExecutionOrder(TypeDefinition t)
        {
            if (t.Methods.Any(m => m.Name == "get_NetworkExecutionOrder"))
                return false;
            int order = OrderOf(t);
            OverrideConstInt(t, "get_NetworkExecutionOrder", order);
            t.Fields.Add(new FieldDefinition(ExecutionOrderField, FieldAttributes.Private | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault,
                t.Module.TypeSystem.Int32)
            { Constant = order });
            return true;
        }

        // Types in other assemblies resolve the same way here as when their own assembly is woven.
        private int OrderOf(TypeDefinition type)
        {
            string key = type.Module.Assembly.Name.Name + "/" + type.FullName;
            if (_orders.TryGetValue(key, out int known))
                return known;
            if (!_resolving.Add(key))
            {
                _error($"{type.FullName} is ordered before or after itself through [ExecuteAfter] / [ExecuteBefore].");
                return 0;
            }

            CustomAttribute fixedOrder = null;
            for (TypeDefinition c = type; c != null && !IsKnownNonNetickBase(c.FullName) && fixedOrder == null; c = c.BaseType?.Resolve())
                fixedOrder = FindAttr(c, ExecutionOrderFullName);
            int order = 0;
            if (fixedOrder != null)
                order = (int)fixedOrder.ConstructorArguments[0].Value;
            else
            {
                long after = long.MinValue, before = long.MaxValue;
                for (TypeDefinition c = type; c != null && !IsKnownNonNetickBase(c.FullName); c = c.BaseType?.Resolve())
                {
                    if (!c.HasCustomAttributes)
                        continue;
                    foreach (CustomAttribute a in c.CustomAttributes)
                    {
                        bool isAfter = a.AttributeType.FullName == ExecuteAfterFullName;
                        if (!isAfter && a.AttributeType.FullName != ExecuteBeforeFullName)
                            continue;
                        TypeDefinition target = (a.ConstructorArguments[0].Value as TypeReference)?.Resolve();
                        if (target == null || target.FullName == type.FullName || !DerivesFromNetickBehaviour(target))
                        {
                            _error($"{type.FullName} names {target?.FullName ?? "null"} in [ExecuteAfter] / [ExecuteBefore]; it must be another behaviour type.");
                            continue;
                        }

                        if (isAfter)
                            after = Math.Max(after, (long)OrderOf(target) + 1);
                        else
                            before = Math.Min(before, (long)OrderOf(target) - 1);
                    }
                }

                if (after != long.MinValue && before != long.MaxValue && after > before)
                    _error($"{type.FullName} cannot run both after and before the types it names.");
                long resolved = after != long.MinValue ? after : before != long.MaxValue ? before : UnityOrderOf(type);
                order = (int)Math.Max(int.MinValue, Math.Min(int.MaxValue, resolved));
            }

            _resolving.Remove(key);
            _orders[key] = order;
            return order;
        }

        private static int UnityOrderOf(TypeDefinition type)
        {
            for (TypeDefinition c = type; c != null && !IsKnownNonNetickBase(c.FullName); c = c.BaseType?.Resolve())
            {
                var a = FindAttr(c, UnityOrderFullName);
                if (a != null)
                    return (int)a.ConstructorArguments[0].Value;
            }

            return 0;
        }

        private MethodReference BasePtrOf(int rel) => rel == 2 ? _getSooBasePtr : rel == 1 ? _getPrivBasePtr : _getStateBasePtr;

        // resolve a type by full name: prefer the module being woven (so weaving Netick.Unity
        // itself doesn't create a self-reference), then the expected owning assembly, else walk
        // remaining references, following type-forwarders (e.g. UnityEngine facade -> CoreModule).
        private TypeDefinition Resolve(ModuleDefinition module, string fullName)
        {
            if (_resolvedTypes.TryGetValue(fullName, out var cached))
                return cached;

            var local = module.GetType(fullName);
            if (local != null)
            {
                _resolvedTypes[fullName] = local;
                return local;
            }

            string preferred = PreferredAssemblyFor(fullName);
            if (preferred != null)
            {
                foreach (var ar in module.AssemblyReferences)
                    if (ar.Name == preferred && TryResolveIn(module, ar, fullName) is TypeDefinition hit)
                    {
                        _resolvedTypes[fullName] = hit;
                        return hit;
                    }
            }

            foreach (var ar in module.AssemblyReferences)
            {
                if (ar.Name == preferred)
                    continue;
                if (TryResolveIn(module, ar, fullName) is TypeDefinition hit)
                {
                    _resolvedTypes[fullName] = hit;
                    return hit;
                }
            }

            _resolvedTypes[fullName] = null;
            return null;
        }

        private static string PreferredAssemblyFor(string fullName)
        {
            if (fullName.StartsWith("Netick.Unity.", StringComparison.Ordinal))
                return "Netick.Unity";
            if (fullName.StartsWith("Netick.", StringComparison.Ordinal))
                return "Netick";
            if (fullName.StartsWith("UnityEngine.", StringComparison.Ordinal))
                return "UnityEngine.CoreModule";
            return null;
        }

        private static TypeDefinition TryResolveIn(ModuleDefinition module, AssemblyNameReference ar, string fullName)
        {
            AssemblyDefinition asm = null;
            try
            {
                asm = module.AssemblyResolver.Resolve(ar);
            }
            catch { }

            if (asm == null)
                return null;

            var t = asm.MainModule.GetType(fullName);
            if (t != null)
                return t;

            if (asm.MainModule.HasExportedTypes)
                foreach (var ex in asm.MainModule.ExportedTypes)
                    if (ex.FullName == fullName)
                    {
                        try
                        {
                            var r = ex.Resolve();
                            if (r != null)
                                return r;
                        }
                        catch { }
                    }

            return null;
        }

        // The one method of that name. An overloaded name must be looked up by its parameters: taking the
        // first declared would weave calls to whichever overload happens to come first.
        private static MethodDefinition Method(TypeDefinition t, string name)
        {
            MethodDefinition found = null;
            foreach (MethodDefinition m in t.Methods)
                if (m.Name == name)
                {
                    if (found != null)
                        throw new InvalidOperationException($"codegen: {t.FullName}.{name} is overloaded; look it up by its parameters.");
                    found = m;
                }

            return found ?? throw new InvalidOperationException($"codegen: {t.FullName}.{name} was not found.");
        }

        private static MethodDefinition Method(TypeDefinition t, string name, string firstParameter)
            => t.Methods.First(m => m.Name == name && m.Parameters.Count > 0 && m.Parameters[0].ParameterType.FullName == firstParameter);

        // Reference SerializeField through the module's UnityEngine facade; its CoreModule forwarder
        // may not be resolvable while weaving.
        private static MethodReference MakeSerializeFieldCtor(ModuleDefinition module)
        {
            var ue = module.AssemblyReferences.FirstOrDefault(a => a.Name == "UnityEngine.CoreModule")
                  ?? module.AssemblyReferences.FirstOrDefault(a => a.Name == "UnityEngine")
                  ?? module.AssemblyReferences.FirstOrDefault(a => a.Name.StartsWith("UnityEngine"));
            if (ue == null)
                return null;

            var sfType = new TypeReference("UnityEngine", "SerializeField", module, ue);
            var ctor   = new MethodReference(".ctor", module.TypeSystem.Void, sfType) { HasThis = true };
            return module.ImportReference(ctor);
        }

        private int WordSize(TypeReference t) => (SizeOf(t) + 3) / 4;

        // State holds a NetworkObjectRef or a NetworkBehaviourRef; the accessors resolve it. The backing
        // field stays as the value assigned in the inspector, written to state when the object spawns.

        private int RefKind(TypeReference t)
        {
            if (t.IsValueType || t.IsArray || t is GenericParameter || t is PointerType || t is ByReferenceType)
                return 0;
            if (t.FullName == NetworkObjectFullName)
                return 1;
            if (t.FullName == NetworkBehaviourFullName)
                return 2;
            var td = t.Resolve();
            return td != null && IsNetworkBehaviour(td) ? 2 : 0;
        }

        private TypeReference StateType(ModuleDefinition module, PropertyDefinition p)
        {
            if (IsString(p.PropertyType))
            {
                string name = $"NetworkString{StringCapacity(p)}";   // named, for the handler check, where the module does not reference Netick
                return Resolve(module, "Netick." + name) is TypeDefinition held ? module.ImportReference(held) : new TypeReference("Netick", name, module, module);
            }

            int reference = RefKind(p.PropertyType);
            if (reference == 0)
                return module.ImportReference(p.PropertyType);
            if (reference == 1)
                return _objRefType;
            var typed = new GenericInstanceType(module.ImportReference(_behRefDef));
            typed.GenericArguments.Add(module.ImportReference(p.PropertyType));
            return typed;
        }

        private void EmitReference(TypeDefinition t, PropertyDefinition p, FieldDefinition backing, int offset, int rel, int reference)
        {
            var module = t.Module;
            var cache  = new FieldDefinition($"<{p.Name}>k__Ref", FieldAttributes.Private | FieldAttributes.NotSerialized, _refCacheType);
            var type   = module.ImportReference(p.PropertyType);
            t.Fields.Add(cache);

            p.GetMethod.ImplAttributes |= MethodImplAttributes.AggressiveInlining;
            var body = p.GetMethod.Body;
            var il   = body.GetILProcessor();
            body.Instructions.Clear();
            body.Variables.Clear();
            body.ExceptionHandlers.Clear();
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldc_I4, offset * 4));
            il.Append(il.Create(OpCodes.Ldc_I4, rel));
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldfld, backing));
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldflda, cache));
            il.Append(il.Create(OpCodes.Call, reference == 1 ? _getObjRef : MakeGeneric(_getBehRef, type)));
            il.Append(il.Create(OpCodes.Ret));

            p.SetMethod.ImplAttributes |= MethodImplAttributes.AggressiveInlining;
            body                       = p.SetMethod.Body;
            il                         = body.GetILProcessor();
            body.Instructions.Clear();
            body.Variables.Clear();
            body.ExceptionHandlers.Clear();
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldc_I4, offset * 4));
            il.Append(il.Create(OpCodes.Ldc_I4, rel));
            il.Append(il.Create(OpCodes.Ldarg_1));
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldflda, backing));
            il.Append(il.Create(OpCodes.Call, reference == 1 ? _setObjRef : MakeGeneric(_setBehRef, type)));
            il.Append(il.Create(OpCodes.Ret));
        }

        // State holds the NetworkString of its capacity, 32 if none is given; the accessors convert. The getter keeps the
        // string it last made and makes another only when the text has changed.

        private static readonly int[] StringCapacities = { 8, 16, 32, 64, 128, 256 };

        private static int StringCapacity(PropertyDefinition p) => CapacityOf(p) == 0 ? 32 : CapacityOf(p);

        private void EmitString(TypeDefinition t, PropertyDefinition p, FieldDefinition backing, int offset, int rel)
        {
            var cache = new FieldDefinition($"<{p.Name}>k__String", FieldAttributes.Private | FieldAttributes.NotSerialized, t.Module.TypeSystem.String);
            t.Fields.Add(cache);
            int capacity = StringCapacity(p);

            p.GetMethod.ImplAttributes |= MethodImplAttributes.AggressiveInlining;
            var body = p.GetMethod.Body;
            var il   = body.GetILProcessor();
            body.Instructions.Clear();
            body.Variables.Clear();
            body.ExceptionHandlers.Clear();
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldc_I4, offset * 4));
            il.Append(il.Create(OpCodes.Ldc_I4, rel));
            il.Append(il.Create(OpCodes.Ldc_I4, capacity));
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldfld, backing));
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldflda, cache));
            il.Append(il.Create(OpCodes.Call, _getStr));
            il.Append(il.Create(OpCodes.Ret));

            p.SetMethod.ImplAttributes |= MethodImplAttributes.AggressiveInlining;
            body                       = p.SetMethod.Body;
            il                         = body.GetILProcessor();
            body.Instructions.Clear();
            body.Variables.Clear();
            body.ExceptionHandlers.Clear();
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldc_I4, offset * 4));
            il.Append(il.Create(OpCodes.Ldc_I4, rel));
            il.Append(il.Create(OpCodes.Ldc_I4, capacity));
            il.Append(il.Create(OpCodes.Ldarg_1));
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldflda, backing));
            il.Append(il.Create(OpCodes.Call, _setStr));
            il.Append(il.Create(OpCodes.Ret));
        }

        // A member quantizes like a behaviour's property: its field holds the words the value encodes to, so the
        // struct keeps its size and replicates whole. The field becomes an int, followed by one int per further word, so the
        // struct's own equality compares words. A type that is not quantized stays as it is.

        private bool QuantizeMember(TypeDefinition s, PropertyDefinition p)
        {
            var backing = s.Fields.FirstOrDefault(f => f.Name == $"<{p.Name}>k__BackingField" && !f.IsStatic);
            if (backing == null || p.GetMethod == null || p.SetMethod == null)
            {
                _error($"{p.FullName}: inside a struct, [Networked] goes on an auto-property {{ get; set; }}, or declares an array: " +
                       $"[Networked(capacity: n)] public Span<T> {p.Name} => default;");
                return false;
            }

            if (CapacityOf(p) > 0 || DeclaredRelevancy(p) != 0)
            {
                _error($"{p.FullName}: a member of a struct takes only a precision; the struct replicates whole.");
                return false;
            }

            Comp comp = ResolveComp(p);
            if (!comp.On)
                return false;
            if (s.HasGenericParameters || s.IsExplicitLayout || s.IsAutoLayout)
            {
                _error($"{p.FullName}: [Networked] cannot quantize a member of a struct that is generic or has an explicit or auto layout.");
                return false;
            }

            foreach (var m in s.Methods)
                if (m != p.GetMethod && m != p.SetMethod && m.HasBody && !Redirect(s, m, backing, p))
                    return false;
            int words = SizeOf(p.PropertyType) / 4, at = s.Fields.IndexOf(backing);
            backing.FieldType = s.Module.TypeSystem.Int32;
            for (int k = 1; k < words; k++)
                s.Fields.Insert(at + k, new FieldDefinition($"<{p.Name}>k__Word{k}", FieldAttributes.Private, s.Module.TypeSystem.Int32));
            EmitPacked(p.GetMethod, backing, comp, get: true);
            EmitPacked(p.SetMethod, backing, comp, get: false);
            return true;
        }

        private bool Redirect(TypeDefinition s, MethodDefinition m, FieldDefinition backing, PropertyDefinition p)
        {
            var il = m.Body.GetILProcessor();
            foreach (var i in m.Body.Instructions.ToArray())
            {
                if (i.Operand is not FieldReference f || f.Resolve() != backing)
                    continue;
                if (i.OpCode == OpCodes.Ldflda)
                {
                    _error($"{m.FullName} takes the address of {p.Name}, whose field [Networked] quantizes: use the property.");
                    return false;
                }

                if (i.OpCode == OpCodes.Stfld)
                {
                    (i.OpCode, i.Operand) = (OpCodes.Call, p.SetMethod);
                    continue;
                }

                // Calling the getter needs S& on the stack, whereas ldfld also accepts S by value (e.g. record struct Equals).
                if (NeedsAddressForGet(m, i, out Instruction prev, out ParameterDefinition arg, out VariableDefinition loc))
                {
                    if (arg != null)
                        (prev.OpCode, prev.Operand) = (OpCodes.Ldarga, arg);
                    else if (loc != null)
                        (prev.OpCode, prev.Operand) = (OpCodes.Ldloca, loc);
                    else
                    {
                        var tmp = new VariableDefinition(s);
                        m.Body.InitLocals = true;
                        m.Body.Variables.Add(tmp);
                        (i.OpCode, i.Operand) = (OpCodes.Stloc, tmp);
                        var ld = il.Create(OpCodes.Ldloca, tmp);
                        il.InsertAfter(i, ld);
                        il.InsertAfter(ld, il.Create(OpCodes.Call, p.GetMethod));
                        continue;
                    }
                }

                (i.OpCode, i.Operand) = (OpCodes.Call, p.GetMethod);
            }

            return true;
        }

        private static bool NeedsAddressForGet(MethodDefinition m, Instruction ldfld, out Instruction prev, out ParameterDefinition arg, out VariableDefinition loc)
        {
            prev = ldfld.Previous;
            arg  = null;
            loc  = null;
            if (prev == null)
                return true;
            Code c = prev.OpCode.Code;
            if (c is Code.Ldarga or Code.Ldarga_S or Code.Ldloca or Code.Ldloca_S or Code.Ldflda or Code.Ldelema or Code.Conv_U or Code.Conv_I)
                return false;
            if (c == Code.Ldarg_0 && m.HasThis)
                return false;
            int argIndex = c switch
            {
                Code.Ldarg_0 => 0,
                Code.Ldarg_1 => 1,
                Code.Ldarg_2 => 2,
                Code.Ldarg_3 => 3,
                _ => -1,
            };
            if (argIndex >= 0 || c is Code.Ldarg or Code.Ldarg_S)
            {
                ParameterDefinition pd = argIndex >= 0
                    ? m.Parameters[m.HasThis ? argIndex - 1 : argIndex]
                    : (ParameterDefinition)prev.Operand;
                if (pd.ParameterType.IsByReference)
                    return false;
                arg = pd;
                return true;
            }

            int locIndex = c switch
            {
                Code.Ldloc_0 => 0,
                Code.Ldloc_1 => 1,
                Code.Ldloc_2 => 2,
                Code.Ldloc_3 => 3,
                _ => -1,
            };
            if (locIndex >= 0 || c is Code.Ldloc or Code.Ldloc_S)
            {
                VariableDefinition vd = locIndex >= 0 ? m.Body.Variables[locIndex] : (VariableDefinition)prev.Operand;
                if (vd.VariableType.IsByReference)
                    return false;
                loc = vd;
                return true;
            }

            return true;
        }

        private void EmitPacked(MethodDefinition m, FieldReference backing, Comp comp, bool get)
        {
            var body = m.Body;
            body.Instructions.Clear();
            body.Variables.Clear();
            body.ExceptionHandlers.Clear();
            var pin = new VariableDefinition(new PinnedType(new ByReferenceType(backing.FieldType)));
            body.InitLocals = true;
            body.Variables.Add(pin);
            var il = body.GetILProcessor();
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldflda, backing));
            il.Append(il.Create(OpCodes.Stloc, pin));
            il.Append(il.Create(OpCodes.Ldloc, pin));
            il.Append(il.Create(OpCodes.Conv_U));
            if (get && comp.IsFloat)
            {
                il.Append(il.Create(OpCodes.Ldind_I4));
                il.Append(il.Create(OpCodes.Ldc_I4, comp.Q));
                il.Append(il.Create(OpCodes.Call, _decFloat));
            }
            else if (get)
            {
                il.Append(il.Create(OpCodes.Ldc_I4, comp.Q));
                il.Append(il.Create(OpCodes.Call, comp.Read));
            }
            else if (comp.IsFloat)
            {
                il.Append(il.Create(OpCodes.Ldarg_1));
                il.Append(il.Create(OpCodes.Ldc_I4, comp.Q));
                il.Append(il.Create(OpCodes.Call, _encFloat));
                il.Append(il.Create(OpCodes.Stind_I4));
            }
            else
            {
                il.Append(il.Create(OpCodes.Ldarg_1));
                il.Append(il.Create(OpCodes.Ldc_I4, comp.Q));
                il.Append(il.Create(OpCodes.Call, comp.Write));
            }

            il.Append(il.Create(OpCodes.Ret));
        }

        // The struct gains storage for that many elements, shaped as a C# fixed buffer, and the getter
        // returns a span over it. The struct stays a plain value: it copies, compares and replicates whole.

        private const int MaxArrayBytes = 1 << 20;

        private static string StorageName(PropertyDefinition p) => $"<{p.Name}>k__Array";

        private bool ProcessStruct(TypeDefinition s)
        {
            bool did = false;
            foreach (var p in s.Properties.Where(IsNetworked).ToList())
            {
                if (!IsSpan(p.PropertyType, out var elem))
                {
                    did |= QuantizeMember(s, p);
                    continue;
                }

                if (s.Fields.Any(f => f.Name == StorageName(p)))
                    continue;
                if (p.GetMethod == null || p.SetMethod != null || p.GetMethod.IsStatic || !p.GetMethod.HasBody)
                {
                    _error($"{p.FullName}: an array in a struct is a get-only instance property: public Span<T> {p.Name} => default;");
                    continue;
                }

                int capacity = CapacityOf(p);
                if (capacity <= 0)
                {
                    _error($"{p.FullName}: an array needs its capacity, e.g. [Networked(capacity: 16)].");
                    continue;
                }

                if (s.HasGenericParameters || s.IsExplicitLayout || s.IsAutoLayout)
                {
                    _error($"{p.FullName}: an array cannot be added to a struct that is generic or has an explicit or auto layout.");
                    continue;
                }

                if (Unfit(elem) is string unfit)
                {
                    _error($"{p.FullName}: an array holds plain values only; {unfit}.");
                    continue;
                }

                long bytes = (long)capacity * SizeOf(elem);
                if (bytes > MaxArrayBytes)
                {
                    _error($"{p.FullName}: {capacity} elements of {elem.FullName} take {bytes} bytes; an array in a struct is limited to {MaxArrayBytes}.");
                    continue;
                }

                var create = CreateSpan(s.Module, (GenericInstanceType)p.PropertyType, elem);
                if (create == null)
                {
                    _error($"{p.FullName}: System.Runtime.InteropServices.MemoryMarshal.CreateSpan was not found.");
                    continue;
                }

                EmitArray(s, p, elem, capacity, (int)bytes, create);
                did = true;
            }

            return did;
        }

        private static void EmitArray(TypeDefinition s, PropertyDefinition p, TypeReference elem, int capacity, int bytes, MethodReference create)
        {
            var module  = s.Module;
            var core    = ((GenericInstanceType)p.PropertyType).ElementType.Scope;
            var buffer  = new TypeDefinition("", $"<{p.Name}>e__FixedBuffer",
                TypeAttributes.NestedPublic | TypeAttributes.Sealed | TypeAttributes.SequentialLayout | TypeAttributes.AnsiClass | TypeAttributes.BeforeFieldInit,
                s.BaseType)
            { PackingSize = 0, ClassSize = bytes };
            var first   = new FieldDefinition("FixedElementField", FieldAttributes.Public, elem);
            var storage = new FieldDefinition(StorageName(p), FieldAttributes.Private, buffer);
            buffer.Fields.Add(first);
            s.NestedTypes.Add(buffer);
            s.Fields.Add(storage);

            // [FixedBuffer(typeof(T), n)], as the compiler marks a fixed buffer: it tells a reader of the
            // struct that the field is n elements, not one.
            var type   = new TypeReference("System", "Type", module, core);
            var marked = new MethodReference(".ctor", module.TypeSystem.Void, new TypeReference("System.Runtime.CompilerServices", "FixedBufferAttribute", module, core)) { HasThis = true };
            marked.Parameters.Add(new ParameterDefinition(type));
            marked.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
            var attribute = new CustomAttribute(marked);
            attribute.ConstructorArguments.Add(new CustomAttributeArgument(type, elem));
            attribute.ConstructorArguments.Add(new CustomAttributeArgument(module.TypeSystem.Int32, capacity));
            storage.CustomAttributes.Add(attribute);

            p.GetMethod.ImplAttributes |= MethodImplAttributes.AggressiveInlining;
            var body = p.GetMethod.Body;
            var il   = body.GetILProcessor();
            body.Instructions.Clear();
            body.Variables.Clear();
            body.ExceptionHandlers.Clear();
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldflda, storage));
            il.Append(il.Create(OpCodes.Ldflda, first));
            il.Append(il.Create(OpCodes.Ldc_I4, capacity));
            il.Append(il.Create(OpCodes.Call, create));
            il.Append(il.Create(OpCodes.Ret));
        }

        // MemoryMarshal.CreateSpan<T>(ref T, int) on `elem`, referenced through whatever the assembly
        // already takes Span from; null when that has no such method.
        private static MethodReference CreateSpan(ModuleDefinition module, GenericInstanceType span, TypeReference elem)
        {
            var marshal = new TypeReference("System.Runtime.InteropServices", "MemoryMarshal", module, span.ElementType.Scope);
            var open    = new MethodReference("CreateSpan", module.TypeSystem.Void, marshal);
            var t       = new GenericParameter("T", open);
            var result  = new GenericInstanceType(span.ElementType);
            open.GenericParameters.Add(t);
            result.GenericArguments.Add(t);
            open.ReturnType = result;
            open.Parameters.Add(new ParameterDefinition(new ByReferenceType(t)));
            open.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
            MethodDefinition found = null;
            try
            {
                found = marshal.Resolve()?.Methods.FirstOrDefault(m => m.Name == "CreateSpan" && m.Parameters.Count == 2 && m.Parameters[0].ParameterType.IsByReference);
            }
            catch { }

            if (found == null)
                return null;
            var call = new GenericInstanceMethod(open);
            call.GenericArguments.Add(elem);
            return call;
        }

        /// <summary>The arrays a struct declares whose storage is not among its fields: the struct was
        /// read before its own weave. They follow its fields, in the order declared.</summary>
        private static IEnumerable<(TypeReference elem, int capacity)> PendingArrays(TypeDefinition s)
        {
            if (!s.HasProperties)
                yield break;
            foreach (var p in s.Properties)
                if (IsNetworked(p) && IsSpan(p.PropertyType, out var elem) && CapacityOf(p) > 0 && elem.IsValueType
                    && !s.Fields.Any(f => f.Name == StorageName(p)))
                    yield return (elem, CapacityOf(p));
        }

        private static CustomAttribute CollectionLayout(TypeReference type)
        {
            if (!(type is GenericInstanceType))
                return null;
            var td = type.Resolve();
            return td != null ? FindAttr(td, CollectionAttrFullName) : null;
        }

        private static int CapacityOf(PropertyDefinition p)
        {
            var a = p.CustomAttributes.First(x => x.AttributeType.FullName == NetworkedAttrFullName);
            return a.ConstructorArguments.Count > 2 && a.ConstructorArguments[2].Value is int n ? Math.Max(0, n) : 0;
        }

        private int PropertyWords(PropertyDefinition p)
        {
            var layout = CollectionLayout(p.PropertyType);
            if (IsSpan(p.PropertyType, out _))
                return 1;
            int reference = RefKind(p.PropertyType);
            if (reference != 0)
                return reference == 1 ? 3 : 4;        // NetworkObjectRef, NetworkBehaviourRef
            if (IsString(p.PropertyType))
                return 1 + 3 * StringCapacity(p) / 4; // the NetworkString of its capacity: a byte count, 3 bytes a character
            if (layout == null)
                return WordSize(p.PropertyType);
            int entry = (int)layout.ConstructorArguments[1].Value;
            foreach (var argument in ((GenericInstanceType)p.PropertyType).GenericArguments)
                entry += WordSize(argument);
            long words = (int)layout.ConstructorArguments[0].Value + (long)CapacityOf(p) * entry;
            if (words > int.MaxValue / 4)
            {
                _error($"{p.FullName}: a capacity of {CapacityOf(p)} is too large.");
                return 1;
            }

            return (int)words;
        }

        private static MethodReference OnConstructed(ModuleDefinition module, MethodDefinition method, TypeReference constructed)
        {
            var open      = module.ImportReference(method);
            var reference = new MethodReference(open.Name, open.ReturnType, constructed)
            {
                HasThis           = open.HasThis,
                ExplicitThis      = open.ExplicitThis,
                CallingConvention = open.CallingConvention,
            };
            foreach (var parameter in open.Parameters)
                reference.Parameters.Add(new ParameterDefinition(parameter.ParameterType));
            return reference;
        }

        private FieldDefinition EmitCollectionGetter(TypeDefinition t, PropertyDefinition p, int offset, int rel)
        {
            var module  = t.Module;
            var view    = (GenericInstanceType)p.PropertyType;
            var backing = t.Fields.FirstOrDefault(f => f.Name == $"<{p.Name}>k__BackingField");
            if (p.GetMethod == null || p.SetMethod != null || backing == null)
            {
                _error($"{p.FullName}: a [Networked] collection must be a get-only auto-property ({{ get; }}).");
                return null;
            }

            if (CapacityOf(p) <= 0)
            {
                _error($"{p.FullName}: a [Networked] collection needs its capacity, e.g. [Networked(capacity: 16)].");
                return null;
            }

            string kind     = view.ElementType.Name.Substring("Network".Length);
            string name     = "Get" + kind.Substring(0, kind.IndexOf('`'));
            var    accessor = Resolve(module, NetworkBehaviourFullName)?.Methods.FirstOrDefault(m => m.Name == name && m.HasGenericParameters);
            if (accessor == null)
            {
                _error($"{p.FullName}: NetworkBehaviour has no {name} for {view.ElementType.Name}.");
                return null;
            }

            bool array = name == "GetArray";
            foreach (var method in t.Methods)
                if (!array && method != p.GetMethod && method.HasBody
                    && method.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Resolve() == backing))
                {
                    _error($"{p.FullName}: a [Networked] collection cannot be assigned or given an initializer; it is a view of state. " +
                           "Only a NetworkArray takes starting values.");
                    return null;
                }

            CollectionQuantization(p, out int q, out int format0, out int format1);
            var call = new GenericInstanceMethod(module.ImportReference(accessor));
            foreach (var argument in view.GenericArguments)
                call.GenericArguments.Add(module.ImportReference(argument));

            p.GetMethod.ImplAttributes |= MethodImplAttributes.AggressiveInlining;
            var body = p.GetMethod.Body;
            var il   = body.GetILProcessor();
            body.Instructions.Clear();
            body.Variables.Clear();
            body.ExceptionHandlers.Clear();
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldc_I4, offset * 4));
            il.Append(il.Create(OpCodes.Ldc_I4, CapacityOf(p)));
            il.Append(il.Create(OpCodes.Ldc_I4, rel));
            il.Append(il.Create(OpCodes.Ldc_I4, q));
            il.Append(il.Create(OpCodes.Ldc_I4, format0));
            if (view.GenericArguments.Count > 1)
                il.Append(il.Create(OpCodes.Ldc_I4, format1));
            il.Append(il.Create(OpCodes.Call, call));
            il.Append(il.Create(OpCodes.Ret));
            if (!array)
            {
                t.Fields.Remove(backing);   // the view is made on each read; nothing is stored in the behaviour
                return null;
            }

            HoldStartingValues(t, view, backing);
            return backing;
        }

        private void HoldStartingValues(TypeDefinition t, GenericInstanceType view, FieldDefinition backing)
        {
            var module = t.Module;
            var values = OnConstructed(module, view.Resolve().Methods.First(m => m.Name == "StartingValues"), module.ImportReference(view));
            backing.FieldType  = new ArrayType(module.ImportReference(view.GenericArguments[0]));
            backing.IsInitOnly = false;   // a read-only field is not serialized
            backing.CustomAttributes.Add(new CustomAttribute(_serializeFieldCtor));

            foreach (var method in t.Methods.Where(m => m.HasBody))
            {
                var il = method.Body.GetILProcessor();
                foreach (var i in method.Body.Instructions.Where(i => i.OpCode == OpCodes.Stfld && i.Operand is FieldReference f && f.Resolve() == backing).ToList())
                {
                    i.OpCode  = OpCodes.Call;         // in place, so a branch to the store reaches it
                    i.Operand = values;
                    il.InsertAfter(i, il.Create(OpCodes.Stfld, backing));
                }
            }
        }

        // The handler of a collection property is handed two read-only views, over the words last
        // shown and the words that differ. They live in this method's locals, which is as long as
        // the handler runs.
        private MethodDefinition EmitCollectionOnChangedTrampoline(TypeDefinition t, PropertyDefinition p, MethodDefinition handler)
        {
            var module = t.Module;
            var nbRef  = module.ImportReference(Resolve(module, NetworkBehaviourFullName));
            var intPtr = new PointerType(module.TypeSystem.Int32);
            var view   = module.ImportReference(p.PropertyType);

            var name = $"__netickOnChanged_{p.Name}";
            var old  = t.Methods.FirstOrDefault(m => m.Name == name);
            if (old != null)
                t.Methods.Remove(old);

            var m2 = new MethodDefinition(name,
                MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig,
                module.TypeSystem.Void);
            m2.Parameters.Add(new ParameterDefinition("b", ParameterAttributes.None, nbRef));
            m2.Parameters.Add(new ParameterDefinition("prev", ParameterAttributes.None, intPtr));
            m2.Parameters.Add(new ParameterDefinition("cur", ParameterAttributes.None, intPtr));
            m2.Parameters.Add(new ParameterDefinition("catchingUp", ParameterAttributes.None, module.TypeSystem.Boolean));
            m2.Body.InitLocals = true;
            m2.Body.Variables.Add(new VariableDefinition(view));
            m2.Body.Variables.Add(new VariableDefinition(view));

            var readOnly = OnConstructed(module, p.PropertyType.Resolve().Methods.First(m => m.Name == "ReadOnly"), view);
            var data     = new GenericInstanceType(module.ImportReference(_onChangedDataDef));
            data.GenericArguments.Add(view);
            var dataCtor = new MethodReference(".ctor", module.TypeSystem.Void, data) { HasThis = true };
            dataCtor.Parameters.Add(new ParameterDefinition(intPtr));
            dataCtor.Parameters.Add(new ParameterDefinition(intPtr));
            dataCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
            dataCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));

            CollectionQuantization(p, out int q, out int format0, out int format1);
            bool hasTwoArgs = ((GenericInstanceType)p.PropertyType).GenericArguments.Count > 1;
            var  il         = m2.Body.GetILProcessor();
            for (int i = 0; i < 2; i++)
            {
                il.Append(il.Create(i == 0 ? OpCodes.Ldarg_1 : OpCodes.Ldarg_2));
                il.Append(il.Create(OpCodes.Ldc_I4, CapacityOf(p)));
                il.Append(il.Create(OpCodes.Ldc_I4, q));
                il.Append(il.Create(OpCodes.Ldc_I4, format0));
                if (hasTwoArgs)
                    il.Append(il.Create(OpCodes.Ldc_I4, format1));
                il.Append(il.Create(OpCodes.Call, readOnly));
                il.Append(il.Create(i == 0 ? OpCodes.Stloc_0 : OpCodes.Stloc_1));
            }

            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Castclass, t));
            il.Append(il.Create(OpCodes.Ldloca_S, m2.Body.Variables[0]));
            il.Append(il.Create(OpCodes.Conv_U));
            il.Append(il.Create(OpCodes.Ldloca_S, m2.Body.Variables[1]));
            il.Append(il.Create(OpCodes.Conv_U));
            il.Append(il.Create(OpCodes.Ldc_I4_0));
            il.Append(il.Create(OpCodes.Ldarg_3));
            il.Append(il.Create(OpCodes.Newobj, module.ImportReference(dataCtor)));
            il.Append(il.Create(OpCodes.Callvirt, module.ImportReference(handler)));
            il.Append(il.Create(OpCodes.Ret));
            t.Methods.Add(m2);
            return m2;
        }

        // Type sizing and alignment for unmanaged structs, enums and primitives.

        private static readonly Dictionary<string, int> _primitives = new Dictionary<string, int>
        {
            {"Byte",1},{"SByte",1},{"Boolean",1},{"Int16",2},{"UInt16",2},{"Char",2},
            {"Int32",4},{"UInt32",4},{"Single",4},{"Int64",8},{"UInt64",8},{"Double",8},
            {"IntPtr",8},{"UIntPtr",8},
        };

        private readonly HashSet<string> _sizing  = new HashSet<string>(), _aligning = new HashSet<string>(), _selfHolding = new HashSet<string>();
        private readonly HashSet<string> _fitting = new HashSet<string>();

        private int SizeOf(TypeReference type)
        {
            if (!type.IsValueType || type.IsArray)
                return 4;

            if (type.Namespace == "System" && _primitives.TryGetValue(type.Name, out int s))
                return s;

            if (_sizeCache.TryGetValue(type.FullName, out int cached))
                return cached;

            var td = type.Resolve();
            if (td == null)
                return 4;
            int size = td.IsEnum ? SizeOfEnum(td) : SizeOfStruct(type);
            if (_selfHolding.Count == 0 && _sizing.Count == 0)
                _sizeCache[type.FullName] = size;
            return size;
        }

        private int SizeOfEnum(TypeDefinition t)
        {
            foreach (var f in t.Fields)
                if (!f.IsStatic)
                    return SizeOf(f.FieldType);
            return 4;
        }

        private static TypeReference Close(TypeReference t, GenericInstanceType context)
        {
            if (context == null)
                return t;
            if (t is GenericParameter p && p.Type == GenericParameterType.Type)
                return context.GenericArguments[p.Position];
            if (t is GenericInstanceType g)
            {
                var closed = new GenericInstanceType(g.ElementType);
                foreach (var argument in g.GenericArguments)
                    closed.GenericArguments.Add(Close(argument, context));
                return closed;
            }

            return t;
        }

        /// <summary>The alignment of a value type: a primitive's own size up to 8, a struct's widest
        /// field, capped by its pack. A nested struct is placed by this, not by its size.</summary>
        private int AlignOf(TypeReference type)
        {
            if (type.Namespace == "System" && _primitives.TryGetValue(type.Name, out int s))
                return Math.Min(8, s);
            if (_alignCache.TryGetValue(type.FullName, out int cached))
                return cached;
            var td = type.Resolve();
            if (td == null || type is PointerType)
                return 8;
            if (td.IsEnum)
            {
                int enumAlign = Math.Min(8, SizeOfEnum(td));
                _alignCache[type.FullName] = enumAlign;
                return enumAlign;
            }

            if (!_aligning.Add(type.FullName))
                return 1;
            int align = 1;
            foreach (var f in td.Fields)
                if (!f.IsStatic)
                    align = Math.Max(align, AlignOf(Close(f.FieldType, type as GenericInstanceType)));
            foreach (var (elem, _) in PendingArrays(td))
                align = Math.Max(align, AlignOf(elem));
            _aligning.Remove(type.FullName);
            int result = td.PackingSize > 0 ? Math.Min(align, td.PackingSize) : align;
            if (_selfHolding.Count == 0 && _aligning.Count == 0)
                _alignCache[type.FullName] = result;
            return result;
        }

        private int SizeOfStruct(TypeReference typeRef)
        {
            var type = typeRef.Resolve();
            if (type == null)
                return 4;

            long full = 0, structAlign = AlignOf(typeRef);
            if (!_sizing.Add(typeRef.FullName))
            {
                if (_selfHolding.Add(type.FullName))
                    _error($"{type.FullName}: a struct cannot hold itself, in an array or otherwise.");
                return 4;
            }

            foreach (var f in type.Fields)
            {
                if (f.IsStatic)
                    continue;
                var  field = Close(f.FieldType, typeRef as GenericInstanceType);
                int  size  = SizeOf(field);
                long align = Math.Min(AlignOf(field), structAlign);
                if (type.IsExplicitLayout)
                {
                    full = Math.Max(full, f.Offset + size);   // [FieldOffset]: fields may overlap or leave gaps
                    continue;
                }

                if (full % align != 0)
                    full += align - (full % align);
                full += size;
            }

            foreach (var (elem, capacity) in PendingArrays(type))
            {
                long align = Math.Min(AlignOf(elem), structAlign);
                if (full % align != 0)
                    full += align - (full % align);
                full += (long)capacity * SizeOf(elem);
            }

            _sizing.Remove(typeRef.FullName);
            if (full % structAlign != 0)
                full += structAlign - (full % structAlign);
            // A declared size (StructLayout Size, or the type behind a fixed buffer) is the real one.
            if (type.ClassSize > full)
                full = type.ClassSize;
            return full == 0 ? 1 : (int)full;
        }

        // Indirect load/store helpers for unmanaged value types and enums.

        private static void EmitLdind(ILProcessor il, TypeReference item)
        {
            var r = item.Resolve();
            if (r != null && r.IsEnum)
            {
                EmitLdind(il, r.GetEnumUnderlyingType());
                return;
            }

            if (item.IsValueType && !(item.Namespace == "System" && _primitives.ContainsKey(item.Name)))
            {
                il.Append(il.Create(OpCodes.Ldobj, item));
                return;
            }

            switch (item.Name)
            {
                case "Single":
                    il.Append(il.Create(OpCodes.Ldind_R4));
                    break;
                case "Double":
                    il.Append(il.Create(OpCodes.Ldind_R8));
                    break;
                case "Boolean":
                    il.Append(il.Create(OpCodes.Ldind_U1));
                    break;
                case "Byte":
                    il.Append(il.Create(OpCodes.Ldind_U1));
                    break;
                case "SByte":
                    il.Append(il.Create(OpCodes.Ldind_I1));
                    break;
                case "Int16":
                    il.Append(il.Create(OpCodes.Ldind_I2));
                    break;
                case "UInt16":
                    il.Append(il.Create(OpCodes.Ldind_U2));
                    break;
                case "Int32":
                    il.Append(il.Create(OpCodes.Ldind_I4));
                    break;
                case "UInt32":
                    il.Append(il.Create(OpCodes.Ldind_U4));
                    break;
                case "Int64":
                case "UInt64":
                    il.Append(il.Create(OpCodes.Ldind_I8));
                    break;
                case "Char":
                    il.Append(il.Create(OpCodes.Ldind_U2));
                    break;
                case "IntPtr":
                case "UIntPtr":
                    il.Append(il.Create(OpCodes.Ldind_I));
                    break;
                default:
                    il.Append(il.Create(OpCodes.Ldind_I4));
                    break;
            }
        }

        private static void EmitStind(ILProcessor il, TypeReference item)
        {
            var r = item.Resolve();
            if (r != null && r.IsEnum)
            {
                EmitStind(il, r.GetEnumUnderlyingType());
                return;
            }

            if (item.IsValueType && !(item.Namespace == "System" && _primitives.ContainsKey(item.Name)))
            {
                il.Append(il.Create(OpCodes.Stobj, item));
                return;
            }

            switch (item.Name)
            {
                case "Single":
                    il.Append(il.Create(OpCodes.Stind_R4));
                    break;
                case "Double":
                    il.Append(il.Create(OpCodes.Stind_R8));
                    break;
                case "Boolean":
                case "Byte":
                case "SByte":
                    il.Append(il.Create(OpCodes.Stind_I1));
                    break;
                case "Int16":
                case "UInt16":
                    il.Append(il.Create(OpCodes.Stind_I2));
                    break;
                case "Int32":
                case "UInt32":
                    il.Append(il.Create(OpCodes.Stind_I4));
                    break;
                case "Int64":
                case "UInt64":
                    il.Append(il.Create(OpCodes.Stind_I8));
                    break;
                case "Char":
                    il.Append(il.Create(OpCodes.Stind_I2));
                    break;
                case "IntPtr":
                case "UIntPtr":
                    il.Append(il.Create(OpCodes.Stind_I));
                    break;
                default:
                    il.Append(il.Create(OpCodes.Stind_I4));
                    break;
            }
        }
    }
}
