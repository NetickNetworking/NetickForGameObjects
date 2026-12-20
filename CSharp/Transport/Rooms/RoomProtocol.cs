using System;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Netick
{
    /// <summary>The room service's messages over TCP: each one [length u16][kind u8][payload], little-endian, the
    /// length counting the kind and the payload.</summary>
    internal static class RoomProtocol
    {
        public const ushort Version          = 1;
        public const int    MaxFrame         = ushort.MaxValue;
        public const float  HeartbeatSeconds = 0.5f;
        public const uint   NoOwner          = uint.MaxValue;
        public const int    MaxName          = 64;

        // Member to service: Join [version u16][udp port u16][name][room], Settings [bytes], Heartbeat, Leave.
        public const byte Join      = 1;
        public const byte Settings  = 2;
        public const byte Heartbeat = 3;
        public const byte Leave     = 4;

        // Service to member: Welcome [member id u32], State [owner u32][settings u16+bytes][count u16]{[id u32][name][address][port u16]},
        // Refused [reason].
        public const byte Welcome = 16;
        public const byte State   = 17;
        public const byte Refused = 18;

        public static IPAddress Plain(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

        public static IPEndPoint Parse(string address, int defaultPort)
        {
            if (string.IsNullOrWhiteSpace(address))
                throw new ArgumentException("No room service address.", nameof(address));
            string host  = address.Trim();
            int    port  = defaultPort;
            int    colon = host.LastIndexOf(':');
            if (colon > 0 && host.IndexOf(':') == colon)
            {
                if (!int.TryParse(host.Substring(colon + 1), out port) || port <= 0 || port > 65535)
                    throw new ArgumentException($"'{address}' names no port.", nameof(address));
                host = host.Substring(0, colon);
            }

            if (host == "localhost")
                return new IPEndPoint(IPAddress.Loopback, port);
            if (IPAddress.TryParse(host.Trim('[', ']'), out IPAddress ip))
                return new IPEndPoint(ip, port);
            foreach (IPAddress candidate in Dns.GetHostAddresses(host))
                if (candidate.AddressFamily == AddressFamily.InterNetwork)
                    return new IPEndPoint(candidate, port);
            throw new ArgumentException($"Cannot resolve '{host}'.", nameof(address));
        }
    }

    internal sealed class RoomFrameReader
    {
        private byte[] _buffer = new byte[4096];
        private int    _count, _at;

        public int Receive(Socket socket)
        {
            if (_at > 0)
            {
                Buffer.BlockCopy(_buffer, _at, _buffer, 0, _count - _at);
                _count -= _at;
                _at    = 0;
            }

            if (_buffer.Length - _count < 1024)
                Array.Resize(ref _buffer, Math.Min(_buffer.Length * 2, RoomProtocol.MaxFrame * 2 + 4));
            int read = socket.Receive(_buffer, _count, _buffer.Length - _count, SocketFlags.None, out SocketError error);
            if (error != SocketError.Success && error != SocketError.WouldBlock)
                return -1;
            _count += read;
            return read;
        }

        public bool Malformed { get; private set; }

        public bool TryNext(out byte kind, out ReadOnlySpan<byte> payload)
        {
            kind    = 0;
            payload = default;
            if (_count - _at < 2)
                return false;
            int length = _buffer[_at] | _buffer[_at + 1] << 8;
            if (length == 0)
            {
                Malformed = true;
                return false;
            }

            if (_count - _at - 2 < length)
                return false;
            kind    = _buffer[_at + 2];
            payload = new ReadOnlySpan<byte>(_buffer, _at + 3, length - 1);
            _at     += 2 + length;
            return true;
        }
    }

    internal sealed class RoomFrameWriter
    {
        private byte[] _buffer = new byte[1024];
        private int    _length;

        public RoomFrameWriter Begin(byte kind)
        {
            _length = 2;
            return U8(kind);
        }

        public RoomFrameWriter U8(byte value)
        {
            Room(1);
            _buffer[_length++] = value;
            return this;
        }

        public RoomFrameWriter U16(int value)
        {
            Room(2);
            _buffer[_length++] = (byte)value;
            _buffer[_length++] = (byte)(value >> 8);
            return this;
        }

        public RoomFrameWriter U32(uint value) => U16((int)(value & 0xFFFF)).U16((int)(value >> 16));

        public RoomFrameWriter Bytes(ReadOnlySpan<byte> value)
        {
            U16(value.Length);
            Room(value.Length);
            value.CopyTo(_buffer.AsSpan(_length));
            _length += value.Length;
            return this;
        }

        public RoomFrameWriter Text(string value) => Bytes(Encoding.UTF8.GetBytes(value ?? ""));

        public bool End(out ArraySegment<byte> frame)
        {
            int length = _length - 2;
            frame      = new ArraySegment<byte>(_buffer, 0, _length);
            _buffer[0] = (byte)length;
            _buffer[1] = (byte)(length >> 8);
            return length <= RoomProtocol.MaxFrame;
        }

        public bool Send(Socket socket)
        {
            if (!End(out ArraySegment<byte> frame))
                return false;
            try
            {
                int sent = 0;
                while (sent < frame.Count)
                    sent += socket.Send(frame.Array, frame.Offset + sent, frame.Count - sent, SocketFlags.None);
                return true;
            }
            catch (SocketException)
            {
                return false;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }

        private void Room(int bytes)
        {
            if (_length + bytes > _buffer.Length)
                Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _length + bytes));
        }
    }

    internal ref struct RoomFrameParser
    {
        private readonly ReadOnlySpan<byte> _data;
        private int                         _at;

        public RoomFrameParser(ReadOnlySpan<byte> data)
        {
            _data = data;
            _at   = 0;
            Ok    = true;
        }

        public bool Ok { get; private set; }

        public byte U8() => Has(1) ? _data[_at++] : (byte)0;

        public int U16()
        {
            if (!Has(2))
                return 0;
            int value = _data[_at] | _data[_at + 1] << 8;
            _at += 2;
            return value;
        }

        public uint U32() => (uint)U16() | (uint)U16() << 16;

        public ReadOnlySpan<byte> Bytes()
        {
            int length = U16();
            if (!Has(length))
                return default;
            ReadOnlySpan<byte> value = _data.Slice(_at, length);
            _at += length;
            return value;
        }

        public string Text() => Encoding.UTF8.GetString(Bytes());

        private bool Has(int bytes)
        {
            if (_at + bytes <= _data.Length)
                return true;
            Ok = false;
            return false;
        }
    }
}
