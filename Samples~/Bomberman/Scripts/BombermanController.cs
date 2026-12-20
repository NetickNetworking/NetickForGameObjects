using UnityEngine;
using Netick;
using Netick.Unity;

namespace Netick.Samples.Bomberman
{
    public class BombermanController : NetworkBehaviour
    {
        [HideInInspector]
        public Vector3 SpawnPos;
        [SerializeField]
        private float  _speed                 = 6.0f;
        [SerializeField]
        private float  _speedBoostMultiplayer = 2f;

        private NetworkObject       _bombPrefab;
        private CharacterController _CC;
        private NetworkTransform    _networkTransform;

        // Networked properties
        [Networked]
        public int         Score { get; set; } = 0;
        [Networked]
        public NetworkBool Alive { get; set; } = true;

        [Networked(relevancy: Relevancy.InputOwner)]
        public int   MaxBombs          { get; set; } = 1;
        [Networked(relevancy: Relevancy.InputOwner)]
        public float SpeedPowerUpTimer { get; set; } = 0;
        [Networked(relevancy: Relevancy.InputOwner)]
        public float BombPowerUpTimer  { get; set; } = 0;

        private BombermanEventsHandler Events => Sandbox.GetComponent<BombermanEventsHandler>();

        void Awake()
        {
            _CC               = GetComponent<CharacterController>();
            _networkTransform = GetComponent<NetworkTransform>();
        }

        public override void NetworkStart()
        {
            _bombPrefab = Sandbox.GetPrefab("Bomb");
        }

        public override void OnInputOwnerLeft()
        {
            Events.RemovePlayer(this);
            // destroy the player object when its input owner (the player controlling it) leaves the game
            Sandbox.Destroy(Object);
        }

        public override void NetworkFixedUpdate()
        {
            if (!Alive)
                return;

            if (FetchInput(out BombermanInput input))
            {
                if (BombPowerUpTimer > 0)
                    BombPowerUpTimer -= Sandbox.FixedDeltaTime;
                else
                    MaxBombs = 1;

                if (SpeedPowerUpTimer > 0)
                    SpeedPowerUpTimer -= Sandbox.FixedDeltaTime;

                var hasSpeedBoost = SpeedPowerUpTimer > 0;
                var speed         = hasSpeedBoost ? _speed * _speedBoostMultiplayer : _speed;

                _CC.Move(input.Movement * speed * Sandbox.FixedDeltaTime);

                // we make sure the z coord of the pos of the player is always zero
                transform.position = new Vector3(transform.position.x, transform.position.y, 0f);

                // * round the bomb pos so that it snaps to the nearest square.
                var bombPos = Round(transform.position);

                if (input.PlantBomb && CanPlantBomb(bombPos))
                {
                    // A predicted spawn: the planting client shows the bomb at once, and the server's spawn with the same key
                    // confirms that same object. The key tells apart the spawns of one tick.
                    var key  = ((ulong)Sandbox.Tick.Value << 32) | (uint)InputOwner.Id;
                    var bomb = Sandbox.NetworkInstantiate(_bombPrefab, bombPos, Quaternion.identity, predictionKey: key);

                    if (bomb != null)
                        bomb.GetComponent<Bomb>().Arm(this, Sandbox.Tick);
                }
            }
        }

        // Fewer bombs out than MaxBombs, and none on this square yet.
        private bool CanPlantBomb(Vector3 pos)
        {
            var tick  = Sandbox.Tick;
            int armed = 0;

            foreach (var bomb in Events.Bombs)
            {
                if (!bomb.IsArmedAt(tick))
                    continue;
                if (bomb.transform.position == pos)
                    return false;
                if (bomb.Bomber == this)
                    armed++;
            }

            return armed < MaxBombs;
        }

        public void ReceivePowerUp(PowerUpType type, float boostTime)
        {
            if (type == PowerUpType.Speed)
            {
                SpeedPowerUpTimer += boostTime;
            }
            else if (type == PowerUpType.IncreaseBombs)
            {
                BombPowerUpTimer += boostTime;
                MaxBombs         += 1;
            }
        }

        // [Server]
        public void Die()
        {
            if (!Alive)
                return;

            Alive       = false;
            _CC.enabled = false;
            Events.KillPlayer(this);
        }

        // [Server]
        public void Respawn()
        {
            Alive = true;
            Events.RespawnPlayer(this);

            // a CharacterController keeps its own position: move the player while it is off. Teleport makes every peer
            // jump to the spawn instead of gliding across the map.
            _CC.enabled = false;
            _networkTransform.Teleport(SpawnPos);
            _CC.enabled = true;

            SpeedPowerUpTimer = 0;
            BombPowerUpTimer  = 0;
            MaxBombs          = 1;
        }

        // The CharacterController is part of the simulation, so it follows Alive whenever state arrives, also on a
        // headless peer, where OnChanged handlers (render phase) never run.
        public override void NetcodeIntoGameEngine()
        {
            _CC.enabled = Alive;
        }

        [OnChanged(nameof(Alive))]
        private void OnAliveChanged(OnChangedData<NetworkBool> onChangedData)
        {
            // Based on state of Alive, hide/show player object
            Sandbox.SetComponentEnabled(GetComponentInChildren<Renderer>(), Alive);
        }

        public Vector3 Round(Vector3 vec)
        {
            return new Vector3(Mathf.Round(vec.x), Mathf.Round(vec.y), Mathf.Round(vec.z));
        }
    }
}
