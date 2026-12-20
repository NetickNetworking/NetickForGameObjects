using System;
using System.Collections.Generic;
using UnityEngine;

namespace Netick.Unity
{
    /// <summary>Bytes a peer sent with <see cref="NetworkSandbox.SendData"/>; valid only during the call.</summary>
    public delegate void NetworkDataHandler(NetworkSandbox sandbox, NetworkPlayerId peer, ReadOnlySpan<byte> data);

    /// <summary>A sandbox's callbacks (<see cref="NetworkSandbox.Events"/>), as C# events. A
    /// <see cref="NetworkEventsListener"/> receives the same ones as methods to override. Each callback is raised in
    /// one place, to the events and then to the listeners; a handler that throws is logged and the rest still
    /// run.</summary>
    public sealed class NetworkCallbacks
    {
        private readonly NetworkSandbox              _sandbox;
        private readonly List<NetworkEventsListener> _listeners = new();
        private int                                  _depth;
        private bool                                 _dirty;

        internal NetworkCallbacks(NetworkSandbox sandbox) => _sandbox = sandbox;

        /// <summary>The initial scenes are processed. Fires once, on the first frame they are ready.</summary>
        public event Action<NetworkSandbox> OnStartup;

        /// <summary>The sandbox is shutting down; objects are still readable.</summary>
        public event Action<NetworkSandbox> OnShutdown;

        /// <summary>This member took over as host (<see cref="NetworkSandbox.MigrateHost"/>), told once the
        /// objects it took over are bound. Netick hands over the host's objects, scenes and players, but not
        /// what the host set up for each member or for itself: re-apply it here. That is interest per member
        /// (<c>InterestManagement.SetArea</c> and <c>Follow</c>, <see cref="NetworkSandbox.SetGroupInterest"/>, an object's
        /// <c>SetInterest</c> or <c>SetSyncDivisor</c> for a member) and recording.
        /// <see cref="NetworkSandbox.GetPlayers"/> lists the members to set up; <see cref="OnPlayerJoined"/> is
        /// not told again for them. In a host-client session the old host's player leaves after this, as any player leaves a
        /// server: <see cref="OnPlayerLeft"/> with its player object still there.</summary>
        public event Action<NetworkSandbox> OnBecameHost;

        /// <summary>The host left and another member is to take over (<see cref="NetworkSandbox.MigrateHost"/>), with the host that
        /// left; <see cref="NetworkSandbox.IsMigratingHost"/> is true until <see cref="OnHostMigrationEnded"/>. A host-client
        /// client is told when its server's connection closes, in place of <see cref="OnDisconnectedFromServer"/>, and has no
        /// server until then, so its objects stand still. A peer-to-peer peer is told when the platform names the successor, and
        /// goes on playing. A client that reaches no new host within <see cref="NetworkSandbox.MigrationWaitSeconds"/> leaves the
        /// session (<see cref="OnDisconnectedFromServer"/>) and is not told it ended.</summary>
        public event Action<NetworkSandbox, NetworkPlayerId> OnHostMigrationStarted;

        /// <summary>A new host took over: on it, after <see cref="OnBecameHost"/>; on a host-client client, once the new host let
        /// it in and its state arrived, in place of <see cref="OnConnectedToServer"/>; on a peer-to-peer peer, once it heard of
        /// the successor.</summary>
        public event Action<NetworkSandbox> OnHostMigrationEnded;

        /// <summary><see cref="NetworkSandbox.IsVisible"/> changed.</summary>
        public event Action<NetworkSandbox> OnVisibilityChanged;

        /// <summary>Once per frame before the frame's ticks, on a sandbox with a local player while
        /// <see cref="NetworkSandbox.InputEnabled"/>: the place to call <see cref="NetworkSandbox.SetInput{T}"/>.</summary>
        public event Action<NetworkSandbox> OnInput;

        /// <summary>A connection to a peer opened: this sandbox's own connections only, so a client hears of its server.</summary>
        public event Action<NetworkSandbox, NetworkPlayerId> OnPeerConnected;

