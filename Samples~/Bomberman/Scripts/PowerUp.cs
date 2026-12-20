using UnityEngine;
using Netick;
using Netick.Unity;

namespace Netick.Samples.Bomberman
{
    public enum PowerUpType
    {
        Speed,
        IncreaseBombs
    }

    public class PowerUp : NetworkBehaviour
    {
        public float     PowerUpTime = 35;
        private Material _mat;
        private bool     _taken;

        // Networked properties
        [Networked]
        public PowerUpType Type { get; set; }

        private void Awake()
        {
            _mat = GetComponentInChildren<Renderer>().material;
        }

        public override void NetworkReset()
        {
            _taken = false;
        }

        public override void NetworkRender()
        {
            if (Type == PowerUpType.IncreaseBombs)
                _mat.color = GetColor(Color.green);
            else
                _mat.color = GetColor(Color.blue);
        }

        private Color GetColor(Color color)
        {
            return Color.Lerp(color, color * 0.5f, Mathf.InverseLerp(-1f, 1f, Mathf.Sin(15f * Time.time)));
        }

        public void OnTriggerEnter(Collider other)
        {
            if (Sandbox == null || !Sandbox.IsServer || _taken)
                return;

            var player = other.gameObject.GetComponent<BombermanController>();

            // only a living player takes it, and only one: two can enter it in the same step.
            if (player == null || !player.Alive)
                return;

            _taken = true;
            player.ReceivePowerUp(Type, PowerUpTime);
            Sandbox.Destroy(Object);
        }
    }
}
