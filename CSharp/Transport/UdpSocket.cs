using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security;
using System.Threading;

namespace Netick
{
    internal readonly struct UdpAddress : IEquatable<UdpAddress>
    {
        public readonly ulong  High, Low;
        public readonly ushort Port;

        public UdpAddress(ulong high, ulong low, ushort port)
        {
            High = high;
            Low  = low;
            Port = port;
        }

        public static UdpAddress From(IPEndPoint endPoint)
        {
            var        address = endPoint.Address.AddressFamily == AddressFamily.InterNetwork ? endPoint.Address.MapToIPv6() : endPoint.Address;
            Span<byte> bytes   = stackalloc byte[16];
            address.TryWriteBytes(bytes, out _);
            return new UdpAddress(BinaryPrimitives.ReadUInt64BigEndian(bytes), BinaryPrimitives.ReadUInt64BigEndian(bytes.Slice(8)), (ushort)endPoint.Port);
        }

        public static UdpAddress FromNative(ReadOnlySpan<byte> sockaddr)
            => new(BinaryPrimitives.ReadUInt64BigEndian(sockaddr.Slice(8)), BinaryPrimitives.ReadUInt64BigEndian(sockaddr.Slice(16)), BinaryPrimitives.ReadUInt16BigEndian(sockaddr.Slice(2)));

        public void WriteNative(Span<byte> sockaddr, ushort family)
        {
            sockaddr.Clear();
            BinaryPrimitives.WriteUInt16LittleEndian(sockaddr, family);
            BinaryPrimitives.WriteUInt16BigEndian(sockaddr.Slice(2), Port);
            BinaryPrimitives.WriteUInt64BigEndian(sockaddr.Slice(8), High);
            BinaryPrimitives.WriteUInt64BigEndian(sockaddr.Slice(16), Low);
        }

        public IPEndPoint ToEndPoint(bool ipv4Only)
        {
            Span<byte> bytes = stackalloc byte[16];
            BinaryPrimitives.WriteUInt64BigEndian(bytes, High);
            BinaryPrimitives.WriteUInt64BigEndian(bytes.Slice(8), Low);
            var address = new IPAddress(bytes);
            return new IPEndPoint(ipv4Only && address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address, Port);
        }

        public bool            Equals(UdpAddress other) => High == other.High && Low == other.Low && Port == other.Port;
        public override bool   Equals(object obj)       => obj is UdpAddress other && Equals(other);
        public override int    GetHashCode()            => HashCode.Combine(High, Low, Port);
        public override string ToString()               => ToEndPoint(true).ToString();
    }

    internal sealed class UdpSocket
    {
        private const int BufferBytes     = 1 << 20;
        private const int SioUdpConnReset = -1744830452;   // SIO_UDP_CONNRESET

        private Socket                  _socket;
        private bool                    _native;
        private volatile bool           _dead;
        private EndPoint                _from;
        private readonly byte[]         _address = new byte[NativeUdp.AddressBytes];   // the caller's thread
        private readonly Action<string> _warn;

        /// <summary>A datagram queued for the send thread: where its bytes sit in the ring, and where it goes.</summary>
        private struct Outgoing
        {
            public int        Offset, Length;
            public UdpAddress To;
            public IPEndPoint EndPoint;
            public byte[]     NativeAddress;
        }

        // The caller copies each datagram whole into one ring of bytes, allocated with the thread, and the thread sends it from there.
        // With the ring or the queue full, the caller sends.
        private const int       QueueSlots     = 1024;   // a power of two
        private const int       RingBytes      = 1 << 20;
        private Outgoing[]      _queue;
        private byte[]          _ring;
        private int             _write;              // the caller's next offset in _ring
        private int             _head, _tail;        // _head: the send thread's; _tail: the caller's
        private Thread          _sender;
        private AutoResetEvent  _wake;
        private int             _idle;               // 1 while the send thread waits for _wake
        private volatile bool   _stopping;
        private int             _sendError;          // a send failure to report on the caller's thread
        private readonly byte[] _senderAddress = new byte[NativeUdp.AddressBytes];

        public UdpSocket(Action<string> warn) => _warn = warn;

