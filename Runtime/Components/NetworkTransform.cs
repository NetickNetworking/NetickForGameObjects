using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;
using UnityEngine.Serialization;

namespace Netick.Unity
{
    /// <summary>The space a <see cref="NetworkTransform"/> syncs its pose in.</summary>
    public enum TransformSpace
    {
        /// <summary>Relative to the parent, which every peer must then share.</summary>
        Local,
        /// <summary>The pose in the scene.</summary>
        World,
    }

    /// <summary>What a <see cref="NetworkTransform"/> syncs, and whether it keeps it to a precision.</summary>
    [Flags]
    public enum NetworkTransformRepConditions
    {
        SyncPosition     = 1 << 0,
        SyncRotation     = 1 << 1,
        /// <summary>Keep the position to <see cref="NetworkTransform.PositionPrecision"/>; off syncs full floats.</summary>
        CompressPosition = 1 << 2,
        /// <summary>Keep the rotation to <see cref="NetworkTransform.RotationPrecision"/>; off syncs full floats.</summary>
        CompressRotation = 1 << 3,
    }

    /// <summary>Replicates a Transform. The state owner captures the pose during the fixed
    /// simulation; other peers apply the simulation state, and NetworkRender draws them interpolated. With a render
    /// transform, the interpolation moves that visual child while this transform stays on the simulation, and a
    /// corrected misprediction glides there; without one, a proxy's own transform is interpolated and a state owner's
    /// is never overwritten for rendering. NetworkRigidbody and NetworkRigidbody2D build on it.
    ///
    /// <para>With its parent networked, the pose is relative to that parent, and the one on its object's own GameObject
    /// is in the scene at home.</para></summary>
    [AddComponentMenu("Netick/Network Transform")]
    [DisallowMultipleComponent]
    public unsafe class NetworkTransform : NetworkParentable
    {
        // Its state is laid out by hand, because each prefab picks its own precision.

        private const NetworkTransformRepConditions Everything = NetworkTransformRepConditions.SyncPosition | NetworkTransformRepConditions.SyncRotation |
                                                                 NetworkTransformRepConditions.CompressPosition | NetworkTransformRepConditions.CompressRotation;

        [FormerlySerializedAs("RenderTransform")]
        [SerializeField] private Transform                     _renderTransform;
        [FormerlySerializedAs("Settings")]
        [SerializeField] private NetworkTransformRepConditions _settings              = Everything;
        [SerializeField] private InterpolationSource           _interpolationSource   = InterpolationSource.Auto;
        [SerializeField] private bool                          _interpolate           = true;
        [SerializeField] private bool                          _interpolateStateOwner = true;

        [FormerlySerializedAs("TransformSpace")]
        [SerializeField] private TransformSpace   _transformSpace    = TransformSpace.World;
        [FormerlySerializedAs("TeleportDistance")]
        [SerializeField, Min(0f)] private float   _teleportDistance  = 50f;
        [FormerlySerializedAs("UseForAOIPosition")]
        [SerializeField] private bool             _useForAOIPosition = true;
        [FormerlySerializedAs("PositionPrecision")]
        [SerializeField, Range(1, 5)] private int _positionDecimals  = 3;
        [SerializeField, Range(1, 5)] private int _rotationDecimals  = 3;

        [FormerlySerializedAs("EnablePredictionErrorCorrectionSmoothing")]
        [SerializeField] private bool           _smoothCorrections      = true;
        [FormerlySerializedAs("CorrectionMultiplier")]
        [SerializeField, Min(0f)] private float _correctionMultiplier   = 10f;
        [FormerlySerializedAs("TeleportErrorThreshold")]
        [SerializeField, Min(0f)] private float _teleportErrorThreshold = 2f;

        /// <summary>The visual child interpolation moves in place of this transform, or null. Put the
        /// renderers under it and keep colliders and gameplay on this object.</summary>
        public Transform RenderTransform
        {
            get => _renderTransform;
            set
            {
                if (_renderTransform != null && _renderTransform != value)
                    _renderTransform.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
                if ((_renderTransform == null) != (value == null))
                    ClearRenderError();   // correcting starts or stops: nothing in flight carries over
                _renderTransform    = value;
                _appliedDrawVersion = 0;
                _renderAtLocalZero  = false;
                ApplyAgain();
            }
        }

        /// <summary>What is synced, and whether it is kept to a precision. Set it on the prefab: every peer must agree.</summary>
        public NetworkTransformRepConditions Settings => _settings;