        /// <summary>A connection to a peer closed, and why.</summary>
        public event Action<NetworkSandbox, NetworkPlayerId, NetworkDisconnectReason> OnPeerDisconnected;

        /// <summary>Client: its server let it in and the first complete tick of the server's state has arrived, before that
        /// tick's objects start. Told again after a reconnection; after a host migration it is told
        /// <see cref="OnHostMigrationEnded"/> instead. Never on a server, host or peer-to-peer peer.</summary>
        public event Action<NetworkSandbox> OnConnectedToServer;

        /// <summary>Client: its session with the server is over, and why: its connection to the server closed, right after
        /// <see cref="OnPeerDisconnected"/> for the server, or, with host migration, no new host was reached in time. A
        /// connection that never opened reports <see cref="OnConnectFailed"/> instead, and one a migration follows
        /// <see cref="OnHostMigrationStarted"/>.</summary>
        public event Action<NetworkSandbox, NetworkDisconnectReason> OnDisconnectedFromServer;

        /// <summary>A player joined the session, or a spectator became a player; told on every member, its own player among
        /// them, and a member that joins is told of every player already there. It is told once a complete tick of the player's
        /// state has arrived, after that tick's objects started, so the player's objects can be read here. A host or peer is
        /// told of its own player at the end of its first tick, once what it began the session with has started.</summary>
        public event Action<NetworkSandbox, NetworkPlayerId> OnPlayerJoined;

        /// <summary>A player left the session, or became a spectator; told on every member. On a member its state came to directly
        /// (a mesh peer or the server) it is told before the player's objects follow their prefab's
        /// policy. Behind a server it is told with the tick that carries out that policy, before those
        /// objects are destroyed: they are still bound and readable, but one despawned is no longer found by id.</summary>
        public event Action<NetworkSandbox, NetworkPlayerId> OnPlayerLeft;

        /// <summary>A connection failed the compatibility check: the two run different builds.</summary>
        public event Action<NetworkSandbox, NetickCompatibilityResult> OnCompatibilityRejected;

        /// <summary>Server or host: a client asks to connect, to play or to watch. Accept, refuse or defer it here
        /// (<see cref="NetworkConnectionRequest"/>); a request nobody decides is accepted. A peer-to-peer
        /// session leaves admission to the platform that connects its peers.</summary>
        public event Action<NetworkSandbox, NetworkConnectionRequest> OnConnectRequest;

        /// <summary>A connection this peer asked for never opened: the remote did not answer, refused it,
        /// had no room, or runs another build.</summary>
        public event Action<NetworkSandbox, ConnectionFailedReason> OnConnectFailed;

        /// <summary>An object entered the simulation on this peer.</summary>
        public event Action<NetworkSandbox, NetworkObject> OnObjectCreated;

        /// <summary>An object left the simulation on this peer.</summary>
        public event Action<NetworkSandbox, NetworkObject> OnObjectDestroyed;

        /// <summary>This peer started (true) or stopped (false) receiving an object's state. The object
        /// stays; while not received it keeps its last state and is left out of the simulation.</summary>
        public event Action<NetworkSandbox, NetworkObject, bool> OnInterestChanged;

        /// <summary>A scene switch, load or unload started.</summary>
        public event Action<NetworkSandbox, NetworkSceneOperation> OnSceneOperationBegan;

        /// <summary>A scene switch, load or unload finished.</summary>
        public event Action<NetworkSandbox, NetworkSceneOperation> OnSceneOperationDone;

        /// <summary>Bytes another peer sent with <see cref="NetworkSandbox.SendData"/>.</summary>
        public event NetworkDataHandler OnDataReceived;

        /// <summary>Subscribe a listener that is not discovered automatically.</summary>
        public void Subscribe(NetworkEventsListener listener)
        {
            if (listener == null || _listeners.Contains(listener))
                return;
            listener.Sandbox = _sandbox;
            _listeners.Add(listener);
        }

