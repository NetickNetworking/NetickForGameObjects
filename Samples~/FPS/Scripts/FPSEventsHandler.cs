using UnityEngine;
using Netick;
using Netick.Unity;

namespace Netick.Samples.FPS
{
    public class FPSEventsHandler : NetworkEventsListener
    {
        public Transform  SpawnPos;
        public GameObject PlayerPrefab;

        // This is called on every peer when a player has joined; the server spawns the player's object.
        public override void OnPlayerJoined(NetworkSandbox sandbox, NetworkPlayerId networkPlayer)
        {
            if (!sandbox.IsServer)
                return;
            var spawnPos = SpawnPos.position + (Vector3.left * sandbox.Players.Count);
            var player   = sandbox.NetworkInstantiate(PlayerPrefab, spawnPos, Quaternion.identity, networkPlayer).GetComponent<FPSController>();
            sandbox.SetPlayerObject(networkPlayer, player.Object);
        }
    }
}
