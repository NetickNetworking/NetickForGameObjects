using System;

namespace Netick
{
    /// <summary>Why a connection this peer asked for never opened.</summary>
    public enum ConnectionFailedReason
    {
        /// <summary>The remote did not answer in time.</summary>
        Timeout,
        /// <summary>The remote turned it down: its transport, or its game when asked to approve it.</summary>
        Refused,
        /// <summary>The remote has no room for another member.</summary>
        ServerFull,
        /// <summary>The two do not run the same build: a different game or Netick version, or settings
        /// that must match.</summary>
        Incompatible
    }

    /// <summary>Receives a transport's connection events and data. The host polls the transport once per
    /// frame; every callback runs inside <see cref="INetworkTransport.Poll"/>.</summary>
    public interface ITransportHost
    {
        /// <summary>A connection to a remote endpoint is open: datagrams can go both ways.</summary>
        void TransportConnected(int connectionId);

        /// <summary>A connection this transport dialed never opened.</summary>
        void TransportConnectFailed(ConnectionFailedReason reason);

        /// <summary>A connection reported by <see cref="TransportConnected"/> closed.</summary>
        void TransportDisconnected(int connectionId);

        /// <summary>A datagram sent with <see cref="INetworkTransport.Send"/> arrived.</summary>
        void ReceivePacket(int connectionId, ReadOnlySpan<byte> data);
    }

    /// <summary>Moves Netick datagrams for one host and reports its connections to it; the host (a sandbox, or a loop
    /// of your own) decides whom to admit, as the core does no socket I/O. <see cref="Send"/> may drop, duplicate, or
    /// reorder datagrams: Netick makes what must arrive arrive, its handshake included.</summary>
    public interface INetworkTransport
    {
        /// <summary>Begin listening on <paramref name="port"/> (0 = none) and dialing any configured remote.</summary>
        void Start(ITransportHost host, bool isServer, int port);

        /// <summary>Deliver received traffic and connection events to the host.</summary>
        void Poll();

        /// <summary>Send one Netick datagram on a connection.</summary>
        void Send(int connectionId, ReadOnlySpan<byte> data);

        /// <summary>Close a connection. The host learns of it from <see cref="ITransportHost.TransportDisconnected"/>.</summary>
        void Disconnect(int connectionId);

        /// <summary>Close every connection and release the transport's resources.</summary>
        void Stop();
    }

    /// <summary>A transport that can dial another endpoint after it started.</summary>
    public interface INetworkDialer
    {
        /// <summary>Open a connection to <paramref name="address"/>:<paramref name="port"/>; the host hears of it
        /// through <see cref="ITransportHost.TransportConnected"/>.</summary>
        void Connect(string address, int port);
    }

    /// <summary>A transport that can say where each connection leads. A dialer among them dials such an address
    /// again with <see cref="INetworkDialer.Connect"/>(address, 0).</summary>
    public interface ITransportAddresses
    {
        /// <summary>The remote end of an open connection, written the transport's way: an IP address and port, a
        /// platform user id. Null when it does not know. Asked once per connection.</summary>
        string RemoteAddress(int connectionId);
    }

    /// <summary>A transport whose platform knows who is on each connection, such as Steam or Epic peer-to-peer
    /// networking. The host takes its platform id as its identity and holds every remote to its own.</summary>
    public interface ITransportIdentity
    {
        /// <summary>This machine's platform id; 0 when it has none.</summary>
        ulong LocalIdentity { get; }

        /// <summary>The platform id of the remote on a connection; false when the platform does not know it.</summary>
        bool TryGetRemoteIdentity(int connectionId, out ulong identity);
    }

    /// <summary>A transport whose sessions live in a platform room, such as a Steam or Epic lobby. It
    /// connects only the room's members, by their platform ids (<see cref="ITransportIdentity"/>, which it
    /// implements too). The host keeps the session's settings in the room, so a member that joins starts
    /// from them, and follows the room's owner as the session's host. Peer-to-peer sessions always live in a room; host-client
    /// sessions may, for host migration.</summary>
    public interface ITransportRoom
    {
        /// <summary>Whether this member is in a room. A peer starts only in one; a client or server without one works as with
        /// any other transport.</summary>
        bool InRoom { get; }

        /// <summary>The platform id of the room's owner, as this member last heard; 0 while there is none.</summary>
        ulong RoomOwner { get; }

        /// <summary>The session settings the room holds; false while it holds none.</summary>
        bool TryGetSessionSettings(out byte[] settings);

        /// <summary>Keep the session settings in the room. The host calls it as the room's owner.</summary>
        void SetSessionSettings(ReadOnlySpan<byte> settings);

        /// <summary>Connect to the room's owner or, with <paramref name="everyone"/>, to every other member,
        /// leaving open the connections it already has.</summary>
        void ConnectToRoom(bool everyone);
    }
}
