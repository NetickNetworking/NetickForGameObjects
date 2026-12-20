using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Netick
{
    /// <summary>One member's place in a room of a <see cref="RoomService"/>, for testing while you develop. Join, wait for <see cref="Joined"/>,
    /// then give it to a <see cref="UdpTransport"/> as its <see cref="UdpTransport.Room"/> before starting the
    /// sandbox: the sandbox takes the session's settings from the room, connects to its members, and follows the
    /// room's owner as the session's host, as it does in a Steam or Epic lobby. Use <see cref="MemberId"/> as the
    /// member's peer id. Talks to the service on a thread of its own; every member reads from any thread.</summary>
    public sealed class RoomServiceClient : IDisposable
    {
        // Connects, sends Join, then heartbeats while it reads the service's Welcome and State messages; the state is
        // swapped whole under the lock, so readers never see half of one.

        private readonly object                     _lock        = new();
        private readonly TaskCompletionSource<bool> _joined      = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Queue<byte[]>              _settingsOut = new();
        private readonly string                     _service;
        private Thread                              _thread;
        private Socket                              _socket;
        private bool                                _connecting;
        private volatile bool                       _stop, _leave;
        private RoomMember[]                        _members     = Array.Empty<RoomMember>();
        private IPAddress[]                         _ips         = Array.Empty<IPAddress>();
        private uint                                _owner       = RoomProtocol.NoOwner;
        private byte[]                              _settings;
        private uint                                _memberId;
        private bool                                _welcomed, _isJoined;
        private string                              _error;

        private RoomServiceClient(string service, string room, string name, int port)
        {
            _service = service;
            RoomName = room;
            Name     = string.IsNullOrEmpty(name) ? "" : name;
            Port     = port > 0 ? port : FreeUdpPort();
        }

        /// <summary>Join the room named <paramref name="room"/> on the service at <paramref name="service"/> ("host" or
        /// "host:port"; port <see cref="RoomService.DefaultPort"/> by default), creating the room when it has no members.
        /// The member's transport will listen on <paramref name="port"/>, by default a free one. Returns at once; await
        /// <see cref="Joined"/>.</summary>
        public static RoomServiceClient Join(string service, string room, string name = null, int port = 0)
        {
            if (string.IsNullOrEmpty(room) || room.Length > RoomProtocol.MaxName)
                throw new ArgumentException("A room needs a name of 1 to 64 characters.", nameof(room));
            var client = new RoomServiceClient(service, room, name, port);
            client._thread = new Thread(client.Run) { IsBackground = true, Name = $"Netick room {room}" };
            client._thread.Start();
            return client;
        }

        /// <summary>Completes once the service has taken the member into the room; fails when it cannot reach the
        /// service or the service refuses it (<see cref="Error"/> says why).</summary>
        public Task Joined => _joined.Task;

        public string RoomName { get; }

        /// <summary>The name it joined with; the service names a member that gave none.</summary>
        public string Name { get; }

        /// <summary>The UDP port this member's transport listens on, which the other members dial.</summary>
        public int Port { get; }

        /// <summary>In the room, and still connected to the service.</summary>
        public bool IsJoined
        {
            get
            {
                lock (_lock)
                    return _isJoined;
            }
        }

        /// <summary>Why it could not join, or lost the service; null while all is well.</summary>
        public string Error
        {
            get
            {
                lock (_lock)
                    return _error;
            }
        }

        /// <summary>Its id in the room, from 0 and never reused while the room lasts; valid once joined.</summary>
        public uint MemberId
        {
            get
            {
                lock (_lock)
                    return _memberId;
            }
        }

        /// <summary>The room's owner, as this member last heard; false while there is none.</summary>
        public bool TryGetOwner(out uint memberId)
        {
            lock (_lock)
            {
                memberId = _owner;
                return _welcomed && _owner != RoomProtocol.NoOwner;
            }
        }

        /// <summary>The room's members, this one among them, as this member last heard.</summary>
        public void GetMembers(List<RoomMember> into)
        {
            into.Clear();
            lock (_lock)
                into.AddRange(_members);
        }

        /// <summary>Leave the room: the service tells the others at once, and makes another member the room's owner if
        /// this one owned it.</summary>
        public void Leave() => End(leave: true);

        /// <summary>Drop out without leaving, as a process that died: the service notices only after its detection delay.</summary>
        public void Abandon() => End(leave: false);

        public void Dispose() => Leave();

        private void End(bool leave)
        {
            Thread thread = _thread;
            if (thread == null)
                return;
            _leave = leave;
            _stop  = true;
            Socket abort = null;
            lock (_lock)
                if (!leave || _connecting)
                    abort = _socket;
            abort?.Close();
            if (!thread.Join(500))
            {
                lock (_lock)
                    abort = _socket;
                abort?.Close();
            }

            _thread = null;
            _joined.TrySetCanceled();
        }

        internal bool TryGetSettings(out byte[] settings)
        {
            lock (_lock)
                settings = _settings;
            return settings != null;
        }

        internal void SetSettings(ReadOnlySpan<byte> settings)
        {
            byte[] copy = settings.ToArray();
            lock (_lock)
                _settingsOut.Enqueue(copy);
        }

        internal bool TryFindMember(IPAddress ip, int port, out uint memberId)
        {
            ip = RoomProtocol.Plain(ip);
            lock (_lock)
                for (int i = 0; i < _members.Length; i++)
                    if (_members[i].Port == port && (_ips[i].Equals(ip) || (IPAddress.IsLoopback(ip) && IPAddress.IsLoopback(_ips[i]))))
                    {
                        memberId = _members[i].Id;
                        return true;
                    }

            memberId = 0;
            return false;
        }

        private void Run()
        {
            Socket socket = null;
            var    writer = new RoomFrameWriter();
            var    reader = new RoomFrameReader();
            try
            {
                IPEndPoint at = RoomProtocol.Parse(_service, RoomService.DefaultPort);
                socket = new Socket(at.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true, SendTimeout = 1000 };
                lock (_lock)
                {
                    if (_stop)
                        return;
                    _socket     = socket;
                    _connecting = true;
                }

                Task connect = socket.ConnectAsync(at);
                bool ready   = connect.Wait(3000);
                lock (_lock)
                    _connecting = false;
                if (!ready)
                    _ = connect.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                if (_stop)
                    return;
                if (!ready || !socket.Connected)
                {
                    Fail($"the room service at {_service} did not answer");
                    return;
                }

                writer.Begin(RoomProtocol.Join).U16(RoomProtocol.Version).U16(Port).Text(Name).Text(RoomName).Send(socket);
                double heartbeat = Now + RoomProtocol.HeartbeatSeconds;
                while (!_stop)
                {
                    if (socket.Poll(20_000, SelectMode.SelectRead))
                    {
                        if (reader.Receive(socket) <= 0)
                        {
                            Fail($"lost the room service at {_service}");
                            return;
                        }

                        while (reader.TryNext(out byte kind, out ReadOnlySpan<byte> payload))
                            if (!Handle(kind, payload))
                                return;
                        if (reader.Malformed)
                        {
                            Fail($"the room service at {_service} sent a malformed frame");
                            return;
                        }
                    }

                    while (TakeSettings(out byte[] settings))
                        writer.Begin(RoomProtocol.Settings).Bytes(settings).Send(socket);
                    if (Now >= heartbeat)
                    {
                        heartbeat = Now + RoomProtocol.HeartbeatSeconds;
                        if (!writer.Begin(RoomProtocol.Heartbeat).Send(socket))
                        {
                            Fail($"lost the room service at {_service}");
                            return;
                        }
                    }
                }

                if (_leave)
                    writer.Begin(RoomProtocol.Leave).Send(socket);
            }
            catch (Exception e) when (e is SocketException or AggregateException or ArgumentException or ObjectDisposedException)
            {
                Fail($"the room service at {_service} cannot be reached: {(e is AggregateException a ? a.InnerException?.Message : e.Message)}");
            }
            finally
            {
                lock (_lock)
                {
                    _connecting = false;
                    _socket     = null;
                    _isJoined   = false;
                }

                socket?.Close();
            }
        }

        private bool TakeSettings(out byte[] settings)
        {
            lock (_lock)
            {
                settings = _settingsOut.Count > 0 ? _settingsOut.Dequeue() : null;
                return settings != null;
            }
        }

        private bool Handle(byte kind, ReadOnlySpan<byte> payload)
        {
            var read = new RoomFrameParser(payload);
            switch (kind)
            {
                case RoomProtocol.Welcome:
                    uint id = read.U32();
                    lock (_lock)
                        _memberId = id;
                    return true;
                case RoomProtocol.State:
                    uint owner = read.U32();
                    byte[] settings = read.Bytes().ToArray();
                    int count = read.U16();
                    var members = new RoomMember[count];
                    var ips = new IPAddress[count];
                    for (int i = 0; i < count; i++)
                    {
                        uint   memberId = read.U32();
                        string name     = read.Text();
                        string address  = read.Text();
                        int    port     = read.U16();
                        members[i] = new RoomMember(memberId, name, address, port, false);
                        ips[i]     = IPAddress.TryParse(address, out IPAddress ip) ? RoomProtocol.Plain(ip) : IPAddress.None;
                    }

                    if (!read.Ok)
                        return true;
                    bool first;
                    lock (_lock)
                    {
                        (_owner, _settings, _members, _ips) = (owner, settings.Length > 0 ? settings : null, members, ips);
                        first                               = !_welcomed;
                        _welcomed                           = true;
                        _isJoined                           = true;
                    }

                    if (first)
                        _joined.TrySetResult(true);
                    return true;
                case RoomProtocol.Refused:
                    Fail($"the room service refused it: {read.Text()}");
                    return false;
                default:
                    return true;
            }
        }

        private void Fail(string why)
        {
            lock (_lock)
            {
                _error    = why;
                _isJoined = false;
            }

            _joined.TrySetException(new InvalidOperationException($"Room '{RoomName}': {why}."));
        }

        private static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

        private static int FreeUdpPort()
        {
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            probe.Bind(new IPEndPoint(IPAddress.Any, 0));
            return ((IPEndPoint)probe.LocalEndPoint).Port;
        }
    }
}
