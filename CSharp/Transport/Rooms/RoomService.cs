using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace Netick
{
    /// <summary>Which member a room makes the room's owner when the room's owner leaves.</summary>
    public enum RoomPromotion
    {
        /// <summary>The member that joined first.</summary>
        Oldest,

        /// <summary>Any member, at random.</summary>
        Random,
    }

    /// <summary>A member of a room, as a room service sees it.</summary>
    public readonly struct RoomMember
    {
        /// <summary>Unique in its room for as long as the room lasts, counting from 0: usable as the member's peer id.</summary>
        public readonly uint Id;

        /// <summary>The name it joined with.</summary>
        public readonly string Name;

        /// <summary>The IP address the service sees it at, and the UDP port its transport listens on.</summary>
        public readonly string Address;

        public readonly int Port;

        /// <summary>The service has not heard from it lately: it may have crashed, and is dropped once
        /// <see cref="RoomService.DetectSeconds"/> pass. Only a service's own view says so.</summary>
        public readonly bool Silent;

        internal RoomMember(uint id, string name, string address, int port, bool silent)
        {
            Id      = id;
            Name    = name;
            Address = address;
            Port    = port;
            Silent  = silent;
        }

        public override string ToString() => $"{Name} (member {Id}, {Address}:{Port})";
    }

    /// <summary>One room of a <see cref="RoomService"/>, at the moment it was asked for.</summary>
    public sealed class RoomServiceRoom
    {
        public string       Name     { get; internal set; }
        public bool         HasOwner { get; internal set; }
        public uint         Owner    { get; internal set; }
        public RoomMember[] Members  { get; internal set; }
    }

    /// <summary>A small room service for testing host migration and peer-to-peer sessions without a platform
    /// such as Steam or Epic: members join a room by name, the room keeps the session's settings, and when the
    /// room's owner leaves it makes another member the room's owner, which every member then follows as the session's host.
    /// It notices a member that crashed only after <see cref="DetectSeconds"/>, as platform lobbies do, and
    /// tells members of each change after <see cref="ServiceDelaySeconds"/>. Members reach it over TCP with a
    /// <see cref="RoomServiceClient"/>; their game traffic goes between them directly, over UDP. It is for testing only: it has no
    /// accounts, security or NAT traversal, so it runs on a development machine or a LAN, and a released game uses a
    /// platform lobby instead.</summary>
    public sealed class RoomService : IDisposable
    {
        // One thread serves every connection: Select over the listener and the members' sockets, then the timers.

        /// <summary>The port a room service listens on unless told otherwise.</summary>
        public const int DefaultPort = 7010;

        private sealed class Member
        {
            public uint      Id;
            public string    Name;
            public IPAddress Ip;
            public int       Port;
            public Peer      Peer;
            public double    LastHeard;
            public double    NotifyAt = -1;
            public bool      Welcomed;
        }

        private sealed class Peer
        {
            public Socket                   Socket;
            public readonly RoomFrameReader Reader = new();
            public Member                   Member;
            public Room                     Room;
        }

        private sealed class Room
        {
            public string                Name;
            public readonly List<Member> Members = new();
            public Member                Owner;
            public byte[]                Settings;
            public uint                  NextId;
        }

        private readonly object                   _lock   = new();
        private readonly Dictionary<string, Room> _rooms  = new();
        private readonly Dictionary<Socket, Peer> _peers  = new();
        private readonly List<Socket>             _ready  = new();
        private readonly List<string>             _log    = new();
        private readonly RoomFrameWriter          _writer = new();
        private readonly System.Random            _random = new();
        private readonly int                      _port;
        private Socket                            _listener;
        private Thread                            _thread;
        private volatile bool                     _stop;
        private readonly double                   _start  = Now;

        /// <summary>A service for port <paramref name="port"/>; <see cref="Start"/> starts it.</summary>
        public RoomService(int port = DefaultPort) => _port = port;

        /// <summary>The port it listens on, once started.</summary>
        public int Port { get; private set; }

        public bool IsRunning => _thread != null && !_stop;

        /// <summary>Which member becomes the room's owner when the room's owner leaves.</summary>
        public RoomPromotion Promotion { get; set; } = RoomPromotion.Oldest;

        /// <summary>Seconds before members hear of a change, as a platform's service takes.</summary>
        public float ServiceDelaySeconds { get; set; } = 0.15f;

        /// <summary>Seconds of silence before a member counts as gone: one that crashed, or lost its connection to the
        /// service. A member that leaves is gone at once.</summary>
        public float DetectSeconds { get; set; } = 4f;

        /// <summary>A line about each join, leave, timeout and promotion, raised on the service's thread.</summary>
        public event Action<string> Log;

        private static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

        private int _run;

        /// <summary>Listen and serve on a thread of its own. Throws when the port is taken.</summary>
        public void Start()
        {
            if (_thread != null)
                throw new InvalidOperationException("The room service is already started.");
            var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                listener.Bind(new IPEndPoint(IPAddress.Any, _port));
                listener.Listen(64);
            }
            catch
            {
                listener.Close();
                throw;
            }

            _listener = listener;
            Port      = ((IPEndPoint)listener.LocalEndPoint).Port;
            _stop     = false;
            int run = ++_run;
            _thread = new Thread(() => Serve(listener, run)) { IsBackground = true, Name = "Netick room service" };
            _thread.Start();
            Say($"listening on port {Port}");
        }

        /// <summary>Close every connection and stop. Members find the service gone, and their rooms keep the last state they heard.</summary>
        public void Stop()
        {
            Thread thread = _thread;
            if (thread == null)
                return;
            _stop = true;
            Socket listener = _listener;
            _listener = null;
            listener?.Close();
            thread.Join(2000);
            _thread = null;
        }

        public void Dispose() => Stop();

        /// <summary>Its rooms and their members, as they are now.</summary>
        public List<RoomServiceRoom> GetRooms()
        {
            var rooms = new List<RoomServiceRoom>();
            lock (_lock)
                foreach (Room room in _rooms.Values)
                {
                    var members = new RoomMember[room.Members.Count];
                    for (int i = 0; i < members.Length; i++)
                        members[i] = Describe(room.Members[i], Now);
                    rooms.Add(new RoomServiceRoom { Name = room.Name, HasOwner = room.Owner != null, Owner = room.Owner?.Id ?? 0, Members = members });
                }

            return rooms;
        }

        /// <summary>The latest lines of its log, oldest first: up to the last 200.</summary>
        public void GetLog(List<string> into)
        {
            into.Clear();
            lock (_lock)
                into.AddRange(_log);
        }

        private RoomMember Describe(Member m, double now)
            => new(m.Id, m.Name, m.Ip.ToString(), m.Port, m.Peer == null || now - m.LastHeard > RoomProtocol.HeartbeatSeconds * 3);

        private void Serve(Socket listener, int run)
        {
            try
            {
                while (!_stop && _run == run)
                {
                    _ready.Clear();
                    _ready.Add(listener);
                    foreach (Socket s in _peers.Keys)
                        _ready.Add(s);
                    Socket.Select(_ready, null, null, 20_000);
                    lock (_lock)
                    {
                        foreach (Socket s in _ready)
                            if (s == listener)
                                Accept(listener);
                            else if (_peers.TryGetValue(s, out Peer p))
                                Read(p);
                        double now = Now;
                        Expire(now);
                        Notify(now);
                    }
                }
            }
            catch (Exception e)
            {
                if (!_stop)
                    Say($"stopped: {e.Message}");
            }
            finally
            {
                lock (_lock)
                    if (_run == run)
                    {
                        foreach (Socket s in _peers.Keys)
                            s.Close();
                        _peers.Clear();
                        _rooms.Clear();
                        _stop = true;
                    }

                listener.Close();
            }
        }

        private void Accept(Socket listener)
        {
            try
            {
                Socket socket = listener.Accept();
                socket.NoDelay     = true;
                socket.SendTimeout = 1000;
                _peers.Add(socket, new Peer { Socket = socket });
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
                // the caller gave up before it was accepted, or the service is stopping
            }
        }

        private void Read(Peer p)
        {
            if (p.Reader.Receive(p.Socket) <= 0)
            {
                Drop(p, "lost its connection to the service");
                return;
            }

            while (p.Socket != null && p.Reader.TryNext(out byte kind, out ReadOnlySpan<byte> payload))
                Handle(p, kind, payload);
            if (p.Socket != null && p.Reader.Malformed)
                Drop(p, "sent a malformed frame");
        }

        private void Handle(Peer p, byte kind, ReadOnlySpan<byte> payload)
        {
            double now = Now;
            if (p.Member != null)
                p.Member.LastHeard = now;
            switch (kind)
            {
                case RoomProtocol.Join when p.Member == null:
                    Join(p, payload, now);
                    break;
                case RoomProtocol.Settings when p.Member != null && p.Room.Owner == p.Member:
                    {
                        var                parser   = new RoomFrameParser(payload);
                        ReadOnlySpan<byte> settings = parser.Bytes();
                        if (parser.Ok)
                        {
                            p.Room.Settings = settings.ToArray();
                            Changed(p.Room, now);
                        }

                        break;
                    }
                case RoomProtocol.Leave when p.Member != null:
                    Remove(p.Room, p.Member, "left", now);
                    break;
            }
        }

        private void Join(Peer p, ReadOnlySpan<byte> payload, double now)
        {
            var    read    = new RoomFrameParser(payload);
            int    version = read.U16();
            int    port    = read.U16();
            string name    = read.Text();
            string room    = read.Text();
            string refusal = !read.Ok ? "a malformed join"
                           : version != RoomProtocol.Version ? $"another version of the room service protocol ({version}, this service speaks {RoomProtocol.Version})"
                           : port <= 0 ? "no UDP port"
                           : name.Length > RoomProtocol.MaxName ? "a member name longer than 64 characters"
                           : room.Length == 0 || room.Length > RoomProtocol.MaxName ? "no room name, or one longer than 64 characters"
                           : null;
            if (refusal != null)
            {
                _writer.Begin(RoomProtocol.Refused).Text(refusal).Send(p.Socket);
                Drop(p, null);
                return;
            }

            IPEndPoint remote = null;
            try
            {
                remote = p.Socket.RemoteEndPoint as IPEndPoint;
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
            }

            if (remote == null)
            {
                Drop(p, "lost its connection to the service");
                return;
            }

            if (!_rooms.TryGetValue(room, out Room r))
                _rooms.Add(room, r = new Room { Name = room });
            var m = new Member
            {
                Id        = r.NextId++,
                Name      = name.Length > 0 ? name : $"Member {r.NextId - 1}",
                Ip        = RoomProtocol.Plain(remote.Address),
                Port      = port,
                Peer      = p,
                LastHeard = now,
            };
            p.Member = m;
            p.Room   = r;
            r.Members.Add(m);
            r.Owner ??= m;
            Say($"{r.Name}: {m.Name} joined as member {m.Id} at {m.Ip}:{m.Port}{(r.Owner == m ? ", and owns the room" : "")}");
            Changed(r, now);
        }

        // A dropped connection is a member gone silent: the room notices once DetectSeconds pass.
        private void Drop(Peer p, string why)
        {
            if (p.Socket == null)
                return;
            _peers.Remove(p.Socket);
            p.Socket.Close();
            p.Socket = null;
            if (p.Member == null || !p.Room.Members.Contains(p.Member))
                return;
            p.Member.Peer = null;
            if (why != null)
                Say($"{p.Room.Name}: {p.Member.Name} {why}; the room notices in {DetectSeconds:0.##} s");
        }

        private void Expire(double now)
        {
            foreach (Room r in _rooms.Values)
                for (int i = r.Members.Count - 1; i >= 0; i--)
                    if (now - r.Members[i].LastHeard >= DetectSeconds)
                        Remove(r, r.Members[i], "timed out", now);
            _gone.Clear();
            foreach (Room r in _rooms.Values)
                if (r.Members.Count == 0)
                    _gone.Add(r.Name);
            foreach (string name in _gone)
                _rooms.Remove(name);
        }

        private readonly List<string> _gone = new();

        private void Remove(Room r, Member m, string how, double now)
        {
            if (!r.Members.Remove(m))
                return;
            if (m.Peer != null)
            {
                Peer p = m.Peer;
                m.Peer   = null;
                p.Member = null;
                Drop(p, null);
            }

            Say($"{r.Name}: {m.Name} {how}");
            if (r.Owner == m)
            {
                r.Owner = r.Members.Count == 0 ? null : Promotion == RoomPromotion.Oldest ? r.Members[0] : r.Members[_random.Next(r.Members.Count)];
                if (r.Owner != null)
                    Say($"{r.Name}: {r.Owner.Name} owns the room now");
            }

            Changed(r, now);
        }

        private void Changed(Room r, double now)
        {
            foreach (Member m in r.Members)
                if (m.NotifyAt < 0)
                    m.NotifyAt = now + ServiceDelaySeconds;
        }

        private void Notify(double now)
        {
            foreach (Room r in _rooms.Values)
                foreach (Member m in r.Members)
                {
                    if (m.NotifyAt < 0 || now < m.NotifyAt)
                        continue;
                    m.NotifyAt = -1;
                    if (m.Peer == null)
                        continue;
                    if (!m.Welcomed)
                    {
                        _writer.Begin(RoomProtocol.Welcome).U32(m.Id).Send(m.Peer.Socket);
                        m.Welcomed = true;
                    }

                    _writer.Begin(RoomProtocol.State).U32(r.Owner?.Id ?? RoomProtocol.NoOwner).Bytes(r.Settings ?? Array.Empty<byte>()).U16(r.Members.Count);
                    foreach (Member o in r.Members)
                        _writer.U32(o.Id).Text(o.Name).Text(o.Ip.ToString()).U16(o.Port);
                    if (!_writer.End(out _))
                        continue;
                    if (!_writer.Send(m.Peer.Socket))
                        Drop(m.Peer, "lost its connection to the service");
                }
        }

        private void Say(string line)
        {
            line = $"[{Now - _start,7:0.00}] {line}";
            lock (_lock)
            {
                _log.Add(line);
                if (_log.Count > 200)
                    _log.RemoveAt(0);
            }

            Log?.Invoke(line);
        }
    }
}
