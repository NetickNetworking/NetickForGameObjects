using System;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.Serialization;

namespace Netick.Unity
{
    /// <summary>A sandbox's callbacks as UnityEvents, wired in the inspector. It subscribes where any listener does: on
    /// the sandbox prefab, in a sandbox's scenes, or inside a spawned object.</summary>
    [AddComponentMenu("Netick/Network Events")]
    public sealed class NetworkEvents : NetworkEventsListener
    {
        [Serializable] public sealed class SandboxEvent : UnityEvent<NetworkSandbox> { }
        [Serializable] public sealed class PeerEvent : UnityEvent<NetworkSandbox, NetworkPlayerId> { }
        [Serializable] public sealed class DisconnectEvent : UnityEvent<NetworkSandbox, NetworkPlayerId, NetworkDisconnectReason> { }
        [Serializable] public sealed class ServerDisconnectEvent : UnityEvent<NetworkSandbox, NetworkDisconnectReason> { }
        [Serializable] public sealed class RejectedEvent : UnityEvent<NetworkSandbox, NetickCompatibilityResult> { }
        [Serializable] public sealed class RequestEvent : UnityEvent<NetworkSandbox, NetworkConnectionRequest> { }
        [Serializable] public sealed class FailedEvent : UnityEvent<NetworkSandbox, ConnectionFailedReason> { }
        [Serializable] public sealed class ObjectEvent : UnityEvent<NetworkSandbox, NetworkObject> { }
        [Serializable] public sealed class InterestEvent : UnityEvent<NetworkSandbox, NetworkObject, bool> { }
        [Serializable] public sealed class SceneEvent : UnityEvent<NetworkSandbox, NetworkSceneOperation> { }

        [FormerlySerializedAs("onStartup")]
        public SandboxEvent          Startup                = new();
        [FormerlySerializedAs("onShutdown")]
        public SandboxEvent          Shutdown               = new();
        public SandboxEvent          BecameHost             = new();
        public PeerEvent             HostMigrationStarted   = new();
        public SandboxEvent          HostMigrationEnded     = new();
        public SandboxEvent          VisibilityChanged      = new();
        [FormerlySerializedAs("onInput")]
        public SandboxEvent          Input                  = new();
        [FormerlySerializedAs("onClientConnected")]
        public PeerEvent             PeerConnected          = new();
        [FormerlySerializedAs("onClientDisconnected")]
        public DisconnectEvent       PeerDisconnected       = new();
        [FormerlySerializedAs("onConnectedToServer")]
        public SandboxEvent          ConnectedToServer      = new();
        [FormerlySerializedAs("onDisconnectedFromServer")]
        public ServerDisconnectEvent DisconnectedFromServer = new();
        public PeerEvent             PlayerJoined           = new();
        public PeerEvent             PlayerLeft             = new();
        public RejectedEvent         CompatibilityRejected  = new();
        [FormerlySerializedAs("onConnectRequest")]
        public RequestEvent          ConnectRequest         = new();
        [FormerlySerializedAs("onConnectFailedEvent")]
        public FailedEvent           ConnectFailed          = new();
        [FormerlySerializedAs("onObjectCreated")]
        public ObjectEvent           ObjectCreated          = new();
        [FormerlySerializedAs("onObjectDestroyed")]
        public ObjectEvent           ObjectDestroyed        = new();
        public InterestEvent         InterestChanged        = new();
        [FormerlySerializedAs("onSceneLoadStarted")]
        public SceneEvent            SceneOperationBegan    = new();
        [FormerlySerializedAs("onSceneLoaded")]
        public SceneEvent            SceneOperationDone     = new();

        public override void OnStartup(NetworkSandbox sandbox) => Startup.Invoke(sandbox);
        public override void OnShutdown(NetworkSandbox sandbox) => Shutdown.Invoke(sandbox);
        public override void OnBecameHost(NetworkSandbox sandbox) => BecameHost.Invoke(sandbox);
        public override void OnHostMigrationStarted(NetworkSandbox sandbox, NetworkPlayerId lostHost) => HostMigrationStarted.Invoke(sandbox, lostHost);
        public override void OnHostMigrationEnded(NetworkSandbox sandbox) => HostMigrationEnded.Invoke(sandbox);
        public override void OnVisibilityChanged(NetworkSandbox sandbox) => VisibilityChanged.Invoke(sandbox);
        public override void OnInput(NetworkSandbox sandbox) => Input.Invoke(sandbox);
        public override void OnPeerConnected(NetworkSandbox sandbox, NetworkPlayerId peer) => PeerConnected.Invoke(sandbox, peer);
        public override void OnPeerDisconnected(NetworkSandbox sandbox, NetworkPlayerId peer, NetworkDisconnectReason reason) => PeerDisconnected.Invoke(sandbox, peer, reason);
        public override void OnConnectedToServer(NetworkSandbox sandbox) => ConnectedToServer.Invoke(sandbox);
        public override void OnDisconnectedFromServer(NetworkSandbox sandbox, NetworkDisconnectReason reason) => DisconnectedFromServer.Invoke(sandbox, reason);
        public override void OnPlayerJoined(NetworkSandbox sandbox, NetworkPlayerId player) => PlayerJoined.Invoke(sandbox, player);
        public override void OnPlayerLeft(NetworkSandbox sandbox, NetworkPlayerId player) => PlayerLeft.Invoke(sandbox, player);
        public override void OnCompatibilityRejected(NetworkSandbox sandbox, NetickCompatibilityResult result) => CompatibilityRejected.Invoke(sandbox, result);
        public override void OnConnectRequest(NetworkSandbox sandbox, NetworkConnectionRequest request) => ConnectRequest.Invoke(sandbox, request);
        public override void OnConnectFailed(NetworkSandbox sandbox, ConnectionFailedReason reason) => ConnectFailed.Invoke(sandbox, reason);
        public override void OnObjectCreated(NetworkSandbox sandbox, NetworkObject obj) => ObjectCreated.Invoke(sandbox, obj);
        public override void OnObjectDestroyed(NetworkSandbox sandbox, NetworkObject obj) => ObjectDestroyed.Invoke(sandbox, obj);
        public override void OnInterestChanged(NetworkSandbox sandbox, NetworkObject obj, bool interested) => InterestChanged.Invoke(sandbox, obj, interested);
        public override void OnSceneOperationBegan(NetworkSandbox sandbox, NetworkSceneOperation operation) => SceneOperationBegan.Invoke(sandbox, operation);
        public override void OnSceneOperationDone(NetworkSandbox sandbox, NetworkSceneOperation operation) => SceneOperationDone.Invoke(sandbox, operation);
    }
}