        public void Unsubscribe(NetworkEventsListener listener)
        {
            int index = _listeners.IndexOf(listener);
            if (index < 0)
                return;
            if (_depth > 0)
            {
                _listeners[index] = null;
                _dirty            = true;
            }
            else
                _listeners.RemoveAt(index);
            if (listener != null && ReferenceEquals(listener.Sandbox, _sandbox))
                listener.Sandbox = null;
        }

        internal void Startup()            => Raise(OnStartup, static (l, s) => l.OnStartup(s));
        internal void Shutdown()           => Raise(OnShutdown, static (l, s) => l.OnShutdown(s));
        internal void BecameHost()         => Raise(OnBecameHost, static (l, s) => l.OnBecameHost(s));
        internal void HostMigrationEnded() => Raise(OnHostMigrationEnded, static (l, s) => l.OnHostMigrationEnded(s));
        internal void VisibilityChanged()  => Raise(OnVisibilityChanged, static (l, s) => l.OnVisibilityChanged(s));
        internal void Input()              => Raise(OnInput, static (l, s) => l.OnInput(s));
        internal void ConnectedToServer()  => Raise(OnConnectedToServer, static (l, s) => l.OnConnectedToServer(s));

        internal void PeerConnected(NetworkPlayerId peer)           => Raise(OnPeerConnected, peer, static (l, s, p) => l.OnPeerConnected(s, p));
        internal void PlayerJoined(NetworkPlayerId player)          => Raise(OnPlayerJoined, player, static (l, s, p) => l.OnPlayerJoined(s, p));
        internal void PlayerLeft(NetworkPlayerId player)            => Raise(OnPlayerLeft, player, static (l, s, p) => l.OnPlayerLeft(s, p));
        internal void HostMigrationStarted(NetworkPlayerId lost)    => Raise(OnHostMigrationStarted, lost, static (l, s, p) => l.OnHostMigrationStarted(s, p));
        internal void ConnectRequest(NetworkConnectionRequest r)    => Raise(OnConnectRequest, r, static (l, s, x) => l.OnConnectRequest(s, x));
        internal void ConnectFailed(ConnectionFailedReason reason)  => Raise(OnConnectFailed, reason, static (l, s, r) => l.OnConnectFailed(s, r));
        internal void ObjectCreated(NetworkObject obj)              => Raise(OnObjectCreated, obj, static (l, s, o) => l.OnObjectCreated(s, o));
        internal void ObjectDestroyed(NetworkObject obj)            => Raise(OnObjectDestroyed, obj, static (l, s, o) => l.OnObjectDestroyed(s, o));
        internal void SceneOperationBegan(NetworkSceneOperation op) => Raise(OnSceneOperationBegan, op, static (l, s, o) => l.OnSceneOperationBegan(s, o));
        internal void SceneOperationDone(NetworkSceneOperation op)  => Raise(OnSceneOperationDone, op, static (l, s, o) => l.OnSceneOperationDone(s, o));

        internal void CompatibilityRejected(NetickCompatibilityResult result)
            => Raise(OnCompatibilityRejected, result, static (l, s, r) => l.OnCompatibilityRejected(s, r));

        internal void PeerDisconnected(NetworkPlayerId peer, NetworkDisconnectReason reason)
            => Raise(OnPeerDisconnected, peer, reason, static (l, s, a) => l.OnPeerDisconnected(s, a.Item1, a.Item2));

        internal void DisconnectedFromServer(NetworkDisconnectReason reason)
            => Raise(OnDisconnectedFromServer, reason, static (l, s, r) => l.OnDisconnectedFromServer(s, r));

        internal void InterestChanged(NetworkObject obj, bool interested)
            => Raise(OnInterestChanged, obj, interested, static (l, s, a) => l.OnInterestChanged(s, a.Item1, a.Item2));

