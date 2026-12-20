using UnityEngine;
using Netick;
using Netick.Unity;
#if ENABLE_INPUT_SYSTEM && NETICK_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

namespace Netick.Samples.FPS
{
    public class FPSController : NetworkBehaviour
    {
        [SerializeField]
        private Transform _renderTransform;

        [SerializeField]
        private float               _movementSpeed = 10;
        [SerializeField]
        private float               _sensitivityX  = 1.6f;
        [SerializeField]
        private float               _sensitivityY  = -1f;
        [SerializeField]
        private Transform           _cameraParent;
        private CharacterController _CC;
        private Vector2             _camAngles;
        private FPSInput            _lastInput;

        // Networked Properties
        [Networked]
        [Smooth]
        public Vector2 YawPitch { get; set; }

        public override void NetworkStart()
        {
            _CC = GetComponent<CharacterController>();

            if (IsInputOwner)
            {
                var cam = Sandbox.FindObjectOfType<Camera>();
                cam.transform.parent        = _cameraParent;
                cam.transform.localPosition = Vector3.zero;
                cam.transform.localRotation = Quaternion.identity;
            }
        }

        public override void OnInputOwnerLeft()
        {
            // destroy the player object when its input owner (the player controlling it) leaves the game.
            Sandbox.Destroy(Object);
        }

        public override void NetworkUpdate()
        {
            if (!IsInputOwner || !Sandbox.InputEnabled)
                return;

#if ENABLE_INPUT_SYSTEM && NETICK_INPUT_SYSTEM
            var     keyboard = Keyboard.current;
            var     mouse    = Mouse.current;
            Vector2 look     = mouse != null ? mouse.delta.ReadValue() * 0.1f : Vector2.zero;   // the Mouse X/Y axes read pixels × 0.1
            Vector2 move     = keyboard == null ? Vector2.zero : new Vector2(Axis(keyboard.dKey.isPressed || keyboard.rightArrowKey.isPressed, keyboard.aKey.isPressed || keyboard.leftArrowKey.isPressed),
                                                                             Axis(keyboard.wKey.isPressed || keyboard.upArrowKey.isPressed, keyboard.sKey.isPressed || keyboard.downArrowKey.isPressed));
            bool    shoot    = mouse != null && mouse.leftButton.isPressed;
#else
            Vector2 look  = new Vector2(Input.GetAxisRaw("Mouse X"), Input.GetAxisRaw("Mouse Y"));
            Vector2 move  = new Vector2(Input.GetAxis("Horizontal"), Input.GetAxis("Vertical"));
            bool    shoot = Input.GetMouseButton(0);
#endif
            Vector2 mouseInputs = new Vector2(look.x * _sensitivityX, look.y * _sensitivityY);

            var networkInput = Sandbox.GetInput<FPSInput>();
            networkInput.Movement   = move;
            networkInput.ShootInput |= shoot;
            networkInput.YawPitch   += mouseInputs;
            Sandbox.SetInput(networkInput);

            // we apply the rotation in update too to have smooth camera control.
            _camAngles = ClampAngles(_camAngles.x + mouseInputs.x, _camAngles.y + mouseInputs.y);
            ApplyRotations(_camAngles, false);
        }

        public override void NetworkFixedUpdate()
        {
            FetchInput(out _lastInput);

            if (IsInputOwner || IsServer)
                MoveAndRotate(_lastInput);
        }

        private void MoveAndRotate(FPSInput input)
        {
            // clamp movement inputs. 
            input.Movement = new Vector3(Mathf.Clamp(input.Movement.x, -1f, 1f), Mathf.Clamp(input.Movement.y, -1f, 1f));

            // rotation.
            YawPitch = ClampAngles(YawPitch.x + input.YawPitch.x, YawPitch.y + input.YawPitch.y);
            ApplyRotations(YawPitch, false);

            // movement direction.
            var movement = transform.TransformVector(new Vector3(input.Movement.x, 0, input.Movement.y)) * _movementSpeed;
            movement.y = 0;

            var gravity = 15f * Vector3.down;

            // move.
            _CC.Move((movement + gravity) * Sandbox.FixedDeltaTime);
        }


        // applies the networked angles at once when they are received or rolled back.
        public override void NetcodeIntoGameEngine()
        {
            ApplyRotations(YawPitch, false);
        }

        public override void NetworkRender()
        {
            if (!IsInputOwner)
                ApplyRotations(YawPitch, true);
        }

        private void ApplyRotations(Vector2 camAngles, bool isProxy)
        {
            // on the player transform, we apply yaw.
            if (isProxy)
                _renderTransform.rotation = Quaternion.Euler(new Vector3(0, camAngles.x, 0));
            else
                transform.rotation = Quaternion.Euler(new Vector3(0, camAngles.x, 0));

            // on the weapon/camera holder, we apply the pitch angle.
            _cameraParent.localEulerAngles = new Vector3(camAngles.y, 0, 0);
            _camAngles                     = camAngles;
        }

        private Vector2 ClampAngles(float yaw, float pitch)
        {
            return new Vector2(ClampAngle(yaw, -360, 360), ClampAngle(pitch, -80, 80));
        }

        private float ClampAngle(float angle, float min, float max)
        {
            if (angle < -360F)
                angle += 360F;
            if (angle > 360F)
                angle -= 360F;
            return Mathf.Clamp(angle, min, max);
        }

#if ENABLE_INPUT_SYSTEM && NETICK_INPUT_SYSTEM
        private static float Axis(bool positive, bool negative) => (positive ? 1f : 0f) - (negative ? 1f : 0f);
#endif
    }
}