        public int    LocalPort { get; private set; }
        public bool   IPv4Only  { get; private set; }
        public bool   Dead      => _dead;
        public bool   IsOpen    => _socket != null;
        internal bool Native    => _native;

        public void Open(int port, bool native, bool sendThread)
        {
            Close();
            Socket socket = null;
            if (Socket.OSSupportsIPv6)
            {
                try
                {
                    socket          = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
                    socket.DualMode = true;
                    Configure(socket);
                    socket.Bind(new IPEndPoint(IPAddress.IPv6Any, port));
                }
                catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressAlreadyInUse)
                {
                    socket.Close();
                    throw;
                }
                catch (Exception)
                {
                    // No IPv6 or no dual-stack sockets here (some Unity iOS and IL2CPP targets): use IPv4.
                    socket?.Close();
                    socket = null;
                }
            }

            IPv4Only = socket == null;
            if (IPv4Only)
            {
                socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                Configure(socket);
                socket.Bind(new IPEndPoint(IPAddress.Any, port));
            }

            _socket   = socket;
            _from     = IPv4Only ? new IPEndPoint(IPAddress.Any, 0) : new IPEndPoint(IPAddress.IPv6Any, 0);
            _native   = native && !IPv4Only && NativeUdp.Supported;
            LocalPort = ((IPEndPoint)socket.LocalEndPoint).Port;
            _dead     = false;
            if (sendThread)
                StartSender();
        }

        private void StartSender()
        {
            _queue    ??= new Outgoing[QueueSlots];
            _ring     ??= new byte[RingBytes];
            _wake     ??= new AutoResetEvent(false);
            _head     = _tail = _write = 0;
            _idle     = 0;
            _stopping = false;
            _sender   = new Thread(SendLoop) { IsBackground = true, Name = "Netick UDP send", Priority = ThreadPriority.AboveNormal };
            _sender.Start();
        }

        private void StopSender()
        {
            if (_sender == null)
                return;
            _stopping = true;
            _wake.Set();
            _sender.Join();
            _sender = null;
            for (int i = 0; i < _queue.Length; i++)
            {
                _queue[i].EndPoint      = null;
                _queue[i].NativeAddress = null;
            }
        }

        private void SendLoop()
        {
            while (true)
            {
                int head = _head;
                if (head == Volatile.Read(ref _tail))
                {
                    if (_stopping)
                        return;
                    // Announce the wait, then look again: a send queued in between sees the flag and wakes us.
                    Interlocked.Exchange(ref _idle, 1);
                    if (head == Volatile.Read(ref _tail) && !_stopping)
                        _wake.WaitOne();
                    Interlocked.Exchange(ref _idle, 0);
                    continue;
                }

                ref Outgoing o = ref _queue[head & (QueueSlots - 1)];
                SendNow(_ring, o.Offset, o.Length, o.To, o.EndPoint, o.NativeAddress, _senderAddress, onSender: true);
                Volatile.Write(ref _head, head + 1);
            }
        }

        private static void Configure(Socket socket)
        {
            socket.Blocking = false;
            Try(() => socket.ReceiveBufferSize = BufferBytes);
            Try(() => socket.SendBufferSize = BufferBytes);
            // Windows otherwise fails the next receive with ConnectionReset after an ICMP port unreachable.
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                Try(() => socket.IOControl(SioUdpConnReset, new byte[4], null));
            // Keep other processes off the port; IL2CPP and some platforms reject the option.
            Try(() => socket.ExclusiveAddressUse = true);
        }

        private static void Try(Action set)
        {
            try
            {
                set();
            }
            catch (Exception)
            { }
        }

        public void Close()
        {
            StopSender();
            _socket?.Close();
            _socket = null;
        }

        internal void Kill()
        {
            Close();
            _dead = true;
        }

