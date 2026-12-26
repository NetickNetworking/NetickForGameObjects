using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Netick.Unity
{
    /// <summary>The base of networked components: a <see cref="NetickBehaviour"/> with networked state ([Networked]
    /// properties), input and RPCs.</summary>
    public abstract class NetworkBehaviour : NetickBehaviour
    {
        // Its state is a contiguous slice of its object's, plus an optional input-owner-only slice after all shared
        // state.

        // The state slice, resolved while bound (spawn through the despawn callbacks) and dropped at bind and release, so a recycled behaviour
        // never reaches a prior entity's memory.
        private unsafe int* _stateBase;
        private bool        _writingDefaults;
        private int         _networkedBytes = -1;

        private UnboundCollections _unbound;

        internal int StateOffsetWords;
        internal int InputOwnerOnlyOffsetWords;
        internal int StateOwnerOnlyOffsetWords;

        // Its object's render block while it is spawned. Its values start at RenderOffsetFloats, its errors one part (RenderFloats) further, its
        // error baselines two.
        internal int     RenderOffsetFloats;
        internal float[] RenderBlock;

        internal SmoothSettings Smoothing;

        internal int ErrorBaselineJumps;

        /// <summary>Its place among its object's behaviours, the same on every peer.</summary>
        public int BehaviourId { get; internal set; }

        /// <summary>Its object's <see cref="NetworkObject.Id"/>.</summary>
        public int Id { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Object.Id; }

        public bool IsServer       => Sandbox.IsServer;
        public bool IsClient       => !Sandbox.IsServer;
        /// <summary>See <see cref="NetworkSandbox.IsHost"/>.</summary>
        public bool IsHost         => Sandbox.IsHost;
        /// <summary>See <see cref="NetworkSandbox.IsSessionHost"/>.</summary>
        public bool IsSessionHost  => Sandbox.IsSessionHost;
        /// <summary>See <see cref="NetworkSandbox.IsResimulating"/>.</summary>
        public bool IsResimulating => Sandbox.IsResimulating;
        /// <summary>This peer authors the object's state (the server, in a host-client session).</summary>
        public bool IsStateOwner   => Object.IsStateOwner;
        /// <summary>See <see cref="NetworkObject.IsProxy"/>.</summary>
        public bool IsProxy        => Object.IsProxy;

        /// <summary>The peer currently authoring this object's state.</summary>
        public NetworkPlayerId StateOwner   => Object.StateOwner;
        /// <summary>The peer providing input to this object; Invalid when none.</summary>
        public NetworkPlayerId InputOwner   => Object.InputOwner;
        /// <summary>True if the local peer provides input for this object.</summary>
        public bool            IsInputOwner => Object.IsInputOwner;

        /// <summary>See <see cref="NetworkObject.IsPredicted"/>.</summary>
        public bool IsPredicted => Object.IsPredicted;

        /// <summary>This object is in a replay sandbox: its networked properties read recorded state.</summary>
        public bool IsReplay => Object != null && Object.IsReplay;

        /// <summary>Bytes of networked state, rounded up to four. Generated; a class with [Networked] properties must not override it.</summary>
        public virtual int StateSizeBytes => 0;

        /// <summary>Bytes of input-owner-only state. Generated; a manual behaviour overrides it and uses <see cref="InputOwnerOnlyBasePtr"/>.</summary>
        public virtual int InputOwnerOnlySizeBytes => 0;

        /// <summary>Bytes of state-owner-only state. Generated; a manual behaviour overrides it and uses <see cref="StateOwnerOnlyBasePtr"/>.</summary>
        public virtual int StateOwnerOnlySizeBytes => 0;

        /// <summary>The [OnChanged] properties, offsets local to their slice; null skips the object. Generated; by hand, a static array.</summary>
        public virtual OnChangedEntry[] OnChangedTable => null;

        /// <summary>The [Smooth] properties, offsets local to the slice and render block; null costs nothing. Generated; by hand, a static array.</summary>
        public virtual SmoothEntry[] SmoothTable => null;

        /// <summary>Slice word of the teleport counter, owned by the most-base [Smooth] type; -1 when nothing in the chain is [Smooth]. Generated.</summary>
        public virtual int TeleportWord => -1;

        /// <summary>Hash of this behaviour's woven [Networked] layout and [Rpc] signatures across its chain; 0 if manual. Generated.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public virtual ulong SchemaHash => 0;

        /// <summary>What besides its type shapes this instance's words (a prefab's precision, say); 0 if fixed. Part of the prefab fingerprint.</summary>
        internal virtual long LayoutVariant => 0;

        internal virtual bool CorrectsErrors(bool local) => true;

        internal virtual bool InterpolatesStateOwner(in SmoothEntry e) => e.InterpolateStateOwner;

        internal virtual void RecordDrawn(bool wasStateOwner) { }

        internal virtual unsafe bool HandoverBase(in SmoothEntry e, float* into) => false;

        /// <summary>The bytes <see cref="CopyStateTo"/> writes and <see cref="SetStateFrom"/> reads: its networked state unless overridden.</summary>
        public virtual int StateBytes => NetworkedBytes;

        /// <summary>This behaviour's state slice from spawn through its despawn callbacks, where writes are never synced. Null while the object
        /// is not bound, when [Networked] properties keep their values in fields.</summary>
        public unsafe int* StateBasePtr
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _stateBase != null ? _stateBase : ResolveState();
        }

        /// <summary>This behaviour's input-owner-only slice, or null like <see cref="StateBasePtr"/>.</summary>
        public unsafe int* InputOwnerOnlyBasePtr
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                int* s = StateBasePtr;
                return s == null ? null : s + (InputOwnerOnlyOffsetWords - StateOffsetWords);
            }
        }

        /// <summary>This behaviour's state-owner-only slice, or null like <see cref="StateBasePtr"/>.</summary>
        public unsafe int* StateOwnerOnlyBasePtr
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                int* s = StateBasePtr;
                return s == null ? null : s + (StateOwnerOnlyOffsetWords - StateOffsetWords);
            }
        }

        /// <summary>Whether [Smooth] properties report interpolated values now: rendering, with a filled render block. Otherwise they read state.</summary>
        public bool UseRenderValue { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Sandbox is not null && Sandbox.IsRendering && RenderBlock != null; }

        /// <summary>[State owner] Copy the engine's (Transform, Rigidbody, ...) into networked properties, each tick before state is published.</summary>
        public virtual void GameEngineIntoNetcode() { }

        /// <summary>Copy networked state to the engine (Transform, Rigidbody, ...) when not this peer's ticks changed it: on receive, rollback
        /// (<see cref="NetworkSandbox.IsRollback"/>) and a resimulation that changed it; and on spawn, activation, regained interest, reparenting
        /// and owner change, the state owner's only calls. Render interpolation belongs in <see cref="NetickBehaviour.NetworkRender"/>.</summary>
        public virtual void NetcodeIntoGameEngine() { }

        /// <summary>This peer started (true) or stopped receiving the object's state; meanwhile it keeps its last state, not ticking or rendering.</summary>
        public virtual void OnInterestChanged(bool interested) { }

        /// <summary>The input owner changed, on every peer; <see cref="InputOwner"/> is the new one (Invalid: none). An object starting with one is
        /// told with previous Invalid, after every NetworkStart of its batch.</summary>
        public virtual void OnInputOwnerChanged(NetworkPlayerId previous) { }

        /// <summary>The state owner changed after <see cref="NetickBehaviour.NetworkStart"/>, on every peer (a request, a departure, host migration);
        /// <see cref="IsStateOwner"/> tells gain from loss. The first state owner is not reported: read it in NetworkStart.</summary>
        public virtual void OnStateOwnerChanged(NetworkPlayerId previous) { }

        /// <summary>[State owner] <paramref name="requester"/> asked for state ownership of this object, whose
        /// <see cref="NetworkObject.StateOwnershipRequests"/> is Explicit. Answer with <see cref="NetworkObject.GrantStateOwnership"/> or
        /// <see cref="NetworkObject.RefuseStateOwnership"/>, now or later; unanswered, the request lapses. Called once per request, on the root of a
        /// prefab instance, whose answer covers its nested objects.</summary>
        public virtual void OnStateOwnershipRequested(NetworkPlayerId requester) { }

        /// <summary>This peer's <see cref="NetworkObject.RequestStateOwnership"/> ended without a takeover: the state owner refused it, or it lapsed.
        /// Called on the root of a prefab instance.</summary>
        public virtual void OnStateOwnershipRefused(StateOwnershipRefusal reason) { }

        /// <summary>[State owner] The input owner left, after <see cref="NetworkObject.InputOwnerLeave"/> took effect (owner cleared, or the object
        /// about to be destroyed). <see cref="OnInputOwnerChanged"/> follows on every peer.</summary>
        public virtual void OnInputOwnerLeft() { }

        /// <summary>Reset fields that affect simulation before reuse: on pool release, and when a predicted spawn is resimulated (so even unpooled).
        /// Networked state is re-zeroed for you. Emit no presentation effects here.</summary>
        public virtual void NetworkReset() { }

        /// <summary>Signal an intended jump, so it snaps instead of gliding or being corrected as a huge misprediction. It bumps a replicated counter,
        /// so the snap lands with the value on each peer's timeline; <see cref="Smooth"/>'s threshold catches only big unsignalled jumps, late.
        /// <para>Call it where you move the object: the state owner's logic, an RPC, a spawn. Not from a resimulated NetworkFixedUpdate, which would
        /// bump it every frame and snap forever.</para></summary>
        public unsafe void Teleport()
        {
            int w = TeleportWord;
            if (w < 0)
                return;
            int* s = StateBasePtr;
            if (s == null)
                throw new InvalidOperationException("Network state is not writable: its object is not spawned.");
            s[w]++;
        }

        /// <summary>An interpolated property's drawn value by name, for code outside NetworkRender (a camera in LateUpdate), where the property
        /// reads simulation state. Default if the name is unknown or the object is not spawned.</summary>
        public T GetRender<T>(string property) where T : unmanaged
            => TryGetSmoothEntry(property, out SmoothEntry e) && Holds<T>(e) ? GetRender<T>(e.RenderFloat) : default;

        /// <summary>A property's raw interpolation (From, To, Alpha, error, Value) by name, for custom curves; a bracket resolve per call, unlike
        /// <see cref="GetRender{T}(string)"/>. False for an unknown name or a <typeparamref name="T"/> not the property's type.</summary>
        public unsafe bool TryGetInterpolator<T>(string property, out Interpolator<T> interp) where T : unmanaged
        {
            interp = default;
            if (!TryGetSmoothEntry(property, out SmoothEntry e) || !Holds<T>(e) || Sandbox == null || Object == null)
                return false;
            bool bound = RenderBracket(SourceOf(e), out int* from, out int* to, out float alpha);
            if (Object.CachedStateOwner && !InterpolatesStateOwner(e) && Object.TimelineFor(SourceOf(e)) == NetickInterpSource.Local)
                alpha = 1f;
            DrawIfNeeded();
            int word  = ObjectWord(e.LocalWord, e.Relevancy) - StateOffsetWords;
            int value = RenderOffsetFloats + e.RenderFloat;
            interp = new Interpolator<T>(bound ? from + word : null, bound ? to + word : null, alpha, e.Q, e.Kind, RenderBlock, value, value + Object.RenderFloats);
            return true;
        }

        /// <summary>One interpolated property's [Smooth] entry, by name. False if this behaviour has no such property.</summary>
        public bool TryGetSmoothEntry(string property, out SmoothEntry entry)
        {
            SmoothEntry[] table = SmoothTable;
            for (int i = 0; table != null && i < table.Length; i++)
                if (table[i].Name == property)
                {
                    entry = table[i];
                    return true;
                }

            entry = default;
            return false;
        }

        /// <summary>The object a reference names. Null while it is not on this peer.</summary>
        public NetworkObject GetObject(NetworkObjectRef reference) => Sandbox.Sim.FindObject(reference.Id, out NetworkObject obj) ? obj : null;

        /// <summary>The behaviour a reference names; see <see cref="GetObject"/>. Null also when that behaviour is not a <typeparamref name="T"/>.</summary>
        public T GetBehaviour<T>(NetworkBehaviourRef<T> reference) where T : NetworkBehaviour
            => Sandbox.Sim.FindObject(reference.Id, out NetworkObject obj) ? obj.BehaviourAt(reference.Behaviour) as T : null;

        // Shared, then input-owner-only, then state-owner-only state (saves, resets, fixtures); an empty slice is skipped. The slices lie
        // apart in the object's state, whose private words form one tail. Writes follow the usual rules: the state owner's replicate, a
        // client's predict. Override them and StateBytes to carry more.

        public virtual unsafe void CopyStateTo(Span<byte> destination)
        {
            if (destination.Length < NetworkedBytes)
                throw new ArgumentException($"{NetworkedBytes} bytes are needed.", nameof(destination));
            int* shared = StateBasePtr;
            if (shared == null)
            {
                destination.Slice(0, NetworkedBytes).Clear();
                return;
            }

            int at = 0;
            for (var r = Relevancy.Everyone; r <= Relevancy.StateOwner; r++)
            {
                int n = SliceSizeBytes(r);
                if (n == 0)
                    continue;
                new ReadOnlySpan<byte>(SliceOf(shared, r), n).CopyTo(destination.Slice(at));
                at += n;
            }
        }

        public virtual unsafe void SetStateFrom(ReadOnlySpan<byte> source)
        {
            if (source.Length < NetworkedBytes)
                throw new ArgumentException($"{NetworkedBytes} bytes are needed.", nameof(source));
            int* shared = StateBasePtr;
            if (shared == null)
                throw new InvalidOperationException($"{GetType().Name} has no state to write: its object is not spawned.");
            int at = 0;
            for (var r = Relevancy.Everyone; r <= Relevancy.StateOwner; r++)
            {
                int n = SliceSizeBytes(r);
                if (n == 0)
                    continue;
                source.Slice(at, n).CopyTo(new Span<byte>(SliceOf(shared, r), n));
                at += n;
            }
        }

        /// <summary><see cref="CopyStateTo(Span{byte})"/> into the <see cref="StateBytes"/> bytes at <paramref name="destination"/>, native memory
        /// from <see cref="MemoryAllocation.Malloc"/> for instance.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public unsafe void CopyStateTo(byte* destination) => CopyStateTo(new Span<byte>(destination, StateBytes));

        /// <summary><see cref="SetStateFrom(ReadOnlySpan{byte})"/> from the <see cref="StateBytes"/> bytes at <paramref name="source"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public unsafe void SetStateFrom(byte* source) => SetStateFrom(new ReadOnlySpan<byte>(source, StateBytes));

        /// <summary>Where this behaviour's state sits in this peer's world state; see <see cref="BehaviourStateRef"/>.</summary>
        public BehaviourStateRef GetStateRef()
        {
            if (Object == null)
                throw new InvalidOperationException($"{GetType().Name} has no state: its object is not spawned.");
            return RefIn(Object.GetStateRef());
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal BehaviourStateRef RefIn(EntityStateRef obj) => new BehaviourStateRef(NetworkedBytes, obj.StateOffsetBytes + StateOffsetWords * 4L, obj.BlockIndex);

        /// <summary>The networked state from <paramref name="worldState"/>, a copy of block <see cref="BehaviourStateRef.BlockIndex"/> made on this
        /// peer with <see cref="NetworkSandbox.CopyWorldStateTo(int, Span{byte})"/>, through <see cref="SetStateFrom(ReadOnlySpan{byte})"/>. Anything
        /// more an override saves keeps its value.</summary>
        public unsafe void SetStateFrom(BehaviourStateRef stateRef, ReadOnlySpan<byte> worldState)
        {
            // The input-owner-only and state-owner-only parts sit at the end of the object's state, apart from the shared part; with them,
            // or with more saved than the networked state, the state is joined in a buffer that starts as the current one.
            int shared = checked((int)stateRef.StateOffsetBytes), bytes = StateBytes;
            if (InputOwnerOnlySizeBytes == 0 && StateOwnerOnlySizeBytes == 0 && bytes == StateSizeBytes)
            {
                SetStateFrom(worldState.Slice(shared, StateSizeBytes));
                return;
            }

            byte* heap   = bytes > 1024 ? (byte*)MemoryAllocation.Malloc(bytes) : null;
            var   joined = heap != null ? new Span<byte>(heap, bytes) : stackalloc byte[bytes];
            try
            {
                CopyStateTo(joined);
                int at = 0;
                for (var r = Relevancy.Everyone; r <= Relevancy.StateOwner; r++)
                {
                    int n = SliceSizeBytes(r);
                    if (n == 0)
                        continue;
                    worldState.Slice(shared + (SliceOffsetWords(r) - StateOffsetWords) * 4, n).CopyTo(joined.Slice(at));
                    at += n;
                }

                SetStateFrom(joined);
            }
            finally
            {
                if (heap != null)
                    MemoryAllocation.Free(heap);
            }
        }

        /// <summary><see cref="SetStateFrom(BehaviourStateRef, ReadOnlySpan{byte})"/> from a block copy at <paramref name="worldState"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public unsafe void SetStateFrom(BehaviourStateRef stateRef, byte* worldState)
            => SetStateFrom(stateRef, new ReadOnlySpan<byte>(worldState, checked((int)Sandbox.GetWorldStateBlockSize())));

        public virtual unsafe void ClearState()
        {
            int* shared = StateBasePtr;
            if (shared == null)
                throw new InvalidOperationException($"{GetType().Name} has no state to clear: its object is not spawned.");
            for (var r = Relevancy.Everyone; r <= Relevancy.StateOwner; r++)
            {
                int n = SliceSizeBytes(r);
                if (n != 0)
                    new Span<byte>(SliceOf(shared, r), n).Clear();
            }
        }

        /// <summary>The input owner's input for the simulated tick, or its latest earlier one; call in NetworkFixedUpdate. Works on the input owner,
        /// the server, and with <see cref="NetworkSandbox.ForwardInput"/> other clients. False with no input owner or input. Set it with
        /// <see cref="NetworkSandbox.SetInput{T}"/>; <paramref name="player"/> picks a local player.</summary>
        public bool FetchInput<T>(out T input, int player = 0) where T : unmanaged, INetworkInput => Sandbox.Sim.TryFetchInput(Object, player, out input, out _);

        /// <summary><see cref="FetchInput{T}(out T, int)"/>, also telling if it is an earlier tick's input (held input, or the tick's not arrived).</summary>
        public bool FetchInput<T>(out T input, out bool isDuplicated, int player = 0) where T : unmanaged, INetworkInput => Sandbox.Sim.TryFetchInput(Object, player, out input, out isDuplicated);

        /// <summary>Start an RPC entry by hand; write its arguments on the returned writer, then call <see cref="EndRpc"/>.</summary>
        protected RpcWriter BeginRpc(byte rpcId) => Sandbox.Rpc.Begin(Object, BehaviourId, rpcId, -1, 0);

        /// <summary>Queue this RPC on every target, reliably unless <paramref name="isReliable"/> is false, as an [Rpc] is.
        /// Oversize or reliable backpressure throws before any connection takes it.</summary>
        protected void EndRpc(RpcPeers target, bool isReliable = true) => Sandbox.Rpc.End(target, isReliable);

        /// <summary>Write <paramref name="bytes"/> of <paramref name="data"/> at state <paramref name="word"/>, for a manual <see cref="StateSizeBytes"/>.
        /// Read back with a cast, such as <c>*(float*)(StateBasePtr + word)</c>, once <see cref="StateBasePtr"/> is not null.</summary>
        protected unsafe void SetData(int word, byte* data, int bytes)
        {
            int* s = StateBasePtr;
            if (s == null)
                throw new InvalidOperationException("Network state is not writable: its object is not spawned.");
            if (word < 0 || bytes < 0 || word * 4 + bytes > StateSizeBytes)
                throw new ArgumentOutOfRangeException(nameof(bytes), $"{bytes} bytes at word {word} do not fit {StateSizeBytes} bytes of state.");
            Buffer.MemoryCopy(data, s + word, bytes, bytes);
        }

        // Views over state words; reserve BytesFor(n) in a size property. Fetch one per use. Unbound, they hold what the object spawns with,
        // as fields do. A NetworkString is a plain value: declare it as a [Networked] property.

        /// <summary>A networked array of `length` T at the aligned `localByte` of a slice. Assign through a local (`var a = GetArray&lt;int&gt;(0, 4);
        /// a[i] = v;`): C# won't write an indexer on a temporary (CS1612).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        protected unsafe NetworkArray<T> GetArray<T>(int localByte, int length, Relevancy relevancy = Relevancy.Everyone, int inversePrecision = 0, QuantizedFormat format = QuantizedFormat.None) where T : unmanaged
            => NetworkArray<T>.Over(CollectionWords(localByte, NetworkArray<T>.BytesFor(length), relevancy), length, readOnly: false, inversePrecision, format);

        /// <summary>A networked FIFO queue of `capacity` T at the aligned `localByte`.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        protected unsafe NetworkQueue<T> GetQueue<T>(int localByte, int capacity, Relevancy relevancy = Relevancy.Everyone, int inversePrecision = 0, QuantizedFormat format = QuantizedFormat.None) where T : unmanaged
            => NetworkQueue<T>.Over(CollectionWords(localByte, NetworkQueue<T>.BytesFor(capacity), relevancy), capacity, readOnly: false, inversePrecision, format);

        /// <summary>A networked list of up to `capacity` T at the aligned `localByte`.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        protected unsafe NetworkUnorderedList<T> GetUnorderedList<T>(int localByte, int capacity, Relevancy relevancy = Relevancy.Everyone, int inversePrecision = 0, QuantizedFormat format = QuantizedFormat.None) where T : unmanaged
            => NetworkUnorderedList<T>.Over(CollectionWords(localByte, NetworkUnorderedList<T>.BytesFor(capacity), relevancy), capacity, readOnly: false, inversePrecision, format);

        /// <summary>A networked LIFO stack of `capacity` T at the aligned `localByte`.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        protected unsafe NetworkStack<T> GetStack<T>(int localByte, int capacity, Relevancy relevancy = Relevancy.Everyone, int inversePrecision = 0, QuantizedFormat format = QuantizedFormat.None) where T : unmanaged
            => NetworkStack<T>.Over(CollectionWords(localByte, NetworkStack<T>.BytesFor(capacity), relevancy), capacity, readOnly: false, inversePrecision, format);

        /// <summary>A networked dictionary of up to `capacity` entries at the aligned `localByte`. Keys are compared by their bytes.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        protected unsafe NetworkDictionary<TKey, TValue> GetDictionary<TKey, TValue>(int localByte, int capacity, Relevancy relevancy = Relevancy.Everyone, int inversePrecision = 0, QuantizedFormat keyFormat = QuantizedFormat.None, QuantizedFormat valueFormat = QuantizedFormat.None)
            where TKey : unmanaged
            where TValue : unmanaged
            => NetworkDictionary<TKey, TValue>.Over(CollectionWords(localByte, NetworkDictionary<TKey, TValue>.BytesFor(capacity), relevancy), capacity, readOnly: false, inversePrecision, keyFormat, valueFormat);

        /// <summary>A networked hash set of up to `capacity` T at the aligned `localByte`. Items are compared by their bytes.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        protected unsafe NetworkHashSet<T> GetHashSet<T>(int localByte, int capacity, Relevancy relevancy = Relevancy.Everyone, int inversePrecision = 0, QuantizedFormat format = QuantizedFormat.None) where T : unmanaged
            => NetworkHashSet<T>.Over(CollectionWords(localByte, NetworkHashSet<T>.BytesFor(capacity), relevancy), capacity, readOnly: false, inversePrecision, format);

        /// <summary>A networked <see cref="NetworkLinkedList{T}"/> of up to `capacity` T at the aligned `localByte`.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        protected unsafe NetworkLinkedList<T> GetLinkedList<T>(int localByte, int capacity, Relevancy relevancy = Relevancy.Everyone, int inversePrecision = 0, QuantizedFormat format = QuantizedFormat.None) where T : unmanaged
            => NetworkLinkedList<T>.Over(CollectionWords(localByte, NetworkLinkedList<T>.BytesFor(capacity), relevancy), capacity, readOnly: false, inversePrecision, format);

        /// <summary>Generated: flush [Networked] backing fields into state (state owner, at spawn) and every peer's change-callback baseline.</summary>
        public virtual void InternalReset() { }

        /// <summary>Write the starting values of the [Networked] arrays into a block laid out as this behaviour's slices. Generated.</summary>
        public virtual unsafe void InternalResetArrays(int* shared, int* inputOwnerOnly, int* stateOwnerOnly) { }

        /// <summary>Generated: what an [Rpc] declares, or negative if unknown. A receiver checks calls against its own copy.</summary>
        public virtual int RpcInfo(byte rpcId) => -1;

        /// <summary>Receiver-side dispatch: read the arguments and run the body. Generated.</summary>
        public virtual void DispatchRpc(byte rpcId, ref RpcReader reader) { }

        /// <summary>An interpolated property's value at <paramref name="renderFloat"/> of the render block, drawing its object first if this
        /// frame has not; <typeparamref name="T"/> is its type. Zero without a <see cref="SmoothTable"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public T GetRender<T>(int renderFloat) where T : unmanaged
        {
            DrawIfNeeded();
            return ReadRender<T>(renderFloat);
        }

        /// <summary>Getter of a [Networked] NetworkObject property.</summary>
        public unsafe NetworkObject GetObjectRef(int localByte, Relevancy relevancy, NetworkObject unbound, ref NetworkRefCache cache)
        {
            int* at = ReferenceWords(localByte, relevancy);
            return at == null ? unbound : ResolveReference(at, ref cache);
        }

        /// <summary>Getter of a [Networked] behaviour property.</summary>
        public unsafe T GetBehaviourRef<T>(int localByte, Relevancy relevancy, T unbound, ref NetworkRefCache cache) where T : NetworkBehaviour
        {
            int* at = ReferenceWords(localByte, relevancy);
            if (at == null)
                return unbound;
            NetworkObject o = ResolveReference(at, ref cache);
            return o is null ? null : o.BehaviourAt(at[3]) as T;
        }

        /// <summary>Setter of a [Networked] NetworkObject property. Before the object is bound the value waits in its backing field.</summary>
        public unsafe void SetObjectRef(int localByte, Relevancy relevancy, NetworkObject value, ref NetworkObject unbound)
        {
            int* at = ReferenceWords(localByte, relevancy);
            if (at == null)
                unbound = value;
            else
                WriteReference(at, value, behaviour: false);
        }

        /// <summary>Setter of a [Networked] behaviour property.</summary>
        public unsafe void SetBehaviourRef<T>(int localByte, Relevancy relevancy, T value, ref T unbound) where T : NetworkBehaviour
        {
            int* at = ReferenceWords(localByte, relevancy);
            if (at == null)
                unbound = value;
            else
                WriteReference(at, value, behaviour: true);
        }

        /// <summary>Getter of a [Networked] string of up to <paramref name="capacity"/> characters, laid out as the
        /// NetworkString of that capacity. Makes a string only when the text differs from <paramref name="cache"/>.</summary>
        public unsafe string GetString(int localByte, Relevancy relevancy, int capacity, string unbound, ref string cache)
        {
            int* at = ReferenceWords(localByte, relevancy);
            if (at == null)
                return unbound;
            int   length = Math.Clamp(*at, 0, 3 * capacity);   // a replicated word: kept in range
            byte* utf8   = (byte*)(at + 1);
            if (cache == null || !Utf8.Same(utf8, length, cache.AsSpan()))
                cache = Utf8.ToString(utf8, length);
            return cache;
        }

        /// <summary>Setter of a [Networked] string. Text past <paramref name="capacity"/> characters is cut at a whole character.</summary>
        public unsafe void SetString(int localByte, Relevancy relevancy, int capacity, string value, ref string unbound)
        {
            int* at = ReferenceWords(localByte, relevancy);
            if (at == null)
                unbound = value;
            else
                *at = Utf8.Encode(value.AsSpan(), (byte*)(at + 1), capacity, 3 * capacity, out _);
        }

        /// <summary>At spawn, on the state owner: write the inspector's reference, or once its target spawns.</summary>
        public unsafe void ResetReference(int localByte, Relevancy relevancy, UnityEngine.Object initial)
            => ResetReference(localByte, relevancy, initial, initial is NetworkBehaviour);

        /// <summary>At spawn, on the state owner: write the inspector's reference, or once its target spawns.</summary>
        public unsafe void ResetReference(int localByte, Relevancy relevancy, UnityEngine.Object initial, bool isBehaviour)
        {
            int* at = ReferenceWords(localByte, relevancy);
            if (at == null)
                return;
            at[0] = at[1] = at[2] = 0;
            if (isBehaviour)
                at[3] = 0;
            if (initial != null && !Sandbox.Sim.WriteReference(at, initial) && !_writingDefaults)
                Sandbox.Sim.AwaitReference(this, localByte, relevancy, initial);
        }

        /// <summary>A [Networked] array's starting values in <paramref name="slice"/>, zero past the last one given.</summary>
        protected unsafe void ResetArray<T>(int* slice, int localByte, int length, T[] values, int inversePrecision = 0, QuantizedFormat format = QuantizedFormat.None) where T : unmanaged
        {
            var array = NetworkArray<T>.Over((int*)((byte*)slice + localByte), length, readOnly: false, inversePrecision, format);
            int given = values == null ? 0 : Math.Min(values.Length, length);
            for (int i = 0; i < given; i++)
                array[i] = values[i];
            for (int i = given; i < length; i++)
                array[i] = default;
        }

        /// <summary>Start an [Rpc] call. `info` packs what the attribute declares.</summary>
        protected RpcWriter BeginRpcCall(byte rpcId, int info, NetworkPlayerId targetPeer)
            => Sandbox?.Rpc is { } rpc ? rpc.Begin(Object, BehaviourId, rpcId, info, targetPeer.Native) : RpcDispatcher.Discard();

        /// <summary>Send the call. True if the body should run on this peer too, as this peer's call.</summary>
        protected bool EndRpcCall(ref RpcContext context) => Sandbox?.Rpc is { } rpc && rpc.End(ref context);

        /// <summary>Start a static [Rpc] call in <paramref name="sandbox"/>; <paramref name="typeKey"/> names the declaring type to the receiver.</summary>
        protected static RpcWriter BeginStaticRpcCall(NetworkSandbox sandbox, uint typeKey, byte rpcId, int info, NetworkPlayerId targetPeer)
        {
            if (sandbox == null)
                throw new ArgumentNullException(nameof(sandbox), "A static [Rpc] needs the sandbox to send it in.");
            return sandbox.Rpc is { } rpc ? rpc.BeginStatic(typeKey, rpcId, info, targetPeer.Native) : RpcDispatcher.Discard();
        }

        /// <summary>Send a static call. True if the body should run on this peer too, as this peer's call.</summary>
        protected static bool EndStaticRpcCall(NetworkSandbox sandbox, ref RpcContext context) => sandbox?.Rpc is { } rpc && rpc.End(ref context);

        internal virtual void PrepareLayout() { }

        /// <summary>Built-ins undo their setup after NetworkDestroy, on every despawn and at shutdown, whether or not NetworkDestroy ran.</summary>
        internal virtual void Teardown() { }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal unsafe void InvalidateState() => _stateBase = null;

        internal unsafe void WriteDefaultsInto(int* objectState)
        {
            int* stateBase = _stateBase;
            _stateBase       = objectState + StateOffsetWords;
            _writingDefaults = true;
            try
            {
                ResetState();
            }
            finally
            {
                _stateBase       = stateBase;
                _writingDefaults = false;
            }
        }

        internal unsafe void ResetState()
        {
            int* shared = StateBasePtr;
            if (shared != null && _unbound == null)
                InternalResetArrays(shared, InputOwnerOnlyBasePtr, StateOwnerOnlyBasePtr);
            else if (shared != null)
                for (var r = Relevancy.Everyone; r <= Relevancy.StateOwner; r++)
                {
                    int n = _unbound.Bytes(r);
                    if (n != 0)
                        MemoryAllocation.Copy(SliceOf(shared, r), _unbound.Slice(r), n);
                }

            InternalReset();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal int ObjectWord(int localWord, Relevancy relevancy) => SliceOffsetWords(relevancy) + localWord;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal unsafe int* SliceBasePtr(Relevancy relevancy)
        {
            int* s = StateBasePtr;
            return s == null ? null : SliceOf(s, relevancy);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private unsafe int* SliceOf(int* shared, Relevancy relevancy) => shared + (SliceOffsetWords(relevancy) - StateOffsetWords);

        internal int RenderBlockFloats()
        {
            SmoothEntry[] table = SmoothTable;
            int           end   = 0;
            for (int i = 0; table != null && i < table.Length; i++)
                end = Math.Max(end, table[i].RenderFloat + InterpKindInfo.Words(table[i].Kind));
            return end;
        }

        private protected void ApplyAgain()
        {
            if (Sandbox is not null && Object is not null && Object.Alive)
                Sandbox.Sim.QueueApply(Object);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private protected void DrawIfNeeded()
        {
            if (RenderBlock != null && Object.NeedsDraw)
                Sandbox.Sim.Draw(Object);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private protected unsafe T ReadRender<T>(int at) where T : unmanaged
        {
            float[] block = RenderBlock;
            if (block == null)
                return default;
            fixed (float* p = &block[RenderOffsetFloats + at])
                return *(T*)p;
        }

        internal void ClearRenderError()
        {
            if (RenderBlock != null)
                Array.Clear(RenderBlock, Object.RenderFloats + RenderOffsetFloats, RenderBlockFloats());   // zero is also the quaternion identity
        }

        internal unsafe bool RenderBracket(InterpolationSource source, out int* from, out int* to, out float alpha)
        {
            from  = to = StateBasePtr;
            alpha = 0f;
            if (from == null)
                return false;
            Sandbox.Sim.ResolveTimeline(Object, Object.TimelineFor(source), null, out int* f, out int* t, out alpha);
            if (f != null && t != null)
            {
                from = f + StateOffsetWords;
                to   = t + StateOffsetWords;
            }

            return true;
        }

        internal InterpolationSource SourceOf(in SmoothEntry e) => e.Source == InterpolationSource.Auto ? Smoothing.Source : e.Source;

        private int NetworkedBytes => _networkedBytes >= 0 ? _networkedBytes : _networkedBytes = StateSizeBytes + InputOwnerOnlySizeBytes + StateOwnerOnlySizeBytes;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int SliceOffsetWords(Relevancy relevancy)
            => relevancy == Relevancy.StateOwner ? StateOwnerOnlyOffsetWords : relevancy == Relevancy.InputOwner ? InputOwnerOnlyOffsetWords : StateOffsetWords;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int SliceSizeBytes(Relevancy relevancy)
            => relevancy == Relevancy.StateOwner ? StateOwnerOnlySizeBytes : relevancy == Relevancy.InputOwner ? InputOwnerOnlySizeBytes : StateSizeBytes;

        private unsafe int* CollectionWords(int localByte, int bytes, Relevancy relevancy)
        {
            int slice = SliceSizeBytes(relevancy);
            if (localByte < 0 || (localByte & 3) != 0 || bytes < 0 || localByte + bytes > slice)
                throw new ArgumentOutOfRangeException(nameof(localByte), $"{bytes} bytes at byte {localByte} do not fit {slice} bytes of state.");
            int* s = SliceBasePtr(relevancy);
            if (s == null)
                s = UnboundSlice(relevancy);
            return (int*)((byte*)s + localByte);
        }

        private unsafe int* UnboundSlice(Relevancy relevancy)
        {
            if (_unbound == null || _unbound.SharedBytes != StateSizeBytes || _unbound.InputOwnerOnlyBytes != InputOwnerOnlySizeBytes ||
                _unbound.StateOwnerOnlyBytes != StateOwnerOnlySizeBytes)
            {
                _unbound = new UnboundCollections(StateSizeBytes, InputOwnerOnlySizeBytes, StateOwnerOnlySizeBytes);
                InternalResetArrays(_unbound.Shared, _unbound.InputOwnerOnly, _unbound.StateOwnerOnly);
            }

            return _unbound.Slice(relevancy);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private unsafe int* ReferenceWords(int localByte, Relevancy relevancy)
        {
            int* s = SliceBasePtr(relevancy);
            return s == null ? null : (int*)((byte*)s + localByte);
        }

        private unsafe int* ResolveState()
        {
            if (!(Object is NetworkObject o) || !o.Bound || !o.Sandbox.HasWorld)
                return null;
            int* p = o.CachedStatePtr;
            if (p == null)
                p = o.CachedStatePtr = (int*)o.Sandbox.World.StatePtr(o.Entity);
            return p == null ? null : _stateBase = p + StateOffsetWords;
        }

        private unsafe NetworkObject ResolveReference(int* at, ref NetworkRefCache cache)
        {
            NetId id = *(NetId*)at;
            if (id.LocalIndex == 0)
                return null;
            NetworkObject o = cache.Object;
            if (!(o is null) && cache.Serial == o.BindSerial && o.Alive && !o.Retiring && cache.Id == id)
                return o;
            if (!Sandbox.Sim.FindObject(id, out o))
                return null;
            (cache.Object, cache.Id, cache.Serial) = (o, id, o.BindSerial);
            return o;
        }

        private unsafe void WriteReference(int* at, UnityEngine.Object target, bool behaviour)
        {
            at[0] = at[1] = at[2] = 0;
            if (behaviour)
                at[3] = 0;
            if (target != null && !Sandbox.Sim.WriteReference(at, target))
                throw new InvalidOperationException($"'{target.name}' is not spawned in this sandbox, so '{name}' cannot reference it.");
        }

        // T is exactly the floats the property interpolates: a smaller T would be overrun, a larger one read past.
        private static unsafe bool Holds<T>(in SmoothEntry e) where T : unmanaged => (sizeof(T) + 3) / 4 == InterpKindInfo.Words(e.Kind);
    }
}
