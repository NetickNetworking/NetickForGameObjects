using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace Netick.Unity
{
    /// <summary>Replicates an Animator. Its parameters are networked state, set through this component in simulation,
    /// so prediction and resimulation treat them like any other state; the Animator only shows them, in NetworkRender,
    /// on the timeline the object is drawn on.
    ///
    /// <para>A trigger is a counter: the Animator fires it once when the count it shows rises, so a resimulated tick
    /// never fires it again, and a peer that starts showing the object fires only those set just before.</para>
    ///
    /// <para>With Sync State the state owner samples each layer's state, and a peer showing someone else's object moves
    /// its Animator there when it starts showing it or has been somewhere else for too long.</para></summary>
    [AddComponentMenu("Netick/Network Animator")]
    [DisallowMultipleComponent]
    public sealed class NetworkAnimator : NetworkBehaviour
    {
        private const int   Q             = 1000;
        private const float RecentTrigger = 0.25f;   // seconds: a trigger set this recently fires for a peer that starts showing the object

        [Tooltip("The Animator to drive. Empty: the first one on this object or under it.")]
        [SerializeField] private Animator _animator;

        [Header("What to sync")]
        [Tooltip("The weights of the layers above the base layer, set with SetLayerWeight.")]
        [SerializeField] private bool _syncLayerWeights;
        [Tooltip("The state each layer is in, sampled on the state owner: other peers are moved there when they drift, join late or regain interest.")]
        [SerializeField] private bool _syncState = true;

        [Header("Render")]
        [SerializeField] private InterpolationSource _interpolationSource = InterpolationSource.Auto;
        [Tooltip("Seconds another peer's object may show a different state than its state owner's before it is moved there.")]
        [SerializeField] private float               _correctAfter        = 0.5f;
        [Tooltip("Seconds a correction crossfades over.")]
        [SerializeField] private float               _correctionFade      = 0.15f;

        private Layout                    _layout;
        private int[]                     _seen;
        private float[]                   _appliedFloat;
        private float[]                   _appliedWeight;
        private bool[]                    _applies;
        private double[]                  _offSince;    // per layer: when it began showing another state, in ticks; -1 = in step
        private RuntimeAnimatorController _checked;
        private Animator                  _found;
        private bool                      _seenValid;
        private bool                      _appliedParams;
        private bool                      _snap;

        /// <summary>The Animator this component drives.</summary>
        public Animator Animator => _animator != null ? _animator : _found != null ? _found : _found = GetComponentInChildren<Animator>(true);

        private void Reset() => _animator = GetComponentInChildren<Animator>(true);

        /// <summary>The timeline the Animator follows. Auto: this peer's own for an object it simulates,
        /// the received one for anyone else's.</summary>
        public InterpolationSource InterpolationSource
        {
            get => _interpolationSource;
            set => _interpolationSource = value;
        }

        public void SetFloat(string name, float value) => SetFloat(Animator.StringToHash(name), value);
        public void SetFloat(int hash, float value)    => Write(Find(hash, AnimatorControllerParameterType.Float), Quantization.Encode(value, Q));
        public void SetInteger(string name, int value) => SetInteger(Animator.StringToHash(name), value);
        public void SetInteger(int hash, int value)    => Write(Find(hash, AnimatorControllerParameterType.Int), value);
        public void SetBool(string name, bool value)   => SetBool(Animator.StringToHash(name), value);
        public void SetBool(int hash, bool value)      => Write(Find(hash, AnimatorControllerParameterType.Bool), value ? 1 : 0);

        /// <summary>Fire a trigger. Every peer's Animator fires it once, when it shows this tick.</summary>
        public void SetTrigger(string name) => SetTrigger(Animator.StringToHash(name));
        public void SetTrigger(int hash)
        {
            int i = Find(hash, AnimatorControllerParameterType.Trigger);
            Write(i, Read(i) + 1);
            Write(TickWord(i), Sandbox.Tick.Value + 1);
        }

        public float GetFloat(string name)   => GetFloat(Animator.StringToHash(name));
        public float GetFloat(int hash)      => Quantization.Decode(Read(Find(hash, AnimatorControllerParameterType.Float)), Q);
        public int   GetInteger(string name) => GetInteger(Animator.StringToHash(name));
        public int   GetInteger(int hash)    => Read(Find(hash, AnimatorControllerParameterType.Int));
        public bool  GetBool(string name)    => GetBool(Animator.StringToHash(name));
        public bool  GetBool(int hash)       => Read(Find(hash, AnimatorControllerParameterType.Bool)) != 0;

        /// <summary>Set the weight of a layer above the base layer. Needs Sync Layer Weights.</summary>
        public void SetLayerWeight(int layer, float weight) => Write(WeightWord(layer), Quantization.Encode(weight, Q));

        public float GetLayerWeight(int layer) => Quantization.Decode(Read(WeightWord(layer)), Q);

        // Its parameters, one word each in the controller's order, a trigger's being how many times it was
        // set; the tick each trigger was last set at, plus one; a weight per layer above the base; then a
        // layer's state and the tick it was entered at, per layer.

        public override int StateSizeBytes => LayoutOf(Animator) is Layout l ? 4 * Words(l) : 0;

        private int Words(Layout l)       => l.Hash.Length + l.Triggers + WeightWords(l) + StateWords(l);
        private int WeightWords(Layout l) => _syncLayerWeights ? Math.Max(0, l.Layers - 1) : 0;
        private int StateWords(Layout l)  => _syncState ? 2 * l.Layers : 0;
        private int WeightBase => _layout.Hash.Length + _layout.Triggers;
        private int StateBase  => WeightBase + WeightWords(_layout);
        private int TickWord(int parameter) => (_layout ?? LayoutOf(Animator)) is Layout l ? l.Hash.Length + l.TriggerSlot[parameter] : 0;

        public override unsafe void InternalReset()
        {
            Layout l = _layout ?? LayoutOf(Animator);
            int*   s = StateBasePtr;
            if (l == null || s == null)
                return;
            new Span<int>(s, Words(l)).Clear();
            for (int i = 0; i < l.Hash.Length; i++)
                s[i] = l.Default[i];
            for (int k = 1; k <= WeightWords(l); k++)
                s[l.Hash.Length + l.Triggers + k - 1] = Quantization.Encode(l.Weight[k], Q);
        }

        public override void NetworkStart()
        {
            _layout = LayoutOf(Animator);
            int parameters = _layout?.Hash.Length ?? 0, layers = _layout?.Layers ?? 0;
            if (_seen == null || _seen.Length != parameters)
            {
                _seen         = new int[parameters];
                _appliedFloat = new float[parameters];
                _applies      = new bool[parameters];
            }

            if (_offSince == null || _offSince.Length != layers)
            {
                _offSince      = new double[layers];
                _appliedWeight = new float[layers];
            }

            _checked = null;
            Unprime();

            // A peer that draws nothing culls every Animator, and one culled completely stops its state
            // machine too: the states a state owner samples would stand still.
            Animator a = Animator;
            if (_syncState && a != null && a.cullingMode == AnimatorCullingMode.CullCompletely && SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                a.cullingMode = AnimatorCullingMode.CullUpdateTransforms;
        }

        public override void NetworkReset() => Unprime();

        public override void OnInterestChanged(bool interested)
        {
            if (interested)
                Unprime();
        }

        private void OnEnable() => _appliedParams = false;

        private void Unprime()
        {
            _seenValid     = false;
            _appliedParams = false;
            _snap          = true;
            if (_offSince != null)
                Array.Fill(_offSince, -1.0);
        }

        // state owner: each layer's state, and the tick it was entered at on this clock. A state owner that does not
        // render drives its Animator here instead, so the states it samples follow its parameters.
        public override unsafe void GameEngineIntoNetcode()
        {
            Animator a = Animator;
            int*     s = StateBasePtr;
            if (_layout == null || s == null || a == null || !a.isActiveAndEnabled || a.runtimeAnimatorController == null)
                return;
            if (!Sandbox.InvokesRender)
                Show(a, s, s, 0f, replay: false);
            if (!_syncState || !a.isInitialized)
                return;
            int* w      = s + StateBase;
            int  layers = Math.Min(_layout.Layers, a.layerCount);
            for (int l = 0; l < layers; l++, w += 2)
            {
                AnimatorStateInfo info = a.GetCurrentAnimatorStateInfo(l);
                if (w[0] == info.fullPathHash)
                    continue;
                float  into  = info.normalizedTime * info.length;
                double ticks = float.IsFinite(into) ? Math.Round((double)into * Sandbox.TickRate) : 0.0;
                w[0] = info.fullPathHash;
                w[1] = Sandbox.Tick.Value - (int)Math.Clamp(ticks, 0.0, 1_000_000_000.0);
            }
        }

        public override unsafe void NetworkRender()
        {
            Animator a = Animator;
            if (_layout == null || a == null || !a.isActiveAndEnabled || a.runtimeAnimatorController == null)
                return;
            if (RenderBracket(_interpolationSource, out int* from, out int* to, out float alpha))
                Show(a, from, to, alpha, IsReplay);
        }

        private unsafe void Show(Animator a, int* from, int* to, float alpha, bool replay)
        {
            if (replay && Sandbox.Replay.Seeked)
                Unprime();
            if (!a.isInitialized)
                return;
            if (a.runtimeAnimatorController != _checked)
                Check(a);

            ShowParameters(a, from, to, alpha);
            if (_syncLayerWeights)
            {
                int layers = Math.Min(_layout.Layers, a.layerCount);
                for (int l = 1, w = WeightBase; l < layers; l++, w++)
                {
                    float weight = from[w] == to[w] ? Quantization.Decode(to[w], Q)
                                 : Mathf.Lerp(Quantization.Decode(from[w], Q), Quantization.Decode(to[w], Q), alpha);
                    if (!_appliedParams || _appliedWeight[l] != weight)
                    {
                        _appliedWeight[l] = weight;
                        a.SetLayerWeight(l, weight);
                    }
                }
            }

            if (_syncState)
                ShowState(a, to + StateBase, ongoing: replay || !Object.UsesLocalTimeline);
            _seenValid     = true;
            _appliedParams = true;
            _snap          = false;
        }

        // Floats follow the bracket; whole values and triggers take its newer side, so this peer's own
        // object shows them on the frame it simulates them.
        private unsafe void ShowParameters(Animator a, int* from, int* to, float alpha)
        {
            int[]                             hash  = _layout.Hash;
            AnimatorControllerParameterType[] type  = _layout.Type;
            double                            now   = _seenValid ? 0 : Sandbox.TimerNow(Object);
            bool                              first = !_appliedParams;
            for (int i = 0; i < hash.Length; i++)
            {
                if (!_applies[i])
                    continue;
                switch (type[i])
                {
                    case AnimatorControllerParameterType.Float:
                        float fv = from[i] == to[i] ? Quantization.Decode(to[i], Q)
                                 : Mathf.Lerp(Quantization.Decode(from[i], Q), Quantization.Decode(to[i], Q), alpha);
                        if (first || _appliedFloat[i] != fv)
                        {
                            _appliedFloat[i] = fv;
                            a.SetFloat(hash[i], fv);
                        }

                        break;
                    case AnimatorControllerParameterType.Int:
                        int iv = to[i];
                        if (first || _seen[i] != iv)
                        {
                            _seen[i] = iv;
                            a.SetInteger(hash[i], iv);
                        }

                        break;
                    case AnimatorControllerParameterType.Bool:
                        int bv = to[i] != 0 ? 1 : 0;
                        if (first || _seen[i] != bv)
                        {
                            _seen[i] = bv;
                            a.SetBool(hash[i], bv != 0);
                        }

                        break;
                    default:
                        int risen = to[i] - _seen[i], setAt = to[hash.Length + _layout.TriggerSlot[i]] - 1;
                        _seen[i] = to[i];
                        if (_seenValid ? risen > 0 : setAt >= 0 && now - setAt <= RecentTrigger * Sandbox.TickRate)
                            a.SetTrigger(hash[i]);
                        else if (_seenValid && risen < 0)
                            a.ResetTrigger(hash[i]);   // a prediction undone, if the Animator has not used it yet
                        break;
                }
            }
        }

        // Each layer goes to the state the state owner sampled: at once on a snap, else once it has shown another
        // for longer than _correctAfter, and never on an object this peer simulates.
        private unsafe void ShowState(Animator a, int* w, bool ongoing)
        {
            double now    = -1;
            int    layers = Math.Min(_layout.Layers, a.layerCount);
            for (int l = 0; l < layers; l++, w += 2)
            {
                int hash = w[0];
                if (hash == 0 || a.GetCurrentAnimatorStateInfo(l).fullPathHash == hash
                    || (a.IsInTransition(l) && a.GetNextAnimatorStateInfo(l).fullPathHash == hash) || !a.HasState(l, hash))
                {
                    _offSince[l] = -1;
                    continue;
                }

                if (!_snap && !ongoing)
                    continue;
                if (now < 0)
                    now = Sandbox.TimerNow(Object);
                if (!_snap)
                {
                    if (_offSince[l] < 0)
                        _offSince[l] = now;
                    if ((now - _offSince[l]) / Sandbox.TickRate < _correctAfter)
                        continue;
                }

                float into = (float)Math.Max(0, (now - w[1]) / Sandbox.TickRate);
                if (_snap)
                    a.PlayInFixedTime(hash, l, into);
                else
                    a.CrossFadeInFixedTime(hash, _correctionFade, l, into);
                _offSince[l] = -1;
            }
        }

        // Which parameters the Animator's controller has, by name and type: a controller swapped at
        // runtime keeps those it shares with the one the layout was made from.
        private void Check(Animator a)
        {
            _checked       = a.runtimeAnimatorController;
            _appliedParams = false;
            Layout now = LayoutOf(a);
            for (int i = 0; i < _applies.Length; i++)
            {
                _applies[i] = false;
                if (now != null)
                    for (int k = 0; k < now.Hash.Length; k++)
                        if (now.Hash[k] == _layout.Hash[i] && now.Type[k] == _layout.Type[i])
                            _applies[i] = true;
            }
        }

        private int Find(int hash, AnimatorControllerParameterType type)
        {
            Layout l = _layout ?? LayoutOf(Animator);
            if (l != null)
                for (int i = 0; i < l.Hash.Length; i++)
                    if (l.Hash[i] == hash)
                    {
                        if (l.Type[i] != type)
                            throw new ArgumentException($"'{l.Name[i]}' is a {l.Type[i]} parameter, not a {type}.");
                        return i;
                    }

            throw new ArgumentException($"The Animator of '{name}' has no {type} parameter with hash {hash}.");
        }

        private int WeightWord(int layer)
        {
            if (!_syncLayerWeights)
                throw new InvalidOperationException($"'{name}' does not sync layer weights: turn on Sync Layer Weights.");
            Layout l = _layout ?? LayoutOf(Animator);
            if (l == null || layer < 1 || layer >= l.Layers)
                throw new ArgumentOutOfRangeException(nameof(layer), "A layer weight is set on a layer above the base layer.");
            return l.Hash.Length + l.Triggers + layer - 1;
        }

        private unsafe void Write(int word, int value)
        {
            int* s = StateBasePtr;
            if (s == null)
                throw new InvalidOperationException("Network state is not writable: its object is not spawned.");
            s[word] = value;
        }

        private unsafe int Read(int word)
        {
            int* s = StateBasePtr;
            if (s != null)
                return s[word];
            Layout l = _layout ?? LayoutOf(Animator);
            if (word < l.Hash.Length)
                return l.Default[word];
            if (word < l.Hash.Length + l.Triggers)
                return 0;
            return Quantization.Encode(l.Weight[word - l.Hash.Length - l.Triggers + 1], Q);
        }

        // Only an Animator playing a controller lists them, so each controller is read once from a hidden one.

        private sealed class Layout
        {
            public string[]                          Name;
            public int[]                             Hash, Default;
            public int[]                             TriggerSlot;     // a trigger's place among the triggers; -1 otherwise
            public AnimatorControllerParameterType[] Type;
            public int                               Layers, Triggers;
            public float[]                           Weight;
        }

        private static readonly Dictionary<RuntimeAnimatorController, Layout> Layouts = new();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ForgetLayouts() => Layouts.Clear();   // a controller may have changed since

        private static Layout LayoutOf(Animator animator)
        {
            RuntimeAnimatorController c = animator != null ? animator.runtimeAnimatorController : null;
            if (c == null)
                return null;
            if (Layouts.TryGetValue(c, out Layout layout))
                return layout;

            var go = new GameObject("Netick Animator Layout") { hideFlags = HideFlags.HideAndDontSave };
            try
            {
                var a = go.AddComponent<Animator>();
                a.runtimeAnimatorController = c;
                AnimatorControllerParameter[] p = a.parameters;
                layout = new Layout
                {
                    Name        = new string[p.Length],
                    Hash        = new int[p.Length],
                    Default     = new int[p.Length],
                    TriggerSlot = new int[p.Length],
                    Type        = new AnimatorControllerParameterType[p.Length],
                    Layers      = a.layerCount,
                    Weight      = new float[a.layerCount],
                };
                for (int i = 0; i < p.Length; i++)
                {
                    layout.Name[i]        = p[i].name;
                    layout.Hash[i]        = p[i].nameHash;
                    layout.Type[i]        = p[i].type;
                    layout.TriggerSlot[i] = p[i].type == AnimatorControllerParameterType.Trigger ? layout.Triggers++ : -1;
                    layout.Default[i]     = p[i].type switch
                    {
                        AnimatorControllerParameterType.Float => Quantization.Encode(p[i].defaultFloat, Q),
                        AnimatorControllerParameterType.Int => p[i].defaultInt,
                        AnimatorControllerParameterType.Bool => p[i].defaultBool ? 1 : 0,
                        _ => 0,
                    };
                }

                for (int l = 0; l < layout.Layers; l++)
                    layout.Weight[l] = a.GetLayerWeight(l);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }

            return Layouts[c] = layout;
        }
    }
}
