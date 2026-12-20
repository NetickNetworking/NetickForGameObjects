using System.Collections.Generic;
using UnityEngine;
using Netick;
using Netick.Unity;
#if ENABLE_INPUT_SYSTEM && NETICK_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

namespace Netick.Samples.Bomberman
{
    public class BombermanEventsHandler : NetworkEventsListener
    {
        public List<BombermanController> AlivePlayers = new List<BombermanController>();
        // Every bomb on this peer: on a client, the ones it received and the ones it predicts.
        public List<Bomb> Bombs          = new List<Bomb>();
        public Vector3[]  SpawnPositions = new Vector3[4]
        {
            new Vector3(11, 9, 0),
            new Vector3(11, 1, 0),
            new Vector3(1,  9, 0),
            new Vector3(1,  1, 0)
        };

        private NetworkObject          _playerPrefab;
        private Queue<Vector3>         _freePositions  = new Queue<Vector3>(4);
        private bool                   _playersDied;
        private readonly List<Block>   _blocks         = new List<Block>();
        private readonly List<PowerUp> _powerUps       = new List<PowerUp>();
        private readonly List<Bomb>    _bombs          = new List<Bomb>();
        private readonly List<Vector3> _takenPositions = new List<Vector3>();

        // ******************* Netick Callbacks *******************

        // This is called on the server and the clients when Netick has started, once its first scenes have loaded.
        public override void OnStartup(NetworkSandbox sandbox)
        {
            _playerPrefab = sandbox.GetPrefab("Bomberman Player");
            sandbox.InitializePool(sandbox.GetPrefab("Bomb"), 5);

            if (!sandbox.IsServer)
                return;

            for (int i = 0; i < 4; i++)
                _freePositions.Enqueue(SpawnPositions[i]);

            sandbox.OnAfterNetworkFixedUpdate += CheckRoundOver;
            RestartGame();
        }

        // This is called to read inputs.
        public override void OnInput(NetworkSandbox sandbox)
        {
            var input = sandbox.GetInput<BombermanInput>();

            input.Movement  = GetMovementDir();
            input.PlantBomb |= GetPlantBomb();
            sandbox.SetInput(input);
        }

        // This is called on every peer when a player has joined; the server spawns the player's object.
        public override void OnPlayerJoined(NetworkSandbox sandbox, NetworkPlayerId networkPlayer)
        {
            if (!sandbox.IsServer)
                return;

            // OnConnectRequest refuses a fifth player, but two clients can be let in for the last free position.
            if (_freePositions.Count < 1)
            {
                sandbox.Kick(networkPlayer);
                return;
            }

            var spawnPos = _freePositions.Dequeue();
            var player   = sandbox.NetworkInstantiate(_playerPrefab, spawnPos, Quaternion.identity, networkPlayer).GetComponent<BombermanController>();
            player.SpawnPos = spawnPos;
            sandbox.SetPlayerObject(networkPlayer, player.Object);
            AlivePlayers.Add(player);
        }

        public override void OnConnectRequest(NetworkSandbox sandbox, NetworkConnectionRequest request)
        {
            if (_freePositions.Count < 1)
                request.Refuse();
        }

        // *******************  ********************

        public void RestartGame()
        {
            DestroyLevel();
            CreateNewLevel();

            foreach (var player in Sandbox.Players)
                Sandbox.GetPlayerObject<BombermanController>(player)?.Respawn();
        }

        private void DestroyLevel()
        {
            foreach (var block in Sandbox.FindObjectsOfType(_blocks))
                Sandbox.Destroy(block.Object);
            foreach (var powerUp in Sandbox.FindObjectsOfType(_powerUps))
                Sandbox.Destroy(powerUp.Object);
            foreach (var bomb in Sandbox.FindObjectsOfType(_bombs))
                Sandbox.Destroy(bomb.Object);
        }

