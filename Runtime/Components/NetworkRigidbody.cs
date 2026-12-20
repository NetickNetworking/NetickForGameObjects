using System;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace Netick.Unity
{
    /// <summary>Replicates a Rigidbody: a <see cref="NetworkTransform"/> that also syncs what prediction needs. The
    /// state owner simulates the body and publishes its pose. Every other peer holds the body kinematic and follows
    /// that pose, except a client that predicts the object with physics prediction on: it simulates the body ahead of
    /// the server from the velocities it receives, and is put back on the server's state before each resimulation. Poses
    /// are in world space.</summary>
    [AddComponentMenu("Netick/Network Rigidbody")]
    [DisallowMultipleComponent]
    [RequireComponent(typeof(Rigidbody))]
    public sealed unsafe class NetworkRigidbody : NetworkTransform
    {
        // After the transform's words: whether the state owner's body is kinematic. Input-owner-only: the
        // linear velocity in words 0-2, the angular in 3-5.
        private const int KinematicWord = Words, VelocityWord = 0, AngularWord = 3;

        public override int StateSizeBytes          => (Words + 1) * 4;
        public override int InputOwnerOnlySizeBytes => 6 * 4;   // only a predicting client needs them, and it is the input owner

        /// <summary>The state owner's Rigidbody.isKinematic.</summary>
        public bool Kinematic
        {
            get
            {
                int* s = StateBasePtr;
                return s != null && s[KinematicWord] != 0;
            }
            set
            {
                int* s = StateBasePtr;
                if (s != null)
                    s[KinematicWord] = value ? 1 : 0;
            }
        }

        public Vector3 Velocity
        {
            get => ReadVector3(InputOwnerOnlyBasePtr, VelocityWord);
            set => WriteVector3(InputOwnerOnlyBasePtr, VelocityWord, value);
        }

        public Vector3 AngularVelocity
        {
            get => ReadVector3(InputOwnerOnlyBasePtr, AngularWord);
            set => WriteVector3(InputOwnerOnlyBasePtr, AngularWord, value);
        }

        [NonSerialized] private Rigidbody _body;
        private bool                      _simulated;
        private bool                      _wasStateOwner;
        private bool                      _authoredKnown, _authoredKinematic;
        // A follower's own measure of how the body moves, for the moment it becomes the state owner.
        private Vector3    _seenPosition, _seenVelocity, _seenAngular;
        private Quaternion _seenRotation = Quaternion.identity;
        private Tick       _seenTick, _seenAt;
        private bool       _seen;

        public Rigidbody Body
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _body is not null ? _body : _body = GetComponent<Rigidbody>();
        }

        /// <summary>This peer steps the body: it owns the object, or predicts it with physics prediction on.</summary>
        public bool IsSimulated => _simulated;

        private void Pose(out Vector3 position, out Quaternion rotation)
        {
            position = SyncPosition ? Position : CachedTransform.position;
            rotation = SyncRotation ? Rotation.normalized : CachedTransform.rotation;   // rebuilt from rounded components: unit only to the precision
        }

        public override void NetworkAwake() => NoteAuthored(Body);

        public override void NetworkStart()
        {
            NoteAuthored(Body);
            _seen               = false;
            _wasStateOwner      = IsStateOwner;
            _appliedDrawVersion = 0;
        }

        public override void NetworkReset()
        {
            base.NetworkReset();
            _seen          = false;
            _simulated     = false;
            _wasStateOwner = false;
            if (_authoredKnown && Body != null)
                Body.isKinematic = _authoredKinematic;
        }

        private void NoteAuthored(Rigidbody body)
        {
            if (_authoredKnown || body == null)
                return;
            _authoredKnown     = true;
            _authoredKinematic = body.isKinematic;
        }

        private protected override bool PoseAlwaysInScene => true;
        private protected override bool MovesOnTicks      => true;

        private protected override void PlaceAtState()
        {
            _appliedDrawVersion = 0;
            Pose(out Vector3 position, out Quaternion rotation);
            CachedTransform.SetPositionAndRotation(position, rotation);
        }

        private protected override void MoveTo(Vector3 position, Quaternion rotation, bool move, bool turn)
        {
            _appliedDrawVersion = 0;
            Transform t = CachedTransform;
            if (move)
            {
                t.position    = position;
                Body.position = position;
                if (SyncPosition)
                    Position = position;
            }

            if (turn)
            {
                t.rotation    = rotation;
                Body.rotation = rotation;
                if (SyncRotation)
                    Rotation = rotation;
            }
        }

        /// <summary>Also puts the body at the pose written and, while it is dynamic, gives it the velocities written.
        /// A body held kinematic (as during a replay) stays kinematic and keeps zero velocity.</summary>
        public override void SetStateFrom(ReadOnlySpan<byte> source)
        {
            bool wasKinematic = Body.isKinematic;
            base.SetStateFrom(source);
            Rigidbody body = Body;
            if (wasKinematic)
            {
                Kinematic = true;
                return;
            }

            bool kin = Kinematic;
            if (body.isKinematic != kin)
                body.isKinematic = kin;
            if (kin)
                return;
            body.SetLinearVelocity(Velocity);
            body.angularVelocity = AngularVelocity;
        }

        // engine -> state, after the tick's physics step: on the state owner, and on a predicting client for
        // each tick it resimulates.
        public override void GameEngineIntoNetcode()
        {
            Rigidbody body = Body;
            CachedTransform.GetPositionAndRotation(out Vector3 position, out Quaternion rotation);
            Capture(position, rotation);
            if (PlacesObject)
                Object.CapturedAt(position);
            bool kinematic = body.isKinematic;
            if (Object.CachedStateOwner)
                Kinematic = kinematic;
            if (!kinematic)
            {
                Velocity        = body.LinearVelocity();
                AngularVelocity = body.angularVelocity;
            }
        }

        // state -> engine. Every frame for a follower; for a predicted body only during a rollback, since
        // between rollbacks its state is what its own physics produced.
        public override void NetcodeIntoGameEngine()
        {
            Rigidbody body = Body;
            NoteAuthored(body);
            if (Object.CachedStateOwner)
            {
                if (!_wasStateOwner)
                    TakeOver(body);
                _wasStateOwner = true;
                _simulated     = true;
                return;
            }

            _wasStateOwner = false;
            bool wasSimulated = _simulated;
            _simulated = Object.PredictedHere && Sandbox.PhysicsPrediction;
            if (_simulated && wasSimulated && !Sandbox.IsRollback)
                return;

            Pose(out Vector3 position, out Quaternion rotation);
            bool kinematic = !_simulated || Kinematic;
            if (body.isKinematic != kinematic)
                body.isKinematic = kinematic;
            _appliedDrawVersion = 0;
            CachedTransform.SetPositionAndRotation(position, rotation);
            if (!_simulated)
            {
                Observe(position, rotation);
                return;
            }

            body.position = position;
            body.rotation = rotation;
            if (!kinematic)
            {
                body.SetLinearVelocity(Velocity);
                body.angularVelocity = AngularVelocity;
            }
        }

        // How a followed body moves, measured between the states it is given, on the ticks of the
        // connection they come from: this peer's frame timing never enters it.
        private void Observe(Vector3 position, Quaternion rotation)
        {
            Tick tick = Sandbox.Sim.FollowTick(StateOwner);
            if (!tick.IsValid)
                return;
            if (!_seen)
            {
                _seen         = true;
                _seenVelocity = _seenAngular = Vector3.zero;
            }
            else if (position != _seenPosition || rotation != _seenRotation)
            {
                float dt = (tick - _seenTick) / Sandbox.TickRate;
                if (dt > 0f && dt < 0.5f)
                {
                    _seenVelocity = (position - _seenPosition) / dt;
                    (rotation * Quaternion.Inverse(_seenRotation)).ToAngleAxis(out float degrees, out Vector3 axis);
                    if (degrees > 180f)
                        degrees -= 360f;
                    _seenAngular = float.IsFinite(axis.x) ? axis * (degrees * Mathf.Deg2Rad / dt) : Vector3.zero;
                }
                else if (dt >= 0.5f)
                    _seenVelocity = _seenAngular = Vector3.zero;
            }
            else if ((tick - _seenTick) / Sandbox.TickRate > 0.25f)
                _seenVelocity = _seenAngular = Vector3.zero;
            else
                return;

            _seenPosition = position;
            _seenRotation = rotation;
            _seenTick     = tick;
            _seenAt       = Sandbox.Tick;
        }

        // This peer has become the state owner. A body it simulated already moves as it should; a follower was
        // never sent the velocities, so it carries on with what it measured.
        private void TakeOver(Rigidbody body)
        {
            bool simulated = _simulated;
            body.isKinematic = Kinematic;
            if (simulated || body.isKinematic)
                return;
            bool moving = _seen && (Sandbox.Tick - _seenAt) / Sandbox.TickRate <= 0.25f;
            body.SetLinearVelocity(moving ? _seenVelocity : Vector3.zero);
            body.angularVelocity = moving ? _seenAngular : Vector3.zero;
        }

        // The interpolated pose, drawn by the first read this frame. It never goes onto the transform
        // of a body this peer simulates: physics would take it as a move.
        public override void NetworkRender()
        {
            if (!Interpolate)
                return;
            Transform rt    = RenderTransform;
            Transform shown = rt != null ? rt : !_simulated ? CachedTransform : null;
            if (shown is null)
                return;
            DrawIfNeeded();
            uint version = Object.DrawVersion;
            if (!_simulated && _appliedDrawVersion == version)
                return;
            _appliedDrawVersion = version;
            if (SyncPosition && SyncRotation)
                shown.SetPositionAndRotation(Position, Rotation);
            else if (SyncPosition)
                shown.position = Position;
            else if (SyncRotation)
                shown.rotation = Rotation;
        }
    }
}