        public bool SyncPosition => (_settings & NetworkTransformRepConditions.SyncPosition) != 0;
        public bool SyncRotation => (_settings & NetworkTransformRepConditions.SyncRotation) != 0;

        /// <summary>The timeline the pose is interpolated on. <see cref="Netick.Unity.InterpolationSource.Auto"/>
        /// follows what the object renders from: its own prediction or simulation, else what it receives.</summary>
        public InterpolationSource InterpolationSource
        {
            get => _interpolationSource;
            set
            {
                if (value != _interpolationSource)
                    ClearRenderError();
                _interpolationSource = value;
                SmoothingChanged();
            }
        }

        /// <summary>Peers that do not simulate the object show it interpolated rather than at each tick's pose.</summary>
        public bool Interpolate
        {
            get => _interpolate;
            set
            {
                _interpolate        = value;
                _appliedDrawVersion = 0;
                ApplyAgain();
            }
        }

        /// <summary>Whether a state owner shows its <see cref="RenderTransform"/> at the interpolation between the
        /// last two ticks. Turn it off for an object its state owner moves every frame, in Update: the Render
        /// Transform then stays on the object. Always on for a rigidbody, which physics moves on ticks.</summary>
        public bool InterpolateStateOwner
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _interpolateStateOwner;
            set
            {
                _interpolateStateOwner = value;
                SmoothingChanged();
            }
        }

        /// <summary>The space <see cref="Position"/> and <see cref="Rotation"/> are in. Set it on the prefab.
        /// Unused while the parent is networked (<see cref="NetworkParentable.SyncParent"/>): the pose is
        /// then relative to the parent, and in the scene for the one on its object's own GameObject at home.</summary>
        public TransformSpace TransformSpace
        {
            get => _transformSpace;
            set
            {
                _transformSpace     = value;
                _appliedDrawVersion = 0;
                ApplyAgain();
            }
        }

        /// <summary>A step of at least this many metres between two received poses is shown as a jump, not
        /// a glide. 0 never jumps.</summary>
        public float TeleportDistance
        {
            get => _teleportDistance;
            set
            {
                _teleportDistance = Mathf.Max(0f, value);
                SmoothingChanged();
            }
        }

        /// <summary>The object's area of interest position comes from this transform. Set it on the prefab.</summary>
        public bool UseForAOIPosition => _useForAOIPosition;

        /// <summary>With a <see cref="RenderTransform"/>: a predicting client glides a corrected
        /// misprediction away on it instead of snapping. When the state owner or input owner changes, what is
        /// shown glides from where it was; without a Render Transform, only on a peer that stops owning or
        /// predicting the object.</summary>
        public bool SmoothCorrections
        {
            get => _smoothCorrections;
            set
            {
                if (value != _smoothCorrections)
                    ClearRenderError();
                _smoothCorrections = value;
            }
        }

        /// <summary>How fast a correction glides away, per second: about 1/this seconds to settle.</summary>
        public float CorrectionMultiplier
        {
            get => _correctionMultiplier;
            set
            {
                _correctionMultiplier = Mathf.Max(0f, value);
                SmoothingChanged();
            }
        }

        /// <summary>A correction larger than this many metres snaps instead of gliding.</summary>
        public float TeleportErrorThreshold
        {
            get => _teleportErrorThreshold;
            set
            {
                _teleportErrorThreshold = Mathf.Max(0f, value);
                SmoothingChanged();
            }
        }

        // Correcting draws the pose apart from the simulated one. A visual child can show that, and so can the
        // transform of a peer that draws what it receives.
        internal override bool CorrectsErrors(bool local) => _smoothCorrections && (_renderTransform != null || !local);

        internal override bool InterpolatesStateOwner(in SmoothEntry e) => _interpolateStateOwner || MovesOnTicks;

        private protected virtual bool MovesOnTicks => false;