        private void CreateNewLevel()
        {
            var blockPrefab      = Sandbox.GetPrefab("DestroyableBlock");
            var powerUpPrefab    = Sandbox.GetPrefab("Power Up");
            var numberOfBoosters = Random.Range(2, 4 + 1);
            var maxX             = 11;
            var maxY             = 9;

            _takenPositions.Clear();

            for (int x = 1; x <= maxX; x++)
            {
                for (int y = 1; y <= maxY; y++)
                {
                    var spawn = Random.value > 0.5f;
                    var pos   = new Vector3(x, y);

                    if (spawn && IsValidPos(pos))
                    {
                        Sandbox.NetworkInstantiate(blockPrefab, pos, Quaternion.identity);
                        _takenPositions.Add(pos);
                    }
                }
            }

            while (numberOfBoosters > 0)
            {
                var randomPos = new Vector3(Random.Range(1, 11 + 1), Random.Range(1, 9 + 1), 0);
                var type      = (Random.value > 0.5f) ? PowerUpType.Speed : PowerUpType.IncreaseBombs;

                if (!_takenPositions.Contains(randomPos) && IsValidPos(randomPos))
                {
                    var booster = Sandbox.NetworkInstantiate(powerUpPrefab, randomPos, Quaternion.identity).GetComponent<PowerUp>();
                    booster.Type = type;
                    _takenPositions.Add(randomPos);
                    numberOfBoosters--;
                }
            }
        }

        private bool IsValidPos(Vector3 pos)
        {
            // if the pos is the position of a static block, we ignore it
            if ((pos.x >= 2 && pos.x <= 10) && (pos.y >= 2 && pos.y <= 8))
                if (pos.x % 2 == 0 && pos.y % 2 == 0)
                    return false;

            // if the pos is near the position of the spawn locations of the players, we ignore it
            foreach (var loc in SpawnPositions)
            {
                if (pos == loc)
                    return false;
                if (pos == loc + Vector3.up || pos == loc + Vector3.down)
                    return false;
                if (pos == loc + Vector3.left || pos == loc + Vector3.right)
                    return false;
            }

            return true;
        }

        // [Server]
        public void KillPlayer(BombermanController bomber)
        {
            if (AlivePlayers.Remove(bomber))
                _playersDied = true;
        }

        // [Server] Its player left: its position is free again, and it is out of the round.
        public void RemovePlayer(BombermanController bomber)
        {
            _freePositions.Enqueue(bomber.SpawnPos);
            KillPlayer(bomber);
        }

        public void RespawnPlayer(BombermanController bomber)
        {
            if (!AlivePlayers.Contains(bomber))
                AlivePlayers.Add(bomber);
        }

        // [Server] After each tick, once all its deaths are in: players killed by the same explosion end the round together.
        private void CheckRoundOver()
        {
            if (!_playersDied)
                return;

            _playersDied = false;

            if (AlivePlayers.Count == 1)
            {
                AlivePlayers[0].Score++;
                RestartGame();
            }

            else if (AlivePlayers.Count < 1)
                RestartGame();
        }

#if ENABLE_INPUT_SYSTEM && NETICK_INPUT_SYSTEM
        private Vector2 GetMovementDir()
        {
            var keyboard = Keyboard.current;

            if (keyboard == null)
                return Vector2.zero;
            else if (keyboard.wKey.isPressed || keyboard.upArrowKey.isPressed)
                return Vector2.up;
            else if (keyboard.dKey.isPressed || keyboard.rightArrowKey.isPressed)
                return Vector2.right;
            else if (keyboard.sKey.isPressed || keyboard.downArrowKey.isPressed)
                return Vector2.down;
            else if (keyboard.aKey.isPressed || keyboard.leftArrowKey.isPressed)
                return Vector2.left;
            else
                return Vector2.zero;
        }

        private bool GetPlantBomb() => Keyboard.current != null && Keyboard.current.spaceKey.wasPressedThisFrame;
#else
        private Vector2 GetMovementDir()
        {
            if (Input.GetKey(KeyCode.W) || Input.GetKey(KeyCode.UpArrow))
                return Vector2.up;
            else if (Input.GetKey(KeyCode.D) || Input.GetKey(KeyCode.RightArrow))
                return Vector2.right;
            else if (Input.GetKey(KeyCode.S) || Input.GetKey(KeyCode.DownArrow))
                return Vector2.down;
            else if (Input.GetKey(KeyCode.A) || Input.GetKey(KeyCode.LeftArrow))
                return Vector2.left;
            else
                return Vector2.zero;
        }

        private bool GetPlantBomb() => Input.GetKeyDown(KeyCode.Space);
#endif
    }
}
