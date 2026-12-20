using UnityEngine;
using Netick;
using Netick.Unity;

namespace Netick.Samples.Bomberman
{
    public class Bomb : NetworkBehaviour
    {
        public GameObject ExplosionPrefab;

        public BombermanController Bomber;
        public float               ExplosionDelay = 3.0f;

        // Networked properties
        [Networked]
        public Tick ExplodeTick { get; set; }

        // the bomb's own cell and the four around it.
        private readonly Vector3[]  _cellsHit = new Vector3[5] { Vector3.zero, Vector3.right, Vector3.left, Vector3.up, Vector3.down };
        private readonly Collider[] _hits     = new Collider[16];

        private int FuseTicks => Mathf.RoundToInt(ExplosionDelay * Sandbox.TickRate);

        // Planted before this tick and not exploded yet at it. The checks that run in prediction use this rather than
        // which bombs exist now, as a resimulated tick must see the bombs of that tick.
        public bool IsArmedAt(Tick tick) => ExplodeTick - FuseTicks < tick && tick < ExplodeTick;

        // Called by the planter on the server and, in prediction, on its client.
        public void Arm(BombermanController bomber, Tick plantTick)
        {
            Bomber      = bomber;
            ExplodeTick = plantTick + FuseTicks;
            var bombs = Sandbox.GetComponent<BombermanEventsHandler>().Bombs;
            if (!bombs.Contains(this))
                bombs.Add(this);
        }

        public override void NetworkStart()
        {
            var bombs = Sandbox.GetComponent<BombermanEventsHandler>().Bombs;
            if (!bombs.Contains(this))
                bombs.Add(this);
        }

        public override void NetworkDestroy()
        {
            Sandbox.GetComponent<BombermanEventsHandler>().Bombs.Remove(this);

            // spawn explosion
            if (ExplosionPrefab != null)
                Instantiate(ExplosionPrefab, transform.position, Quaternion.identity);
        }

        public override void NetworkReset()
        {
            Bomber = null;
        }

        public override void NetworkFixedUpdate()
        {
            // only the server explodes bombs: the planting client predicts the bomb, not its explosion.
            if (IsServer && Sandbox.Tick >= ExplodeTick)
                Explode();
        }

        private void Explode()
        {
            DamageTargetsAroundBomb(transform.position);
            Sandbox.Destroy(Object);
        }

        private void DamageTargetsAroundBomb(Vector3 pos)
        {
            // Find all objects in the bomb's cell and the four cells around it
            foreach (var cell in _cellsHit)
            {
                int count = Sandbox.Physics.OverlapBox(pos + cell, new Vector3(0.45f, 0.45f, 0.5f), _hits, Quaternion.identity, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);

                for (int i = 0; i < count; i++)
                    Damage(_hits[i].gameObject);
            }
        }

        private void Damage(GameObject target)
        {
            var obj    = target.GetComponent<NetworkObject>();
            var block  = target.GetComponent<Block>();
            var bomber = target.GetComponent<BombermanController>();

            // make sure the object is not null and in the same sandbox as the bomb
            if (obj == null || obj.Sandbox != Sandbox)
                return;

            if (block != null)
                block.Break();

            if (bomber != null)
                bomber.Die();
        }
    }
}
