using System;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace Netick.Unity
{
    /// <summary>Replicates a Rigidbody2D, as <see cref="NetworkRigidbody"/> does a Rigidbody: the state owner simulates
    /// the body and publishes its pose, other peers hold it kinematic and follow, and a client that predicts the object
    /// with physics prediction on simulates it ahead of the server.</summary>
    [AddComponentMenu("Netick/Network Rigidbody 2D")]
    [DisallowMultipleComponent]
    [RequireComponent(typeof(Rigidbody2D))]
    public sealed unsafe class NetworkRigidbody2D : NetworkTransform
    {
        // After the transform's words: whether the state owner's body is not dynamic. Input-owner-only: the
        // linear velocity in words 0-1, the angular (degrees per second) in 2.
        private const int KinematicWord = Words, VelocityWord = 0, AngularWord = 2;

        public override int StateSizeBytes          => (Words + 1) * 4;
        public override int InputOwnerOnlySizeBytes => 3 * 4;   // only a predicting client needs them, and it is the input owner

        /// <summary>The state owner's body is not dynamic.</summary>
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

        public Vector2 Velocity
        {
            get
            {
                int* s = InputOwnerOnlyBasePtr;
                return s == null ? default : PositionQ == 0 ? *(Vector2*)(s + VelocityWord) : UnityQuantization.ReadVector2(s + VelocityWord, PositionQ);
            }
            set
            {
                int* s = InputOwnerOnlyBasePtr;
                if (s == null)
                    return;
                if (PositionQ == 0)
                    *(Vector2*)(s + VelocityWord) = value;
                else
                    UnityQuantization.WriteVector2(s + VelocityWord, value, PositionQ);
            }
        }

        /// <summary>Degrees per second.</summary>
        public float AngularVelocity
        {
            get
            {
                int* s = InputOwnerOnlyBasePtr;
                return s == null ? 0f : PositionQ == 0 ? *(float*)(s + AngularWord) : Quantization.Decode(s[AngularWord], PositionQ);
            }
            set
            {
                int* s = InputOwnerOnlyBasePtr;
                if (s == null)
                    return;
                if (PositionQ == 0)
                    *(float*)(s + AngularWord) = value;
                else
                    s[AngularWord] = Quantization.Encode(value, PositionQ);
            }
        }

        [NonSerialized] private Rigidbody2D _body;
        private bool                        _simulated, _wasStateOwner, _seen, _authoredKnown;
        private RigidbodyType2D             _authoredBodyType;
        private Vector2                     _seenPosition, _seenVelocity;
        private float                       _seenRotation, _seenAngular;
        private Tick                        _seenTick, _seenAt;

        public Rigidbody2D Body
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _body is not null ? _body : _body = GetComponent<Rigidbody2D>();
        }

        /// <summary>This peer steps the body: it owns the object, or predicts it with physics prediction on.</summary>
        public bool IsSimulated => _simulated;

        private static RigidbodyType2D TypeFor(bool kinematic) => kinematic ? RigidbodyType2D.Kinematic : RigidbodyType2D.Dynamic;

        private void Pose(out Vector2 position, out float rotation)
        {
            position = SyncPosition ? (Vector2)Position : (Vector2)CachedTransform.position;
            rotation = (SyncRotation ? Rotation : CachedTransform.rotation).eulerAngles.z;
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
                Body.bodyType = _authoredBodyType;
        }

        private void NoteAuthored(Rigidbody2D body)
        {
            if (_authoredKnown || body == null)
                return;
            _authoredKnown    = true;
            _authoredBodyType = body.bodyType;
        }

        private protected override bool PoseAlwaysInScene => true;
        private protected override bool MovesOnTicks      => true;

        private protected override void PlaceAtState()
        {
            _appliedDrawVersion = 0;
            Pose(out Vector2 position, out float rotation);
            Place(CachedTransform, position, rotation);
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
                Body.rotation = rotation.eulerAngles.z;
                if (SyncRotation)
                    Rotation = rotation;
            }
        }

        /// <summary>Move the body at once, on the state owner, and tell every peer not to interpolate the jump.</summary>
        public void Teleport(Vector2 position, float rotation)
            => Teleport(new Vector3(position.x, position.y, transform.position.z), Quaternion.Euler(0f, 0f, rotation));

        private static void Place(Transform t, Vector2 position, float rotation)
            => t.SetPositionAndRotation(new Vector3(position.x, position.y, t.position.z), Quaternion.Euler(0f, 0f, rotation));

        private protected override Quaternion Kept(Quaternion rotation) => Quaternion.Euler(0f, 0f, rotation.eulerAngles.z);

        /// <summary>Also puts the body at the pose written and, while it is dynamic, gives it the velocities written.
        /// A body held kinematic (as during a replay) stays kinematic and keeps zero velocity.</summary>
        public override void SetStateFrom(ReadOnlySpan<byte> source)
        {
            bool wasKinematic = Body.bodyType != RigidbodyType2D.Dynamic;
            base.SetStateFrom(source);
            Rigidbody2D body = Body;
            if (wasKinematic)
            {
                Kinematic = true;
                return;
            }

            var type = TypeFor(Kinematic);
            if (body.bodyType != type)
                body.bodyType = type;
            if (type != RigidbodyType2D.Dynamic)
                return;
            body.SetLinearVelocity(Velocity);
            body.angularVelocity = AngularVelocity;
        }

        public override void GameEngineIntoNetcode()
        {
            Rigidbody2D body = Body;
            CachedTransform.GetPositionAndRotation(out Vector3 position, out Quaternion rotation);
            Capture(position, rotation);
            if (PlacesObject)
                Object.CapturedAt(position);
            bool kinematic = body.bodyType != RigidbodyType2D.Dynamic;
            if (Object.CachedStateOwner)
                Kinematic = kinematic;
            if (!kinematic)
            {
                Velocity        = body.LinearVelocity();
                AngularVelocity = body.angularVelocity;
            }
        }

        public override void NetcodeIntoGameEngine()
        {
            Rigidbody2D body = Body;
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

            Pose(out Vector2 position, out float rotation);
            bool kinematic = !_simulated || Kinematic;
            var  type      = TypeFor(kinematic);
            if (body.bodyType != type)
                body.bodyType = type;
            _appliedDrawVersion = 0;
            Place(CachedTransform, position, rotation);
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

        private void Observe(Vector2 position, float rotation)
        {
            Tick tick = Sandbox.Sim.FollowTick(StateOwner);
            if (!tick.IsValid)
                return;
            if (!_seen)
            {
                _seen         = true;
                _seenVelocity = Vector2.zero;
                _seenAngular  = 0f;
            }
            else if (position != _seenPosition || rotation != _seenRotation)
            {
                float dt = (tick - _seenTick) / Sandbox.TickRate;
                if (dt > 0f && dt < 0.5f)
                {
                    _seenVelocity = (position - _seenPosition) / dt;
                    _seenAngular  = Mathf.DeltaAngle(_seenRotation, rotation) / dt;
                }
                else if (dt >= 0.5f)
                {
                    _seenVelocity = Vector2.zero;
                    _seenAngular  = 0f;
                }
            }
            else if ((tick - _seenTick) / Sandbox.TickRate > 0.25f)
            {
                _seenVelocity = Vector2.zero;
                _seenAngular  = 0f;
            }
            else
                return;

            _seenPosition = position;
            _seenRotation = rotation;
            _seenTick     = tick;
            _seenAt       = Sandbox.Tick;
        }

        private void TakeOver(Rigidbody2D body)
        {
            bool simulated = _simulated;
            body.bodyType = TypeFor(Kinematic);
            if (simulated || Kinematic)
                return;
            bool moving = _seen && (Sandbox.Tick - _seenAt) / Sandbox.TickRate <= 0.25f;
            body.SetLinearVelocity(moving ? _seenVelocity : Vector2.zero);
            body.angularVelocity = moving ? _seenAngular : 0f;
        }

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
                shown.SetPositionAndRotation(new Vector3(Position.x, Position.y, shown.position.z), Rotation);
            else if (SyncPosition)
                shown.position = new Vector3(Position.x, Position.y, shown.position.z);
            else if (SyncRotation)
                shown.rotation = Rotation;
        }
    }
}
