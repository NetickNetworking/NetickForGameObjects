using System;

namespace Netick.Unity
{
    /// <summary>A client asking to connect to this server or host, with the bytes it sent
    /// (<see cref="NetworkSandbox.SetConnectionData"/>): a password, a ticket, an account token. Decide with
    /// <see cref="Accept"/> or <see cref="Refuse"/> in <see cref="NetworkCallbacks.OnConnectRequest"/>, or
    /// <see cref="Defer"/> and decide later, within <see cref="NetworkSandbox.CompatibilityTimeoutSeconds"/>
    /// of the connection opening. A request nobody decides or defers is accepted.</summary>
    public sealed class NetworkConnectionRequest
    {
        private readonly byte[] _data;

        internal readonly int Link;

        internal NetworkConnectionRequest(NetworkSandbox sandbox, int link, ulong identity, string address, bool spectator, ReadOnlySpan<byte> data)
        {
            Sandbox     = sandbox;
            Link        = link;
            Identity    = identity;
            Address     = address;
            IsSpectator = spectator;
            _data       = data.ToArray();
        }

        public NetworkSandbox Sandbox { get; }

        /// <summary>The bytes the member connected with; empty when it sent none.</summary>
        public ReadOnlySpan<byte> Data => _data;

        /// <summary>Who the member says it is: its platform id with a platform transport, else the token
        /// its sandbox made or was given (<see cref="SandboxLaunchData.Identity"/>).</summary>
        public ulong Identity { get; }

        /// <summary>Where the member's connection comes from, as <see cref="NetworkSandbox.GetAddress"/> writes it: an IP
        /// address and port with UDP, a SteamID with Steam. Null when the transport cannot say.</summary>
        public string Address { get; }

        /// <summary>It asks to watch the session as a spectator, not to play in it.</summary>
        public bool IsSpectator { get; }

        /// <summary><see cref="Accept"/> or <see cref="Refuse"/> was called; later calls do nothing.</summary>
        public bool IsDecided { get; private set; }

        /// <summary><see cref="Defer"/> was called: the request waits for a decision.</summary>
        public bool IsDeferred { get; private set; }

        /// <summary>Let the member in, unless the session has filled up meanwhile; it is refused as
        /// <see cref="ConnectionFailedReason.ServerFull"/> then.</summary>
        public void Accept() => Decide(true, default);

        /// <summary>Turn the member away. It reports <see cref="ConnectionFailedReason.Refused"/> and can read
        /// <paramref name="reason"/>, up to 512 bytes, with <see cref="NetworkSandbox.TryGetConnectionRefusalData"/>.</summary>
        public void Refuse(ReadOnlySpan<byte> reason = default) => Decide(false, reason);

        /// <summary>Decide later, such as once a ticket has been checked with a service.</summary>
        public void Defer()
        {
            if (!IsDecided)
                IsDeferred = true;
        }

        private void Decide(bool accept, ReadOnlySpan<byte> reason)
        {
            if (IsDecided)
                return;
            if (reason.Length > NetickControl.MaxData)
                throw new ArgumentException($"A refusal carries at most {NetickControl.MaxData} bytes.", nameof(reason));
            IsDecided = true;
            Sandbox.DecideRequest(this, accept, reason);
        }
    }
}
