using System;
using System.Collections.Generic;

namespace Netick
{
    /// <summary>An in-process transport, for tests, tools and several hosts in one process. One started with a port
    /// listens on it; one made with a dial port connects to that listener, and <see cref="Pair"/> connects two
    /// directly. Datagrams are copied between inboxes, without sockets, and handed over at the receiver's next Poll in
    /// the order sent.</summary>
    public sealed class LoopbackTransport : INetworkTransport, INetworkDialer, ITransportAddresses
    {
        // A queued datagram sits in a native block from its link's pool, so traffic makes no garbage.

        private static int   _made;
        private readonly int _number = System.Threading.Interlocked.Increment(ref _made);

        private sealed class End
        {
            public LoopbackTransport          Transport;
            public End                        Peer;
            public int                        Id;
            public bool                       Reported, Closed, CloseReported;
            public readonly List<NativeBytes> Inbox = new();
            public Stack<NativeBytes>         Free;
        }

        private static readonly Dictionary<int, LoopbackTransport> _listeners = new();

        private ITransportHost                _host;
        private readonly Dictionary<int, End> _ends    = new();
        private readonly List<int>            _dials   = new();
        private readonly List<End>            _scratch = new();
        private int                           _listenPort, _nextId;

        /// <summary>Listens on the port given to Start (0 = no listener).</summary>
        public LoopbackTransport() { }

        /// <summary>Dials the in-process listener on <paramref name="dialPort"/> when started.</summary>
        public LoopbackTransport(int dialPort) => _dials.Add(dialPort);

        /// <summary>Two transports already connected to each other.</summary>
        public static (LoopbackTransport server, LoopbackTransport client) Pair()
        {
            var s = new LoopbackTransport();
            var c = new LoopbackTransport();
            Link(c, s);
            return (s, c);
        }

        /// <summary>Dial another in-process listener.</summary>
        public void Connect(int port) => _dials.Add(port);

        /// <summary>Dial another in-process listener; the address is ignored, except that with port 0 it
        /// names the port, as "localhost:port".</summary>
        void INetworkDialer.Connect(string address, int port)
        {
            const string listener = "localhost:";
            if (port == 0 && (address == null || !address.StartsWith(listener) || !int.TryParse(address.Substring(listener.Length), out port)))
                throw new ArgumentException($"'{address}' names no listening port.", nameof(address));
            Connect(port);
        }

        /// <summary>"localhost:port" for a remote that listens, else "loopback:n" with a number of its own.</summary>
        public string RemoteAddress(int connectionId)
        {
            if (!_ends.TryGetValue(connectionId, out End e))
                return null;
            LoopbackTransport remote = e.Peer.Transport;
            return remote._listenPort > 0 ? $"localhost:{remote._listenPort}" : $"loopback:{remote._number}";
        }

        private static void Link(LoopbackTransport dialer, LoopbackTransport listener)
        {
            var free = new Stack<NativeBytes>();
            var ea   = new End { Transport = dialer, Id = dialer._nextId++, Free = free };
            var eb   = new End { Transport = listener, Id = listener._nextId++, Free = free };
            ea.Peer               = eb;
            eb.Peer               = ea;
            dialer._ends[ea.Id]   = ea;
            listener._ends[eb.Id] = eb;
        }

        public void Start(ITransportHost host, bool isServer, int port)
        {
            _host = host;
            if (port <= 0)
                return;
            if (_listeners.TryGetValue(port, out var other) && other._host != null)
                throw new InvalidOperationException($"Loopback port {port} is already listening.");
            _listeners[port] = this;
            _listenPort      = port;
        }

        public void Poll()
        {
            for (int i = 0; i < _dials.Count; i++)
            {
                if (_listeners.TryGetValue(_dials[i], out var listener) && listener != this && listener._host != null)
                {
                    Link(this, listener);
                    _dials.RemoveAt(i--);
                }
            }

            // Snapshot: dispatch may close or open links.
            _scratch.Clear();
            _scratch.AddRange(_ends.Values);
            foreach (var e in _scratch)
            {
                if (_host == null)
                    return;
                if (e.Closed)
                {
                    if (!e.CloseReported)
                    {
                        e.CloseReported = true;
                        _ends.Remove(e.Id);
                        if (e.Reported)
                            _host.TransportDisconnected(e.Id);
                    }

                    continue;
                }
                // A link opens once both sandboxes exist; each side reports it from its own Poll.
                if (!e.Reported && e.Peer.Transport._host != null)
                {
                    e.Reported = true;
                    _host.TransportConnected(e.Id);
                    if (_host == null)
                        return;
                }

                if (!e.Reported)
                    continue;
                while (e.Inbox.Count > 0 && !e.Closed && _host != null)
                {
                    NativeBytes data = e.Inbox[0];
                    e.Inbox.RemoveAt(0);
                    _host.ReceivePacket(e.Id, data.Span);
                    if (e.Closed)
                        data.Free();   // the callback closed the link, and its pool went with it
                    else
                        e.Free.Push(data);
                }
            }
        }

        public void Send(int connectionId, ReadOnlySpan<byte> data)
        {
            if (!_ends.TryGetValue(connectionId, out var e) || e.Closed || e.Peer.Closed)
                return;
            NativeBytes block = e.Free.Count > 0 ? e.Free.Pop() : default;
            block.Set(data);
            e.Peer.Inbox.Add(block);
        }

        /// <summary>Close a connection; both sides report the disconnect from their next Poll.</summary>
        public void Disconnect(int connectionId)
        {
            if (_ends.TryGetValue(connectionId, out var e))
                Close(e);
        }

        private static void Close(End e)
        {
            e.Closed = e.Peer.Closed = true;
            Release(e.Inbox);
            Release(e.Peer.Inbox);
            while (e.Free.Count > 0)
                e.Free.Pop().Free();
        }

        private static void Release(List<NativeBytes> inbox)
        {
            for (int i = 0; i < inbox.Count; i++)
                inbox[i].Free();
            inbox.Clear();
        }

        public void Stop()
        {
            foreach (var e in _ends.Values)
                Close(e);

            _ends.Clear();
            _dials.Clear();
            if (_listenPort > 0 && _listeners.TryGetValue(_listenPort, out var l) && l == this)
                _listeners.Remove(_listenPort);
            _listenPort = 0;
            _host       = null;
        }
    }
}