        private bool ShowsObject
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _renderTransform != null && !_interpolateStateOwner && !MovesOnTicks && Object.CachedStateOwner;
        }

        internal override void RecordDrawn(bool wasStateOwner)
        {
            if (!wasStateOwner)
                return;
            PoseOf(_renderTransform != null ? _renderTransform : CachedTransform, out Vector3 position, out Quaternion rotation);
            fixed (float* block = RenderBlock)
            {
                float* values = block + RenderOffsetFloats;
                if (SyncPosition)
                    *(Vector3*)(values + PositionWord) = position;
                if (SyncRotation)
                    *(Quaternion*)(values + RotationWord) = rotation;
            }
        }

        internal override bool HandoverBase(in SmoothEntry e, float* into)
        {
            if (!ShowsObject)
                return false;
            PoseOf(CachedTransform, out Vector3 position, out Quaternion rotation);
            if (e.RenderFloat == PositionWord)
                *(Vector3*)into = position;
            else
                *(Quaternion*)into = rotation;
            return true;
        }

        private void PoseOf(Transform t, out Vector3 position, out Quaternion rotation)
        {
            t.GetPositionAndRotation(out position, out rotation);
            Transform parent = Space;
            if (parent == null)
                return;
            position = parent.InverseTransformPoint(position);
            rotation = Quaternion.Inverse(parent.rotation) * rotation;
        }

        private void SmoothingChanged()
        {
            Smoothing           = new SmoothSettings
            {
                Source       = _interpolationSource,
                Decay        = _correctionMultiplier,
                Threshold    = _teleportErrorThreshold,
                SnapDistance = _teleportDistance,
            };
            _appliedDrawVersion = 0;
            _renderAtLocalZero  = false;
            if (Sandbox is not null && Object is not null && Object.Alive)
                Sandbox.Sim.WakeSmooth(Object);
        }

        internal override void PrepareLayout()
        {
            _positionQ        = _rotationQ = -1;
            _table            = null;
            _capturedPosition = new Vector3(float.NaN, 0f, 0f);   // equal to no pose
            _capturedRotation = new Quaternion(float.NaN, 0f, 0f, 0f);
            SmoothingChanged();
        }

        // Position in words 0-2, rotation in 3-6, the teleport counter in 7: eight words, one tracker block.
        // Each is round(value / precision), or the float itself when not compressed.

        private const int  PositionWord = 0, RotationWord = 3;
        internal const int Words        = 8;

        private struct PositionWords { public int X, Y, Z; }
        private struct RotationWords { public int X, Y, Z, W; }

        private Vector3    _position;
        private Quaternion _rotation  = Quaternion.identity;
        private int        _positionQ = -1, _rotationQ = -1;   // round(1 / precision); 0 = full floats

        // The pose captured last and the words it is kept as: a transform that has not moved since is not encoded again.
        private Vector3        _capturedPosition;
        private Quaternion     _capturedRotation;
        private PositionWords  _positionWords;
        private RotationWords  _rotationWords;
        private protected uint _appliedDrawVersion;
        private bool           _renderAtLocalZero;

        /// <summary>Metres the position is kept to; 0 = full floats. Set it on the prefab: every peer must agree.</summary>
        public float PositionPrecision => PositionQ == 0 ? 0f : 1f / PositionQ;

        /// <summary>What each rotation component is kept to; 0 = full floats. Set it on the prefab.</summary>
        public float RotationPrecision => RotationQ == 0 ? 0f : 1f / RotationQ;

        private protected int PositionQ => _positionQ >= 0 ? _positionQ : _positionQ = QOf(NetworkTransformRepConditions.CompressPosition, _positionDecimals);
        private protected int RotationQ => _rotationQ >= 0 ? _rotationQ : _rotationQ = QOf(NetworkTransformRepConditions.CompressRotation, _rotationDecimals);

        private int QOf(NetworkTransformRepConditions compress, int decimals)
            => (_settings & compress) != 0 ? (int)Math.Pow(10, Mathf.Clamp(decimals, 1, 5)) : 0;

        private protected Vector3 ReadVector3(int* s, int word)
            => s == null ? default : PositionQ == 0 ? *(Vector3*)(s + word) : UnityQuantization.ReadVector3(s + word, PositionQ);

        private static Quaternion Nlerp(Quaternion a, Quaternion b, float t)
        {
            float k = Quaternion.Dot(a, b) < 0f ? -t : t;
            var   r = new Quaternion(a.x * (1f - t) + b.x * k, a.y * (1f - t) + b.y * k, a.z * (1f - t) + b.z * k, a.w * (1f - t) + b.w * k);
            return r.normalized;
        }

        private Quaternion ReadRotation(int* s) => RotationQ == 0 ? *(Quaternion*)(s + RotationWord) : UnityQuantization.ReadQuaternion(s + RotationWord, RotationQ);

        private void WriteRotation(int* at, Quaternion value)
        {
            if (RotationQ == 0)
                *(Quaternion*)at = value;
            else
                UnityQuantization.WriteQuaternion(at, value, RotationQ);
        }

        private protected void WriteVector3(int* s, int word, Vector3 value)
        {
            if (s == null)
                return;
            if (PositionQ == 0)
                *(Vector3*)(s + word) = value;
            else
                UnityQuantization.WriteVector3(s + word, value, PositionQ);
        }

        /// <summary>The synced position: interpolated inside NetworkRender, the simulation's elsewhere.</summary>
        public Vector3 Position
        {
            get
            {
                if (UseRenderValue && SyncPosition)
                    return GetRender<Vector3>(PositionWord);
                int* s = StateBasePtr;
                if (s == null)
                    return _position;
                return PositionQ == 0 ? *(Vector3*)(s + PositionWord) : UnityQuantization.ReadVector3(s + PositionWord, PositionQ);
            }
            set
            {
                int* s = StateBasePtr;
                if (s == null)
                    _position = value;
                else if (PositionQ == 0)
                    *(Vector3*)(s + PositionWord) = value;
                else
                    UnityQuantization.WriteVector3(s + PositionWord, value, PositionQ);
            }
        }

        /// <summary>The synced rotation: interpolated inside NetworkRender, the simulation's elsewhere.</summary>
        public Quaternion Rotation
        {
            get
            {
                if (UseRenderValue && SyncRotation)
                    return GetRender<Quaternion>(RotationWord);
                int* s = StateBasePtr;
                if (s == null)
                    return _rotation;
                return ReadRotation(s);
            }
            set
            {
                int* s = StateBasePtr;
                if (s == null)
                    _rotation = value;
                else
                    WriteRotation(s + RotationWord, value);
            }
        }

        public override int StateSizeBytes => Words * 4;
        public override int TeleportWord   => Words - 1;

        // The precisions decide how the words read, so peers compare them.
        internal override long LayoutVariant => ((long)PositionQ << 32) | (uint)RotationQ;

        // One table per layout, shared by every instance that uses it. Render floats mirror the words:
        // position 0-2, rotation 3-6.
        public override SmoothEntry[] SmoothTable => _table ??= TableFor(PositionQ, RotationQ, SyncPosition, SyncRotation);

        private SmoothEntry[] _table;

        private static readonly Dictionary<long, SmoothEntry[]> Tables = new();

        private static SmoothEntry[] TableFor(int positionQ, int rotationQ, bool position, bool rotation)
        {
            long key = ((long)positionQ << 32) | ((long)rotationQ << 2) | (position ? 1L : 0L) | (rotation ? 2L : 0L);
            lock (Tables)
            {
                if (Tables.TryGetValue(key, out SmoothEntry[] table))
                    return table;
                var entries = new List<SmoothEntry>(2);
                if (position)
                    entries.Add(new SmoothEntry(PositionWord, PositionWord, InterpKind.Vector3, q: positionQ, correct: true, name: nameof(Position), snaps: true));
                if (rotation)
                    entries.Add(new SmoothEntry(RotationWord, RotationWord, InterpKind.Quaternion, q: rotationQ, correct: true, name: nameof(Rotation)));
                return Tables[key] = entries.ToArray();
            }
        }

        public override void InternalReset()
        {
            Position = _position;
            Rotation = _rotation;
        }

