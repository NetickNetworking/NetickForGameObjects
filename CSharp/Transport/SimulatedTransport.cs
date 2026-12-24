using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Netick
{
    /// <summary>Any transport, with <see cref="Conditions"/> simulated on its connections: it sits between the
    /// transport and its host and holds back, drops, reorders and doubles what passes either way. What is held goes on
    /// at the first Poll after it is due. Start and use this in place of the transport it wraps.</summary>
    public sealed class SimulatedTransport : INetworkTransport, ITransportHost
    {
        private struct Held
        {
            public double      Due;
            public int         Link;
            public bool        Outgoing;
            public NativeBytes Data;
        }

        private sealed class Link
        {
            public readonly ConditionSimulator Out = new(), In = new();
        }

        private readonly INetworkTransport     _inner;
        private ITransportHost                 _host;
        private NetworkConditions              _conditions = new();
        private readonly Dictionary<int, Link> _links      = new();
        private readonly List<Held>            _held       = new(), _due = new();
        private readonly Stack<NativeBytes>    _free       = new();

        public SimulatedTransport(INetworkTransport inner) => _inner = inner ?? throw new ArgumentNullException(nameof(inner));

        /// <summary>The transport that moves the datagrams.</summary>
        public INetworkTransport Inner => _inner;

        /// <summary>What is simulated; never null. Change its values at any time.</summary>
        public NetworkConditions Conditions
        {
            get => _conditions;
            set
            {
                _conditions = value ?? new NetworkConditions();
                SyncBlackout();
            }
        }

        private bool IsBlackout => _conditions.Cut || _conditions.PacketLoss >= 1f;

        private void SyncBlackout()
        {
            if (_inner is UdpTransport udp)
                udp.DropAll = IsBlackout;
        }

        private static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

        public void Start(ITransportHost host, bool isServer, int port)
        {
            _host = host;
            _inner.Start(this, isServer, port);
        }

        public void Poll()
        {
            SyncBlackout();
            _inner.Poll();
            if (_held.Count > 0)
                Release(Now);
        }

        public void Send(int connectionId, ReadOnlySpan<byte> data)
        {
            SyncBlackout();
            Pass(connectionId, data, outgoing: true);
        }

        public void Disconnect(int connectionId)
        {
            Forget(connectionId);
            _inner.Disconnect(connectionId);
        }

        public void Stop()
        {
            if (_inner is UdpTransport udp)
                udp.DropAll = false;
            _inner.Stop();
            for (int i = 0; i < _held.Count; i++)
                _held[i].Data.Free();
            _held.Clear();
            while (_free.Count > 0)
                _free.Pop().Free();
            _links.Clear();
            _host = null;
        }

        public void TransportConnected(int connectionId)
        {
            _links[connectionId] = new Link();
            _host?.TransportConnected(connectionId);
        }

        public void TransportConnectFailed(ConnectionFailedReason reason) => _host?.TransportConnectFailed(reason);

        public void TransportDisconnected(int connectionId)
        {
            Forget(connectionId);
            _host?.TransportDisconnected(connectionId);
        }

        public void ReceivePacket(int connectionId, ReadOnlySpan<byte> data) => Pass(connectionId, data, outgoing: false);

        private void Pass(int connectionId, ReadOnlySpan<byte> data, bool outgoing)
        {
            if (_conditions.IsPerfect || !_links.TryGetValue(connectionId, out Link link))
            {
                Forward(connectionId, data, outgoing);
                return;
            }

            ConditionSimulator sim = outgoing ? link.Out : link.In;
            if (!sim.Pass(_conditions, Now, out double due, out double copy))
                return;
            Hold(due, connectionId, data, outgoing);
            if (copy > 0)
                Hold(copy, connectionId, data, outgoing);
        }

        private void Hold(double due, int connectionId, ReadOnlySpan<byte> data, bool outgoing)
        {
            NativeBytes block = _free.Count > 0 ? _free.Pop() : default;
            block.Set(data);
            int at = _held.Count;   // equal due times keep their order
            while (at > 0 && _held[at - 1].Due > due)
                at--;
            _held.Insert(at, new Held { Due = due, Link = connectionId, Outgoing = outgoing, Data = block });
        }

        // What is due goes on. Taken out first: a callback may send, disconnect or stop.
        private void Release(double now)
        {
            int count = 0;
            while (count < _held.Count && _held[count].Due <= now)
                _due.Add(_held[count++]);
            _held.RemoveRange(0, count);
            for (int i = 0; i < _due.Count; i++)
            {
                Held h = _due[i];
                if (_host != null && !IsBlackout && _links.ContainsKey(h.Link))
                    Forward(h.Link, h.Data.Span, h.Outgoing);

                if (_host != null)
                    _free.Push(h.Data);
                else
                    h.Data.Free();
            }

            _due.Clear();
        }

        private void Forward(int connectionId, ReadOnlySpan<byte> data, bool outgoing)
        {
            if (outgoing)
                _inner.Send(connectionId, data);
            else
                _host?.ReceivePacket(connectionId, data);
        }

        private void Forget(int connectionId)
        {
            if (!_links.Remove(connectionId))
                return;
            for (int i = _held.Count - 1; i >= 0; i--)
                if (_held[i].Link == connectionId)
                {
                    _free.Push(_held[i].Data);
                    _held.RemoveAt(i);
                }
        }
    }
}
