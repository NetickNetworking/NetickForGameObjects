using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Netick
{
    /// <summary>Netick over UDP: one non-blocking socket polled on the host's thread, with sends going out from a
    /// thread of their own unless <see cref="SendThread"/> is off. Connections open with a stateless challenge
    /// handshake and close on silence or a disconnect notice. They only move datagrams: Netick resends what must
    /// arrive. Given a <see cref="Room"/> of a <see cref="RoomService"/>, it is a room (<see cref="ITransportRoom"/>), as
    /// a platform transport is in a Steam or Epic lobby.</summary>
    public sealed class UdpTransport : INetworkTransport, INetworkDialer, ITransportAddresses, ITransportIdentity, ITransportRoom
    {
        // Netick datagrams carry a 1-byte header.

        // Header byte: packet kind in the high nibble, the link's generation in the low nibble.
        private const int KindData       = 0;
        private const int KindKeepalive  = 1;
        private const int KindDisconnect = 4;
        private const int KindRequest    = 5;
        private const int KindChallenge  = 6;
        private const int KindResponse   = 7;
        private const int KindAccept     = 8;
        private const int KindReject     = 9;

        private const uint   Magic         = 0x4E4B3355;   // "NK3U"
        private const byte   Version       = 1;
        private const int    HandshakeSize = 64;           // requests are padded so no reply is larger
        private const int    CookieSize    = 16;
        private const double RetrySeconds  = 0.25;
        private const double KeepAlive     = 0.5;
        private const double CookieWindow  = 5;
        private const int    MaxPerPoll    = 4096;

        private enum LinkState { Requesting, Responding, Connected }

        private sealed class Link
        {
            public int             Id;
            public int             ListIndex     = -1;
            public UdpAddress      Address;
            public IPEndPoint      EndPoint;
            public readonly byte[] NativeAddress = new byte[NativeUdp.AddressBytes];
            public string          Name;
            public LinkState       State;
            public bool            Outgoing, Closed;
            public byte            Generation;
            public ulong           Salt;
            public readonly byte[] Cookie        = new byte[CookieSize];
            public double          LastReceive, LastSend, NextAttempt, Deadline;
            public bool            Held;       // connected, but not a member of the room yet: the host does not know it
            public double          HeldUntil;
            public ulong           Identity;
        }

        private ITransportHost                        _host;
        private readonly UdpSocket                    _socket;
        private readonly Dictionary<int, Link>        _links     = new();
        private readonly Dictionary<UdpAddress, Link> _byAddress = new();
        private readonly List<Link>                   _linkList  = new();
        private readonly List<Link>                   _scratch   = new();
        private readonly List<int>                    _closed    = new();
        private readonly byte[]                       _receive   = new byte[65536];
        private readonly byte[]                       _send      = new byte[65536];
        private readonly byte[]                       _cookieIn  = new byte[34];
        private readonly Random                       _random    = new();
        private readonly HMACSHA256                   _cookieMac;
        private string                                _dialHost;
        private readonly int                          _dialPort;
        private bool                                  _listening;
        private int                                   _nextId    = 1;
        private int                                   _pendingLinks;
        private double                                _now;
        private double                                _nextTick;
        private double                                _reopenAt;

        /// <summary>Seconds without hearing from a connected peer before its connection closes.</summary>
        public float TimeoutSeconds { get; set; } = 5f;

        /// <summary>Seconds a dial keeps trying before <see cref="ConnectFailed"/>.</summary>
        public float ConnectTimeoutSeconds { get; set; } = 5f;

        /// <summary>Connections accepted at once; further peers are refused.</summary>
        public int MaxConnections { get; set; } = 256;

        /// <summary>Receive and send through the OS directly on Windows and Linux, avoiding the managed
        /// socket's allocation per datagram. On by default on Windows; opt-in on Linux. Set before Start.</summary>
        public bool UseNativeSockets { get; set; } = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        /// <summary>Hand datagrams to a send thread of the transport's own, so the calling thread never
        /// waits on the OS to send. On by default; off sends on the calling thread. Set before Start.</summary>
        public bool SendThread { get; set; } = true;

        /// <summary>The bound local port, or 0 before Start.</summary>
        public int LocalPort => _socket.IsOpen ? _socket.LocalPort : 0;

        /// <summary>A dial gave up: the remote ("host:port") and the reason.</summary>
        public event Action<string, string> ConnectFailed;

        /// <summary>An unexpected socket error, or the socket being reopened.</summary>
        public event Action<string> Warning;

        /// <summary>Listens on the port given to Start; dial peers with <see cref="Connect"/>.</summary>
        public UdpTransport()
        {
            _socket = new UdpSocket(message => Warning?.Invoke(message));
            var secret = new byte[32];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(secret);
            _cookieMac = new HMACSHA256(secret);
        }

        /// <summary>Dials <paramref name="host"/>:<paramref name="port"/> when first started; started again, it
        /// dials only what it is told to.</summary>
        public UdpTransport(string host, int port) : this()
        {
            _dialHost = host;
            _dialPort = port;
        }

        private static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

        public void Start(ITransportHost host, bool isServer, int port)
        {
            if (_room != null)
                port = _room.Port;
            _host      = host;
            _listening = port > 0;
            _now       = Now;
            _nextTick  = 0;
            _socket.Open(port, UseNativeSockets, SendThread);
            if (_dialHost != null)
                Connect(_dialHost, _dialPort);
            _dialHost = null;
        }

        /// <summary>Dial another endpoint. Each address holds at most one connection. With port 0, the port is
        /// part of <paramref name="host"/>, as <see cref="RemoteAddress"/> writes it.</summary>
        public void Connect(string host, int port)
        {
            if (_host == null)
                throw new InvalidOperationException("Start the transport before connecting.");
            if (port == 0)
                (host, port) = SplitPort(host);
            var to = UdpAddress.From(new IPEndPoint(Resolve(host), port));
            if (_byAddress.ContainsKey(to))
                return;
            double now  = _now = Now;
            var    link = AddLink(to, outgoing: true);
            link.Name  = $"{host}:{port}";
            link.Salt  = RandomSalt();
            link.State = LinkState.Requesting;
            _pendingLinks++;
            link.Deadline = now + ConnectTimeoutSeconds;
            SendHandshake(link, now);
        }

        public void Poll()
        {
            if (_host == null)
                return;
            double now = _now = Now;
            if (_socket.Dead)
                Reopen(now);
            for (int i = 0; i < MaxPerPoll; i++)
            {
                int length = _socket.Receive(_receive, out var from);
                if (length == 0)
                    break;
                if (length > 0)
                    Dispatch(length, from, now);
                if (_host == null)
                    return;   // a callback stopped the transport
            }

            if (_linkList.Count > 0 && (_pendingLinks > 0 || now >= _nextTick))
                Tick(now);
            if (_host == null)
                return;
            if (_held > 0)
                Admit(now);
            if (_host == null)
                return;
            for (int i = 0; i < _closed.Count && _host != null; i++)
                _host.TransportDisconnected(_closed[i]);
            _closed.Clear();
        }

        public void Send(int connectionId, ReadOnlySpan<byte> data)
        {
            if (!_links.TryGetValue(connectionId, out var link) || link.State != LinkState.Connected)
                return;
            link.LastSend = _now;
            _socket.Send(Header(KindData, link.Generation), data, _send, link.Address, link.EndPoint, link.NativeAddress);
        }

        public void Disconnect(int connectionId)
        {
            if (!_links.TryGetValue(connectionId, out var link))
                return;
            if (link.State == LinkState.Connected)
                SendDisconnect(link);
            Close(link, report: true);
        }

        public void Stop() => Close(notify: true);

        /// <summary>Stop without telling any peer, as a process that died: they find out when their connections
        /// time out.</summary>
        public void Abandon() => Close(notify: false);

        private void Close(bool notify)
        {
            if (_host == null)
                return;
            foreach (var link in _links.Values)
            {
                link.Closed = true;
                if (notify && link.State == LinkState.Connected)
                    SendDisconnect(link);
            }

            _links.Clear();
            _byAddress.Clear();
            _linkList.Clear();
            _closed.Clear();
            _held         = 0;
            _pendingLinks = 0;
            _socket.Close();
            _host = null;
        }

        internal void LoseSocket() => _socket.Kill();

        internal bool NativeActive => _socket.Native;

        // In a room, a link is the host's only once the room lists its far end as a member; until then it is held.

        private const double              AdmitSeconds = 5;
        private RoomServiceClient         _room;
        private int                       _held;
        private readonly List<RoomMember> _roomMembers = new();

        /// <summary>The room this member joined (<see cref="RoomServiceClient.Joined"/>), or null for none. Set it before
        /// starting the sandbox. The transport then listens on the port the member joined with, takes connections
        /// from the room's members only, and the sandbox takes the session's settings from the room, connects to its
        /// members, and follows the room's owner as the session's host.</summary>
        public RoomServiceClient Room
        {
            get => _room;
            set
            {
                if (_host != null)
                    throw new InvalidOperationException("Set the room before starting the transport.");
                _room = value;
            }
        }

        public bool InRoom => _room != null && _room.IsJoined;

        /// <summary>The room owner's identity: its member id plus 1.</summary>
        public ulong RoomOwner => _room != null && _room.TryGetOwner(out uint owner) ? owner + 1ul : 0ul;

        /// <summary>This member's identity in its room: its member id plus 1; 0 outside a room.</summary>
        public ulong LocalIdentity => InRoom ? _room.MemberId + 1ul : 0ul;

        public bool TryGetRemoteIdentity(int connectionId, out ulong identity)
        {
            identity = _links.TryGetValue(connectionId, out Link link) ? link.Identity : 0;
            return identity != 0;
        }

        public bool TryGetSessionSettings(out byte[] settings)
        {
            settings = null;
            return _room != null && _room.TryGetSettings(out settings);
        }

        public void SetSessionSettings(ReadOnlySpan<byte> settings)
        {
            if (_room != null && RoomOwner == LocalIdentity && LocalIdentity != 0)
                _room.SetSettings(settings);
        }

        // Each pair connects once: a member dials the members that joined before it, or only the room's owner.
        public void ConnectToRoom(bool everyone)
        {
            if (!InRoom || _host == null)
                return;
            uint self  = _room.MemberId;
            bool owned = _room.TryGetOwner(out uint owner);
            _room.GetMembers(_roomMembers);
            foreach (RoomMember m in _roomMembers)
                if (m.Id != self && (everyone ? m.Id < self : owned && m.Id == owner))
                    Connect(m.Address, m.Port);
        }

        private void Opened(Link link, double now)
        {
            if (_room == null)
            {
                _host.TransportConnected(link.Id);
                return;
            }

            link.Held      = true;
            link.HeldUntil = now + AdmitSeconds;
            _held++;
            Admit(now);
        }

        private void Admit(double now)
        {
            _scratch.Clear();
            foreach (Link link in _links.Values)
                if (link.Held)
                    _scratch.Add(link);
            foreach (Link link in _scratch)
            {
                if (link.Closed || !link.Held)
                    continue;
                if (_room.TryFindMember(link.EndPoint.Address, link.EndPoint.Port, out uint id))
                {
                    link.Held     = false;
                    link.Identity = id + 1ul;
                    _held--;
                    _host.TransportConnected(link.Id);
                }
                else if (now >= link.HeldUntil)
                {
                    SendDisconnect(link);
                    Close(link, report: false);
                }

                if (_host == null)
                    return;
            }
        }

        /// <summary>When set by <see cref="SimulatedTransport"/>, drops all wire traffic (including keepalives) so connections time out.</summary>
        internal bool DropAll;

        private void Dispatch(int length, in UdpAddress from, double now)
        {
            if (DropAll)
                return;
            int kind = _receive[0] >> 4;
            _byAddress.TryGetValue(from, out var link);
            switch (kind)
            {
                case KindRequest:
                    OnRequest(link, length, from, now);
                    return;
                case KindChallenge:
                    OnChallenge(link, length, now);
                    return;
                case KindResponse:
                    OnResponse(link, length, from, now);
                    return;
                case KindAccept:
                    OnAccept(link, length, now);
                    return;
                case KindReject:
                    if (link != null && link.Outgoing && link.State != LinkState.Connected && length >= 10 && Read64(1) == link.Salt)
                        Fail(link, _receive[9] == 1 ? "refused: the server is full" : "refused", _receive[9] == 1 ? ConnectionFailedReason.ServerFull : ConnectionFailedReason.Refused);
                    return;
            }

            if (link == null || link.State != LinkState.Connected || (_receive[0] & 15) != link.Generation)
                return;
            link.LastReceive = now;
            if (link.Held && kind != KindDisconnect)
                return;   // the host does not know it yet: what Netick must deliver comes again
            switch (kind)
            {
                case KindData:
                    _host.ReceivePacket(link.Id, new ReadOnlySpan<byte>(_receive, 1, length - 1));
                    break;
                case KindDisconnect:
                    Close(link, report: true);
                    break;
            }
        }

        private void OnRequest(Link link, int length, in UdpAddress from, double now)
        {
            if (!_listening || !ValidHandshake(length))
                return;
            ulong salt = Read64(6);
            if (link != null && link.State == LinkState.Connected && link.Salt == salt)
                return;
            if (link != null && link.Outgoing && link.State != LinkState.Connected)
            {
                // Both sides are dialing each other: the dial with the larger salt goes ahead.
                if (salt < link.Salt)
                    return;
                Forget(link);
            }

            _send[0] = Header(KindChallenge, 0);
            Write64(_send, 1, salt);
            Cookie(from, salt, Bucket(now), _send.AsSpan(9, CookieSize));
            Transmit(from, null, 9 + CookieSize, now);
        }

        private void OnChallenge(Link link, int length, double now)
        {
            if (link == null || !link.Outgoing || link.State == LinkState.Connected || length < 9 + CookieSize || Read64(1) != link.Salt)
                return;
            Buffer.BlockCopy(_receive, 9, link.Cookie, 0, CookieSize);
            link.State = LinkState.Responding;
            SendHandshake(link, now);
        }

        private void OnResponse(Link link, int length, in UdpAddress from, double now)
        {
            if (!_listening || !ValidHandshake(length))
                return;
            ulong              salt   = Read64(6);
            ReadOnlySpan<byte> cookie = new(_receive, 14, CookieSize);
            if (!CookieMatches(from, salt, cookie, Bucket(now)) && !CookieMatches(from, salt, cookie, Bucket(now) - 1))
                return;
            if (link != null)
            {
                if (!link.Outgoing && link.State == LinkState.Connected && link.Salt == salt)
                {
                    SendAccept(link, now);
                    return;
                }

                if (link.Outgoing && link.State != LinkState.Connected)
                {
                    if (salt < link.Salt)
                        return;
                    Forget(link);
                }
                else
                    Close(link, report: true);
            }

            if (_links.Count >= MaxConnections)
            {
                _send[0] = Header(KindReject, 0);
                Write64(_send, 1, salt);
                _send[9] = 1;
                Transmit(from, null, 10, now);
                return;
            }

            link             = AddLink(from, outgoing: false);
            link.Salt        = salt;
            link.Generation  = (byte)(1 + _random.Next(15));
            link.State       = LinkState.Connected;
            link.LastReceive = now;
            SendAccept(link, now);
            Opened(link, now);
        }

        private void OnAccept(Link link, int length, double now)
        {
            if (link == null || !link.Outgoing || link.State == LinkState.Connected || length < 9 || Read64(1) != link.Salt)
                return;
            link.Generation = (byte)(_receive[0] & 15);
            if (link.State != LinkState.Connected)
                _pendingLinks--;
            link.State       = LinkState.Connected;
            link.LastReceive = now;
            Opened(link, now);
        }

        private bool ValidHandshake(int length)
            => length >= HandshakeSize && Read32(1) == Magic && _receive[5] == Version;

        private void Tick(double now)
        {
            if (_pendingLinks == 0)
            {
                double step = Math.Min(0.05, TimeoutSeconds * 0.25);
                _nextTick = now + (step > 0.001 ? step : 0.001);
                for (int i = _linkList.Count - 1; i >= 0; i--)
                {
                    Link link = _linkList[i];
                    if (now - link.LastReceive > TimeoutSeconds)
                    {
                        Close(link, report: true);
                        continue;
                    }

                    if (now - link.LastSend >= KeepAlive)
                    {
                        _send[0] = Header(KindKeepalive, link.Generation);
                        Transmit(link, 1, now);
                    }
                }

                return;
            }

            _scratch.Clear();
            _scratch.AddRange(_linkList);
            foreach (var link in _scratch)
            {
                if (_host == null)
                    return;
                if (link.Closed)
                    continue;
                if (link.State != LinkState.Connected)
                {
                    if (now >= link.Deadline)
                        Fail(link, "timed out", ConnectionFailedReason.Timeout);
                    else if (now >= link.NextAttempt)
                        SendHandshake(link, now);
                    continue;
                }

                if (now - link.LastReceive > TimeoutSeconds)
                {
                    Close(link, report: true);
                    continue;
                }

                if (now - link.LastSend >= KeepAlive)
                {
                    _send[0] = Header(KindKeepalive, link.Generation);
                    Transmit(link, 1, now);
                }
            }
        }

        // The system closed the socket (a suspended iOS app): reopen on the same port so links survive.
        private void Reopen(double now)
        {
            if (now < _reopenAt)
                return;
            _reopenAt = now + 1;
            int port = _socket.LocalPort;
            if (TryOpen(port) || (!_listening && TryOpen(0)))
                Warning?.Invoke($"UDP socket closed by the system; reopened on port {_socket.LocalPort}.");
            else
                Warning?.Invoke($"UDP socket closed by the system; reopening port {port} failed, retrying.");
        }

        private bool TryOpen(int port)
        {
            try
            {
                _socket.Open(port, UseNativeSockets, SendThread);
                return true;
            }
            catch (SocketException)
            {
                return false;
            }
        }

        private void SendHandshake(Link link, double now)
        {
            bool respond = link.State == LinkState.Responding;
            Array.Clear(_send, 0, HandshakeSize);
            _send[0] = Header(respond ? KindResponse : KindRequest, 0);
            Write32(_send, 1, Magic);
            _send[5] = Version;
            Write64(_send, 6, link.Salt);
            if (respond)
                Buffer.BlockCopy(link.Cookie, 0, _send, 14, CookieSize);
            link.NextAttempt = now + RetrySeconds;
            Transmit(link, HandshakeSize, now);
        }

        private void SendAccept(Link link, double now)
        {
            _send[0] = Header(KindAccept, link.Generation);
            Write64(_send, 1, link.Salt);
            Transmit(link, 9, now);
        }

        // Unacknowledged: sent a few times so one loss does not leave the peer waiting for a timeout.
        private void SendDisconnect(Link link)
        {
            if (DropAll)
                return;
            _send[0] = Header(KindDisconnect, link.Generation);
            for (int i = 0; i < 3; i++)
                _socket.Send(_send, 1, link.Address, link.EndPoint, link.NativeAddress);
        }

        private void Transmit(Link link, int length, double now)
        {
            link.LastSend = now;
            if (DropAll)
                return;
            _socket.Send(_send, length, link.Address, link.EndPoint, link.NativeAddress);
        }

        private void Transmit(in UdpAddress to, IPEndPoint endPoint, int length, double now)
        {
            if (DropAll)
                return;
            _socket.Send(_send, length, to, endPoint);
        }

        /// <summary>The remote's IP address and port, as "203.0.113.5:7777"; an IPv4 remote on a dual-stack
        /// socket is written as IPv4.</summary>
        public string RemoteAddress(int connectionId)
        {
            if (!_links.TryGetValue(connectionId, out Link link))
                return null;
            IPAddress ip = link.EndPoint.Address;
            return new IPEndPoint(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip, link.EndPoint.Port).ToString();
        }

        private static (string host, int port) SplitPort(string address)
        {
            int  colon = address.LastIndexOf(':');
            bool v6    = address.StartsWith("[");
            if (colon <= 0 || (!v6 && address.IndexOf(':') != colon) || (v6 && address[colon - 1] != ']') ||
                !int.TryParse(address.Substring(colon + 1), out int port))
                throw new ArgumentException($"'{address}' names no port.", nameof(address));
            return (v6 ? address.Substring(1, colon - 2) : address.Substring(0, colon), port);
        }

        private Link AddLink(in UdpAddress address, bool outgoing)
        {
            var link = new Link
            {
                Id        = _nextId++,
                ListIndex = _linkList.Count,
                Address   = address,
                EndPoint  = address.ToEndPoint(_socket.IPv4Only),
                Outgoing  = outgoing,
            };
            address.WriteNative(link.NativeAddress, NativeUdp.Inet6);
            link.Name = link.EndPoint.ToString();
            _links.Add(link.Id, link);
            _byAddress.Add(address, link);
            _linkList.Add(link);
            return link;
        }

        private void Close(Link link, bool report)
        {
            if (link.Closed)
                return;
            link.Closed = true;
            if (link.State != LinkState.Connected)
                _pendingLinks--;
            _links.Remove(link.Id);
            _byAddress.Remove(link.Address);
            int idx  = link.ListIndex;
            int last = _linkList.Count - 1;
            if (idx >= 0 && idx <= last)
            {
                Link moved = _linkList[last];
                _linkList[idx]  = moved;
                moved.ListIndex = idx;
                _linkList.RemoveAt(last);
            }

            link.ListIndex = -1;
            if (link.Held)
                _held--;
            else if (report && link.State == LinkState.Connected)
                _closed.Add(link.Id);
        }

        // A dial that yields to the peer's own dial never reported anything, so it leaves silently.
        private void Forget(Link link) => Close(link, report: false);

        private void Fail(Link link, string reason, ConnectionFailedReason why)
        {
            Close(link, report: false);
            ConnectFailed?.Invoke(link.Name, reason);
            _host?.TransportConnectFailed(why);
        }

        private IPAddress Resolve(string host)
        {
            if (host == "localhost")
                return IPAddress.Loopback;
            if (IPAddress.TryParse(host, out var address))
                return address;
            // Prefer IPv6: on IPv6-only (NAT64) networks the resolver synthesizes it.
            bool      allowV6 = !_socket.IPv4Only && Socket.OSSupportsIPv6;
            IPAddress v4      = null;
            foreach (var candidate in Dns.GetHostAddresses(host))
            {
                if (candidate.AddressFamily == AddressFamily.InterNetworkV6 && allowV6)
                    return candidate;
                v4 ??= candidate.AddressFamily == AddressFamily.InterNetwork ? candidate : null;
            }

            return v4 ?? throw new ArgumentException($"Cannot resolve '{host}'.", nameof(host));
        }

        private unsafe ulong RandomSalt()
        {
            ulong salt;
            _random.NextBytes(new Span<byte>(&salt, sizeof(ulong)));
            return salt;
        }

        private static long Bucket(double now) => (long)(now / CookieWindow);

        // The cookie proves the requester receives at its address. It costs the listener no state.
        private void Cookie(in UdpAddress from, ulong salt, long bucket, Span<byte> cookie)
        {
            Write64(_cookieIn, 0, from.High);
            Write64(_cookieIn, 8, from.Low);
            Write16(_cookieIn, 16, from.Port);
            Write64(_cookieIn, 18, salt);
            Write64(_cookieIn, 26, (ulong)bucket);
            Span<byte> mac = stackalloc byte[32];
            _cookieMac.TryComputeHash(_cookieIn, mac, out _);
            mac.Slice(0, CookieSize).CopyTo(cookie);
        }

        private bool CookieMatches(in UdpAddress from, ulong salt, ReadOnlySpan<byte> cookie, long bucket)
        {
            Span<byte> expected = stackalloc byte[CookieSize];
            Cookie(from, salt, bucket, expected);
            int diff = 0;
            for (int i = 0; i < CookieSize; i++)
                diff |= expected[i] ^ cookie[i];
            return diff == 0;
        }

        private static byte Header(int kind, byte generation) => (byte)((kind << 4) | generation);

        private ushort Read16(int at) => (ushort)(_receive[at] | _receive[at + 1] << 8);
        private uint   Read32(int at) => (uint)(Read16(at) | Read16(at + 2) << 16);
        private ulong  Read64(int at) => Read32(at) | (ulong)Read32(at + 4) << 32;

        private static void Write16(byte[] buffer, int at, ushort value)
        {
            buffer[at]     = (byte)value;
            buffer[at + 1] = (byte)(value >> 8);
        }

        private static void Write32(byte[] buffer, int at, uint value)
        {
            Write16(buffer, at, (ushort)value);
            Write16(buffer, at + 2, (ushort)(value >> 16));
        }

        private static void Write64(byte[] buffer, int at, ulong value)
        {
            Write32(buffer, at, (uint)value);
            Write32(buffer, at + 4, (uint)(value >> 32));
        }
    }
}