#if UNITY_EDITOR
        private void OnValidate()
        {
            _settings &= Everything;   // clear any unknown flag bits from older serialized assets
            PrepareLayout();
        }
#endif

        /// <summary>The interpolated position, readable outside NetworkRender (a camera in LateUpdate).</summary>
        public Vector3 InterpolatedPosition => GetRender<Vector3>(nameof(Position));

        /// <summary>The interpolated rotation, readable outside NetworkRender.</summary>
        public Quaternion InterpolatedRotation => GetRender<Quaternion>(nameof(Rotation));

        /// <summary>The pose being shown, in world space, readable outside NetworkRender. False before the
        /// first interpolation, with the transform's own pose.</summary>
        public bool GetInterpolatedPose(out Pose pose)
        {
            Transform t = CachedTransform;
            pose = new Pose(t.position, t.rotation);
            if (RenderBlock == null)
                return false;
            Transform parent = Space;
            if (SyncPosition)
                pose.position = parent != null ? parent.TransformPoint(InterpolatedPosition) : InterpolatedPosition;
            if (SyncRotation)
                pose.rotation = parent != null ? parent.rotation * InterpolatedRotation : InterpolatedRotation;
            return true;
        }

        /// <summary>The pose interpolated on <paramref name="source"/>'s timeline, in world space: this peer's
        /// prediction or simulation (Local), the states it received (Remote), or the one the object renders
        /// from (Auto). Unlike the pose shown, it holds no prediction error being glided away. False while
        /// the object has no state, with the transform's own pose.</summary>
        public unsafe bool GetInterpolatedPose(out Pose pose, InterpolationSource source)
        {
            Transform t = CachedTransform;
            pose = new Pose(t.position, t.rotation);
            if (!RenderBracket(source, out int* from, out int* to, out float alpha))
                return false;
            if (from[TeleportWord] != to[TeleportWord] || SmoothSettings.Stepped(from + PositionWord, to + PositionWord, PositionQ, _teleportDistance))
                alpha = 1f;
            Transform parent = PoseAlwaysInScene ? null : EntryWord >= 0 ? PoseParentOn(source, to - StateOffsetWords) : Space;
            if (SyncPosition)
            {
                Vector3 position = Vector3.LerpUnclamped(ReadVector3(from, PositionWord), ReadVector3(to, PositionWord), alpha);
                pose.position = parent != null ? parent.TransformPoint(position) : position;
            }

            if (SyncRotation)
            {
                Quaternion rotation = Nlerp(ReadRotation(from), ReadRotation(to), alpha);
                pose.rotation = parent != null ? parent.rotation * rotation : rotation;
            }

            return true;
        }

        /// <summary>[State owner] Move the object at once: every peer snaps to the pose instead of gliding to it.</summary>
        public void Teleport(Vector3 position, Quaternion rotation)
        {
            MoveTo(position, rotation, true, true);
            Teleport();
        }

        /// <summary>[State owner] Move the object at once, keeping its rotation.</summary>
        public void Teleport(Vector3 position)
        {
            MoveTo(position, default, true, false);
            Teleport();
        }

        /// <summary>[State owner] Turn the object at once, keeping its position.</summary>
        public void Teleport(Quaternion rotation)
        {
            MoveTo(default, rotation, false, true);
            Teleport();
        }

        private protected virtual void MoveTo(Vector3 position, Quaternion rotation, bool move, bool turn)
        {
            _appliedDrawVersion = 0;
            var  t     = CachedTransform;
            bool world = InScene;
            if (move)
            {
                if (world)
                    t.position = position;
                else
                    t.localPosition = position;
                if (SyncPosition)
                    Position = position;
            }

            if (turn)
            {
                if (world)
                    t.rotation = rotation;
                else
                    t.localRotation = rotation;
                if (SyncRotation)
                    Rotation = rotation;
            }
        }

        /// <summary>Also puts the object at the pose written, since a state owner's pose is read from its transform.</summary>
        public override void SetStateFrom(ReadOnlySpan<byte> source)
        {
            base.SetStateFrom(source);
            int* s = StateBasePtr;
            MoveTo(ReadVector3(s, PositionWord), ReadRotation(s).normalized, SyncPosition, SyncRotation);
        }

        public override void NetworkReset()
        {
            _appliedDrawVersion = 0;
            if (_renderTransform != null)
            {
                _renderTransform.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
                _renderAtLocalZero = true;
            }
            else
                _renderAtLocalZero = false;
        }

        public override void GameEngineIntoNetcode()
        {
            Transform  t     = CachedTransform;
            bool       world = InScene;
            Vector3    position;
            Quaternion rotation;
            if (world)
                t.GetPositionAndRotation(out position, out rotation);
            else
                t.GetLocalPositionAndRotation(out position, out rotation);
            Capture(position, rotation);
            if (PlacesObject)
                Object.CapturedAt(world ? position : t.position);
        }

        private protected void Capture(Vector3 position, Quaternion rotation)
        {
            int* s = StateBasePtr;
            if (s == null)
            {
                _position = position;
                _rotation = Kept(rotation);
                return;
            }

            if (SyncPosition)
            {
                if (!position.Equals(_capturedPosition))
                {
                    PositionWords words;
                    WriteVector3((int*)&words, 0, position);
                    _positionWords    = words;
                    _capturedPosition = position;
                }

                *(PositionWords*)(s + PositionWord) = _positionWords;
            }

            if (SyncRotation)
            {
                if (!rotation.Equals(_capturedRotation))
                {
                    RotationWords words;
                    WriteRotation((int*)&words, Kept(rotation));
                    _rotationWords    = words;
                    _capturedRotation = rotation;
                }

                *(RotationWords*)(s + RotationWord) = _rotationWords;
            }
        }

        private protected virtual Quaternion Kept(Quaternion rotation) => rotation;

        private protected bool PlacesObject
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => ReferenceEquals(Object.AreaSource, this);
        }

        public override void NetcodeIntoGameEngine()
        {
            if (!Object.CachedStateOwner)
                PlaceAtState();
        }

        internal void PlaceArrived()
        {
            if (StateBasePtr != null && (EntryWord < 0 || ParentDue.IsValid || StateEntry().SamePlace(Shown)))
                PlaceAtState();
        }

        private protected virtual void PlaceAtState()
        {
            _appliedDrawVersion = 0;
            // Drawn behind a parent change, the object is still under the parent it is drawn in, while
            // its state is relative to the new one.
            if (TrailsStateParent(out Transform stateParent))
                PlaceIn(CachedTransform, stateParent, Position, Rotation.normalized);
            else
                Place(CachedTransform, Position, Rotation.normalized);   // rebuilt from rounded components: unit only to the precision
        }

        // state -> engine (render): the interpolated value. The first read draws the object for this frame.
        public override void NetworkRender()
        {
            if (!_interpolate)
                return;

            // [Smooth] properties read interpolated in here, so these are the same names NetcodeIntoGameEngine
            // uses — no .normalized on the rotation either: the draw renormalizes.
            if (_renderTransform != null)
            {
                var parent = Space;
                if (ShowsObject)
                {
                    ShowOnObject(parent);
                    return;
                }

                DrawIfNeeded();
                uint version = Object.DrawVersion;
                if (parent is null && !Object.UsesLocalTimeline && _appliedDrawVersion == version)
                    return;
                _appliedDrawVersion = version;
                _renderAtLocalZero  = false;
                PlaceIn(_renderTransform, parent, Position, Rotation);
                return;
            }

            if (!Object.CachedStateOwner)
            {
                DrawIfNeeded();
                uint version = Object.DrawVersion;
                if (_appliedDrawVersion == version)
                    return;
                _appliedDrawVersion = version;
                Place(CachedTransform, Position, Rotation);
            }
        }

        private void ShowOnObject(Transform parent)
        {
            DrawIfNeeded();
            if (!Object.HasRenderError && _renderAtLocalZero)
                return;
            int       err     = Object.RenderFloats;
            Transform rt      = _renderTransform;
            bool      allZero = true;
            if (SyncPosition)
            {
                Vector3 e = ReadRender<Vector3>(err + PositionWord);
                if (!e.Equals(Vector3.zero))
                {
                    rt.position = CachedTransform.position + (parent != null ? parent.TransformVector(e) : e);
                    allZero     = false;
                }
                else if (rt.localPosition != Vector3.zero)
                    rt.localPosition = Vector3.zero;
            }

            if (SyncRotation)
            {
                Quaternion e = ReadRender<Quaternion>(err + RotationWord);
                if (!e.Equals(default(Quaternion)))
                {
                    rt.rotation = CachedTransform.rotation * e;
                    allZero     = false;
                }
                else if (rt.localRotation != Quaternion.identity)
                    rt.localRotation = Quaternion.identity;
            }

            _renderAtLocalZero = allZero;
        }

        private bool      InScene => PoseAlwaysInScene || (EntryWord >= 0 ? PoseParent == null : _transformSpace == TransformSpace.World);
        private Transform Space   => InScene ? null : CachedTransform.parent;

        private protected virtual bool PoseAlwaysInScene => false;

        private void Place(Transform t, Vector3 position, Quaternion rotation)
        {
            bool world = InScene;
            if (SyncPosition && SyncRotation)
            {
                if (world)
                    t.SetPositionAndRotation(position, rotation);
                else
                    t.SetLocalPositionAndRotation(position, rotation);
            }
            else if (SyncPosition && world)
                t.position = position;
            else if (SyncPosition)
                t.localPosition = position;
            else if (SyncRotation && world)
                t.rotation = rotation;
            else if (SyncRotation)
                t.localRotation = rotation;
        }

        private void PlaceIn(Transform t, Transform parent, Vector3 position, Quaternion rotation)
        {
            if (parent != null)
                (position, rotation) = (parent.TransformPoint(position), parent.rotation * rotation);
            if (SyncPosition && SyncRotation)
                t.SetPositionAndRotation(position, rotation);
            else if (SyncPosition)
                t.position = position;
            else if (SyncRotation)
                t.rotation = rotation;
        }
    }
}