        /// <summary>Receive one datagram: its length, 0 when drained, or -1 for one to skip.</summary>
        public int Receive(byte[] buffer, out UdpAddress from)
        {
            from = default;
            if (_socket == null)
                return 0;
            if (Volatile.Read(ref _sendError) != 0)
                _warn?.Invoke($"UDP send failed: {(SocketError)Interlocked.Exchange(ref _sendError, 0)}");
            try
            {
                if (_native)
                {
                    int size = _address.Length;
                    int n    = NativeUdp.RecvFrom(_socket.Handle, buffer, buffer.Length, _address, ref size);
                    if (n < 0)
                        return Failed(NativeUdp.LastError(), "receive");
                    from = UdpAddress.FromNative(_address);
                    return n == 0 ? -1 : n;
                }

                // Readability, not Available: an empty datagram is queued with zero bytes available.
                if (!_socket.Poll(0, SelectMode.SelectRead))
                    return 0;
                int received = _socket.ReceiveFrom(buffer, 0, buffer.Length, SocketFlags.None, ref _from);
                from = UdpAddress.From((IPEndPoint)_from);
                return received == 0 ? -1 : received;
            }
            catch (SocketException e)
            {
                return Failed(e.SocketErrorCode, "receive");
            }
            catch (ObjectDisposedException)
            {
                _dead = true;
                return 0;
            }
            catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException)
            {
                _native = false;
                return -1;
            }
        }

        /// <summary>Send one datagram; <paramref name="data"/> is free again on return. Failures drop it,
        /// like any lost datagram.</summary>
        public void Send(byte[] data, int length, in UdpAddress to, IPEndPoint endPoint, byte[] nativeAddress = null)
        {
            if (_socket == null)
                return;
            int tail = _tail;
            int at   = _sender == null ? -1 : Reserve(tail, length);
            if (at < 0)
            {
                SendNow(data, 0, length, to, endPoint, nativeAddress, _address, onSender: false);
                return;
            }

            Buffer.BlockCopy(data, 0, _ring, at, length);
            CommitSend(tail, at, length, to, endPoint, nativeAddress);
        }

        /// <summary>Send one datagram with a 1-byte leading header, copying payload directly into the send ring.</summary>
        public void Send(byte header, ReadOnlySpan<byte> payload, byte[] fallbackBuf, in UdpAddress to, IPEndPoint endPoint, byte[] nativeAddress = null)
        {
            if (_socket == null)
                return;
            int length = payload.Length + 1;
            int tail   = _tail;
            int at     = _sender == null ? -1 : Reserve(tail, length);
            if (at < 0)
            {
                fallbackBuf[0] = header;
                payload.CopyTo(fallbackBuf.AsSpan(1));
                SendNow(fallbackBuf, 0, length, to, endPoint, nativeAddress, _address, onSender: false);
                return;
            }

            _ring[at] = header;
            payload.CopyTo(_ring.AsSpan(at + 1));
            CommitSend(tail, at, length, to, endPoint, nativeAddress);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void CommitSend(int tail, int at, int length, in UdpAddress to, IPEndPoint endPoint, byte[] nativeAddress)
        {
            ref Outgoing o = ref _queue[tail & (QueueSlots - 1)];
            o.Offset        = at;
            o.Length        = length;
            o.To            = to;
            o.EndPoint      = endPoint;
            o.NativeAddress = nativeAddress;
            _write          = at + length;
            Volatile.Write(ref _tail, tail + 1);
            if (Interlocked.Exchange(ref _idle, 0) == 1)
                _wake.Set();
        }

        // Where a datagram fits whole in the ring, or -1. The queued bytes run from the oldest unsent datagram's offset up to
        // _write; a new one never ends on that offset, so a full ring cannot look empty.
        private int Reserve(int tail, int length)
        {
            int head = Volatile.Read(ref _head);
            if (head == tail)
                return length <= RingBytes ? 0 : -1;
            if (tail - head == QueueSlots)
                return -1;
            int read = _queue[head & (QueueSlots - 1)].Offset;
            if (_write < read)
                return _write + length < read ? _write : -1;
            return RingBytes - _write >= length ? _write : length < read ? 0 : -1;
        }

        // On the send thread a failure never calls back: Receive reports it on the caller's thread.
        private void SendNow(byte[] data, int offset, int length, in UdpAddress to, IPEndPoint endPoint, byte[] cachedAddress, byte[] scratchAddress, bool onSender)
        {
            try
            {
                if (_native)
                {
                    byte[] address = cachedAddress;
                    if (address == null)
                    {
                        address = scratchAddress;
                        to.WriteNative(address, NativeUdp.Inet6);
                    }

                    if (NativeUdp.SendTo(_socket.Handle, ref MemoryMarshal.GetReference(new ReadOnlySpan<byte>(data, offset, length)), length, address, address.Length) < 0)
                        Failed(NativeUdp.LastError(), "send", onSender);
                    return;
                }

                _socket.SendTo(data, offset, length, SocketFlags.None, endPoint ?? to.ToEndPoint(IPv4Only));
            }
            catch (SocketException e)
            {
                Failed(e.SocketErrorCode, "send", onSender);
            }
            catch (ObjectDisposedException)
            {
                _dead = true;
            }
            catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException)
            {
                _native = false;
            }
        }

        private int Failed(SocketError error, string operation, bool onSender = false)
        {
            switch (error)
            {
                case SocketError.WouldBlock:
                case SocketError.TimedOut:
                    return 0;
                // One bad or oversize datagram, a stray ICMP report, a full send buffer (ENOBUFS on
                // Apple platforms), or a route that is briefly gone: skip it, the link timeout decides.
                case SocketError.ConnectionReset:
                case SocketError.ConnectionRefused:
                case SocketError.MessageSize:
                case SocketError.NetworkReset:
                case SocketError.Interrupted:
                case SocketError.NoBufferSpaceAvailable:
                case SocketError.HostUnreachable:
                case SocketError.NetworkUnreachable:
                    return -1;
                case SocketError.NotConnected:
                case SocketError.NotSocket:
                case SocketError.OperationAborted:
                case SocketError.Shutdown:
                    _dead = true;
                    return 0;
                default:
                    if (onSender)
                        Interlocked.Exchange(ref _sendError, (int)error);
                    else
                        _warn?.Invoke($"UDP {operation} failed: {error}");
                    return 0;
            }
        }
    }

    [SuppressUnmanagedCodeSecurity]
    internal static class NativeUdp
    {
        public const int AddressBytes = 28;   // sockaddr_in6

        public static readonly bool   Supported = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || RuntimeInformation.IsOSPlatform(OSPlatform.Linux);
        public static readonly ushort Inet6     = (ushort)(RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? 23 : 10);
        private static readonly bool  Windows   = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        public static int RecvFrom(IntPtr socket, byte[] buffer, int length, byte[] address, ref int addressLength)
            => Windows ? WinRecvFrom(socket, buffer, length, 0, address, ref addressLength) : UnixRecvFrom(socket, buffer, length, 0, address, ref addressLength);

        public static int SendTo(IntPtr socket, ref byte buffer, int length, byte[] address, int addressLength)
            => Windows ? WinSendTo(socket, ref buffer, length, 0, address, addressLength) : UnixSendTo(socket, ref buffer, length, 0, address, addressLength);

        public static SocketError LastError()
        {
            int code = Marshal.GetLastWin32Error();
            if (Windows)
                return (SocketError)code;
            return code switch
            {
                11 => SocketError.WouldBlock,
                4 => SocketError.Interrupted,
                9 or 88 => SocketError.NotSocket,
                90 => SocketError.MessageSize,
                101 => SocketError.NetworkUnreachable,
                104 => SocketError.ConnectionReset,
                105 => SocketError.NoBufferSpaceAvailable,
                107 => SocketError.NotConnected,
                111 => SocketError.ConnectionRefused,
                113 => SocketError.HostUnreachable,
                _ => SocketError.SocketError,
            };
        }

        [DllImport("ws2_32.dll", EntryPoint = "recvfrom", SetLastError = true)]
        private static extern int WinRecvFrom(IntPtr socket, byte[] buffer, int length, int flags, byte[] address, ref int addressLength);

        [DllImport("ws2_32.dll", EntryPoint = "sendto", SetLastError = true)]
        private static extern int WinSendTo(IntPtr socket, ref byte buffer, int length, int flags, byte[] address, int addressLength);

        [DllImport("libc", EntryPoint = "recvfrom", SetLastError = true)]
        private static extern int UnixRecvFrom(IntPtr socket, byte[] buffer, int length, int flags, byte[] address, ref int addressLength);

        [DllImport("libc", EntryPoint = "sendto", SetLastError = true)]
        private static extern int UnixSendTo(IntPtr socket, ref byte buffer, int length, int flags, byte[] address, int addressLength);
    }
}
