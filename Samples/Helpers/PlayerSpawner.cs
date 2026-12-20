using System.Collections.Generic;
using Netick;
using Netick.Unity;
using UnityEngine;
using UnityEngine.Serialization;

namespace Netick.Samples
{
    /// <summary>A prototyping helper that spawns a player object for each player that joins and removes it when the
    /// player leaves. In a host-client session the server spawns it, driven by that player; in a peer-to-peer session
    /// each peer spawns its own. Mark the prefab Player Object and the sandbox finds it with
    /// <see cref="NetworkSandbox.GetPlayerObject(NetworkPlayerId)"/>.</summary>
    [AddComponentMenu("Netick/Samples/Player Spawner")]
    public sealed class PlayerSpawner : NetworkEventsListener
    {
        [SerializeField] private NetworkObject _playerPrefab;
        [Tooltip("Where players appear; empty spawns at the origin.")]
        [FormerlySerializedAs("SpawnPosition")]
        [SerializeField] private Transform     _spawnPoint;
        [Tooltip("Metres between players, along the spawn point's right.")]
        [FormerlySerializedAs("HorizontalOffset")]
        [SerializeField] private float         _spacing            = 2f;
        [Tooltip("Place each player Spacing apart; off, every player appears at the spawn point.")]
        [FormerlySerializedAs("StaggerSpawns")]
        [SerializeField] private bool          _staggerSpawns      = true;
        [Tooltip("Host-client: the server destroys a player's object when the player leaves.")]
        [FormerlySerializedAs("DestroyPlayerObjectWhenLeaving")]
        [SerializeField] private bool          _destroyWhenLeaving = true;

        private readonly Dictionary<NetworkPlayerId, NetworkObject> _spawned = new();

        public override void OnPlayerJoined(NetworkSandbox sandbox, NetworkPlayerId player)
        {
            if (_playerPrefab == null || _spawned.ContainsKey(player))
                return;
            bool peerToPeer = sandbox.StartMode == NetworkStartMode.Peer;
            if (peerToPeer ? player != sandbox.LocalPeer : !sandbox.IsServer)
                return;   // a server spawns for every player, a peer for itself

            Vector3    position = _spawnPoint != null ? _spawnPoint.position : Vector3.zero;
            Quaternion rotation = _spawnPoint != null ? _spawnPoint.rotation : Quaternion.identity;
            Vector3    right    = _spawnPoint != null ? _spawnPoint.right : Vector3.right;
            if (_staggerSpawns)
                position += right * (_spacing * Mathf.Max(0, player.Id));
            _spawned[player] = peerToPeer
                ? sandbox.NetworkInstantiate(_playerPrefab, position, rotation)
                : sandbox.NetworkInstantiate(_playerPrefab, position, rotation, inputOwner: player);
        }

        // A peer-to-peer player's objects follow their prefab's leave policy instead.
        public override void OnPlayerLeft(NetworkSandbox sandbox, NetworkPlayerId player)
        {
            if (!_spawned.Remove(player, out NetworkObject obj) || !_destroyWhenLeaving || !sandbox.IsServer || obj == null || !obj.IsValid)
                return;
            sandbox.Destroy(obj);
        }

        public override void OnShutdown(NetworkSandbox sandbox) => _spawned.Clear();
    }
}