        internal void DataReceived(NetworkPlayerId peer, ReadOnlySpan<byte> data)
        {
            if (OnDataReceived != null)
                try
                {
                    OnDataReceived(_sandbox, peer, data);
                }
                catch (Exception e)
                {
                    _sandbox.LogException(e);
                }

            int count = _listeners.Count;
            _depth++;
            try
            {
                for (int i = 0; i < count; i++)
                {
                    var l = _listeners[i];
                    if (l == null)
                    {
                        _dirty = true;
                        continue;
                    }

                    try
                    {
                        l.OnDataReceived(_sandbox, peer, data);
                    }
                    catch (Exception e)
                    {
                        _sandbox.LogException(e, l);
                    }
                }
            }
            finally
            {
                Compact();
            }
        }

        internal void Clear()
        {
            for (int i = 0; i < _listeners.Count; i++)
                if (_listeners[i] != null && ReferenceEquals(_listeners[i].Sandbox, _sandbox))
                    _listeners[i].Sandbox = null;
            if (_depth > 0)
            {
                for (int i = 0; i < _listeners.Count; i++)
                    _listeners[i] = null;
                _dirty = true;
            }
            else
                _listeners.Clear();
        }

        private void Compact()
        {
            if (--_depth > 0 || !_dirty)
                return;
            _dirty = false;
            int write = 0;
            for (int read = 0; read < _listeners.Count; read++)
                if (_listeners[read] != null)
                    _listeners[write++] = _listeners[read];
            if (write < _listeners.Count)
                _listeners.RemoveRange(write, _listeners.Count - write);
        }

        private void Raise(Action<NetworkSandbox> handler, Action<NetworkEventsListener, NetworkSandbox> call)
        {
            if (handler != null)
                try
                {
                    handler(_sandbox);
                }
                catch (Exception e)
                {
                    _sandbox.LogException(e);
                }

            Each(static (l, s, c) => c(l, s), call);
        }

        private void Raise<T>(Action<NetworkSandbox, T> handler, T arg, Action<NetworkEventsListener, NetworkSandbox, T> call)
        {
            if (handler != null)
                try
                {
                    handler(_sandbox, arg);
                }
                catch (Exception e)
                {
                    _sandbox.LogException(e);
                }

            Each(call, arg);
        }

        private void Raise<T1, T2>(Action<NetworkSandbox, T1, T2> handler, T1 a, T2 b, Action<NetworkEventsListener, NetworkSandbox, (T1, T2)> call)
        {
            if (handler != null)
                try
                {
                    handler(_sandbox, a, b);
                }
                catch (Exception e)
                {
                    _sandbox.LogException(e);
                }

            Each(call, (a, b));
        }

        // Snapshot the count and tombstone removals during dispatch so callbacks may subscribe or unsubscribe without skipping listeners.
        // The sandbox is passed in so a call site's lambda captures nothing and is created once.
        private void Each<T>(Action<NetworkEventsListener, NetworkSandbox, T> call, T arg)
        {
            int count = _listeners.Count;
            _depth++;
            try
            {
                for (int i = 0; i < count; i++)
                {
                    var l = _listeners[i];
                    if (l == null)
                    {
                        _dirty = true;
                        continue;
                    }

                    try
                    {
                        call(l, _sandbox, arg);
                    }
                    catch (Exception e)
                    {
                        _sandbox.LogException(e, l);
                    }
                }
            }
            finally
            {
                Compact();
            }
        }
    }

    /// <summary>Receives a sandbox's callbacks as methods to override. Listeners on the sandbox prefab, in its scenes,
    /// or inside a spawned NetworkObject's hierarchy subscribe on their own; any other calls
    /// <see cref="NetworkCallbacks.Subscribe"/>.</summary>
    public abstract class NetworkEventsListener : MonoBehaviour
    {
        /// <summary>The sandbox this listener receives callbacks from; null while unsubscribed.</summary>
        public NetworkSandbox Sandbox { get; internal set; }

        /// <summary>The sandbox finished loading its initial scenes and is simulating.</summary>
        public virtual void OnStartup(NetworkSandbox sandbox) { }
        /// <summary>The sandbox is shutting down; its objects are still readable.</summary>
        public virtual void OnShutdown(NetworkSandbox sandbox) { }
        /// <summary>This member took over as host; see <see cref="NetworkCallbacks.OnBecameHost"/>.</summary>
        public virtual void OnBecameHost(NetworkSandbox sandbox) { }
        /// <summary>The host left and another member is to take over; see <see cref="NetworkCallbacks.OnHostMigrationStarted"/>.</summary>
        public virtual void OnHostMigrationStarted(NetworkSandbox sandbox, NetworkPlayerId lostHost) { }
        /// <summary>A new host took over; see <see cref="NetworkCallbacks.OnHostMigrationEnded"/>.</summary>
        public virtual void OnHostMigrationEnded(NetworkSandbox sandbox) { }
        /// <summary><see cref="NetworkSandbox.IsVisible"/> changed.</summary>
        public virtual void OnVisibilityChanged(NetworkSandbox sandbox) { }
        /// <summary>Once per frame before the ticks: set this frame's input with <see cref="NetworkSandbox.SetInput{T}"/>.</summary>
        public virtual void OnInput(NetworkSandbox sandbox) { }
        public virtual void OnPeerConnected(NetworkSandbox sandbox, NetworkPlayerId peer) { }
        /// <summary>A connection to a peer closed, and why.</summary>
        public virtual void OnPeerDisconnected(NetworkSandbox sandbox, NetworkPlayerId peer, NetworkDisconnectReason reason) { }
        /// <summary>Client: its server let it in and its state arrived; see <see cref="NetworkCallbacks.OnConnectedToServer"/>.</summary>
        public virtual void OnConnectedToServer(NetworkSandbox sandbox) { }
        /// <summary>Client: its session with the server is over, and why; see <see cref="NetworkCallbacks.OnDisconnectedFromServer"/>.</summary>
        public virtual void OnDisconnectedFromServer(NetworkSandbox sandbox, NetworkDisconnectReason reason) { }
        /// <summary>A player joined the session; told on every member, see <see cref="NetworkCallbacks.OnPlayerJoined"/>.</summary>
        public virtual void OnPlayerJoined(NetworkSandbox sandbox, NetworkPlayerId player) { }
        /// <summary>A player left the session; told on every member.</summary>
        public virtual void OnPlayerLeft(NetworkSandbox sandbox, NetworkPlayerId player) { }
        public virtual void OnCompatibilityRejected(NetworkSandbox sandbox, NetickCompatibilityResult result) { }
        /// <summary>See <see cref="NetworkCallbacks.OnConnectRequest"/>.</summary>
        public virtual void OnConnectRequest(NetworkSandbox sandbox, NetworkConnectionRequest request) { }
        /// <summary>See <see cref="NetworkCallbacks.OnConnectFailed"/>.</summary>
        public virtual void OnConnectFailed(NetworkSandbox sandbox, ConnectionFailedReason reason) { }
        /// <summary>An object entered the simulation on this peer.</summary>
        public virtual void OnObjectCreated(NetworkSandbox sandbox, NetworkObject obj) { }
        /// <summary>An object left the simulation on this peer.</summary>
        public virtual void OnObjectDestroyed(NetworkSandbox sandbox, NetworkObject obj) { }
        /// <summary>This peer started or stopped receiving an object's state.</summary>
        public virtual void OnInterestChanged(NetworkSandbox sandbox, NetworkObject obj, bool interested) { }
        public virtual void OnSceneOperationBegan(NetworkSandbox sandbox, NetworkSceneOperation operation) { }
        public virtual void OnSceneOperationDone(NetworkSandbox sandbox, NetworkSceneOperation operation) { }
        /// <summary>Bytes a peer sent with <see cref="NetworkSandbox.SendData"/>; valid only during the call.</summary>
        public virtual void OnDataReceived(NetworkSandbox sandbox, NetworkPlayerId peer, ReadOnlySpan<byte> data) { }

        protected virtual void OnDestroy() => Sandbox?.Events.Unsubscribe(this);
    }
}
