using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Netick
{
    /// <summary>What a hello says its sender is.</summary>
    public enum NetickHelloRole : byte
    {
        Member = 0x4E,
        Server = 0x41,
        Relay  = 0x48
    }

    [Flags]
    public enum NetickHelloFlags : byte
    {
        None         = 0,
        WantsPeerId  = 1,
        SessionHost  = 2,
        TakesSession = 4,
        Spectates    = 8
    }

    /// <summary>Who a hello comes from.</summary>
    public struct NetickHello
    {
        public NetickHelloRole  Role;
        public NetickHelloFlags Flags;
        public uint             Peer;
        public ulong            Identity;
    }

    public enum NetickControlKind : byte
    {
        Invalid,
        Hello,
        Reject,         // the remote's descriptor is incompatible: [reject][result]
        Refuse,         // the session turned the sender away: [refuse][reason][0][0][data]
        AssignPeerId,   // the session host's peer id for a member that asked for one: [assign][0][0][0][peer]
        Kick,           // the session host removed this member: [kick][data]
        Bye,            // the sender is leaving the session: [bye]
        Session         // the session's settings, answering a preflight: [session][0][0][0][peer][settings]
    }

    /// <summary>The control messages peers exchange around a connection: the hello that admits it, and what follows
    /// (turned away, refused, given a peer id, the session's settings, kicked, leaving). Each is written and read as
    /// bytes over spans, so any transport, connection logic or ECS system can send and read them.</summary>
    public static class NetickControl
    {
        /// <summary>The most bytes of a game's own a hello, refusal or kick carries.</summary>
        public const int MaxData = 512;

        public const int HelloHeader   = 16;   // [role][flags][0][0] [peer] [identity, 8 bytes]
        public const int RejectBytes   = 2;
        public const int RefuseHeader  = 4;
        public const int AssignBytes   = 8;
        public const int SessionHeader = 8;

        private const byte RejectByte = 0x52, RefuseByte = 0x46, AssignByte = 0x49, KickByte = 0x4B, ByeByte = 0x42, SessionByte = 0x43;

        // A control datagram: [frame][sequence, 2 bytes][message]. The core never sends a datagram whose first byte has
        // both low bits set (netick.h), so those bits tell control from the core's datagrams; a frame is a message or the
        // acknowledgement of every message before its sequence.
        internal const int  FrameBytes   = 3;
        internal const byte FrameMessage = 0x03, FrameAck = 0x07;

        /// <summary>Whether a datagram carries control, for <see cref="NetickConnections.Received"/>, rather than the
        /// core's data.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsControlDatagram(ReadOnlySpan<byte> datagram) => !datagram.IsEmpty && (datagram[0] & 3) == 3;

        /// <summary>The kind of a control message; Invalid for bytes that are none.</summary>
        public static NetickControlKind Kind(ReadOnlySpan<byte> message)
        {
            if (message.IsEmpty)
                return NetickControlKind.Invalid;
            switch (message[0])
            {
                case RejectByte:
                    return message.Length == RejectBytes ? NetickControlKind.Reject : NetickControlKind.Invalid;
                case RefuseByte:
                    return message.Length >= RefuseHeader && message.Length <= RefuseHeader + MaxData ? NetickControlKind.Refuse : NetickControlKind.Invalid;
                case AssignByte:
                    return message.Length == AssignBytes ? NetickControlKind.AssignPeerId : NetickControlKind.Invalid;
                case KickByte:
                    return message.Length <= 1 + MaxData ? NetickControlKind.Kick : NetickControlKind.Invalid;
                case ByeByte:
                    return NetickControlKind.Bye;
                case SessionByte:
                    return message.Length >= SessionHeader ? NetickControlKind.Session : NetickControlKind.Invalid;
                case (byte)NetickHelloRole.Member:
                case (byte)NetickHelloRole.Server:
                case (byte)NetickHelloRole.Relay:
                    int data = message.Length - HelloHeader - NetickWorld.CompatibilityBytes;
                    return data >= 0 && data <= MaxData ? NetickControlKind.Hello : NetickControlKind.Invalid;
                default:
                    return NetickControlKind.Invalid;
            }
        }

        /// <summary>Bytes of a hello carrying <paramref name="dataBytes"/> of connection data.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int HelloBytes(int dataBytes) => HelloHeader + NetickWorld.CompatibilityBytes + dataBytes;

        /// <summary>A hello with <paramref name="world"/>'s compatibility descriptor; false when
        /// <paramref name="destination"/> is not <see cref="HelloBytes"/> long.</summary>
        public static bool WriteHello(Span<byte> destination, in NetickHello hello, NetickWorld world, ReadOnlySpan<byte> connectionData)
        {
            if (!WriteHelloHeader(destination, hello, connectionData))
                return false;
            return world.WriteCompatibility(destination.Slice(HelloHeader, NetickWorld.CompatibilityBytes));
        }

        /// <summary>A hello from a member with no world yet: a preflight descriptor, marked
        /// <see cref="NetickHelloFlags.TakesSession"/>, which a session host answers with its settings.</summary>
        public static bool WritePreflightHello(Span<byte> destination, in NetickHello hello, ulong applicationProtocol, ReadOnlySpan<byte> connectionData)
        {
            NetickHello h = hello;
            h.Flags |= NetickHelloFlags.TakesSession;
            if (!WriteHelloHeader(destination, h, connectionData))
                return false;
            return NetickWorld.WritePreflight(applicationProtocol, destination.Slice(HelloHeader, NetickWorld.CompatibilityBytes));
        }

        private static bool WriteHelloHeader(Span<byte> destination, in NetickHello hello, ReadOnlySpan<byte> connectionData)
        {
            if (connectionData.Length > MaxData || destination.Length != HelloBytes(connectionData.Length))
                return false;
            destination[0] = (byte)hello.Role;
            destination[1] = (byte)hello.Flags;
            destination[2] = destination[3] = 0;
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(4), hello.Peer);
            BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(8), hello.Identity);
            connectionData.CopyTo(destination.Slice(HelloHeader + NetickWorld.CompatibilityBytes));
            return true;
        }

        /// <summary>Read a hello: who sent it, its compatibility (or preflight) descriptor, and its connection data.</summary>
        public static bool TryReadHello(ReadOnlySpan<byte> message, out NetickHello hello, out ReadOnlySpan<byte> descriptor, out ReadOnlySpan<byte> connectionData)
        {
            hello          = default;
            descriptor     = default;
            connectionData = default;
            if (Kind(message) != NetickControlKind.Hello)
                return false;
            hello.Role     = (NetickHelloRole)message[0];
            hello.Flags    = (NetickHelloFlags)message[1];
            hello.Peer     = BinaryPrimitives.ReadUInt32LittleEndian(message.Slice(4));
            hello.Identity = BinaryPrimitives.ReadUInt64LittleEndian(message.Slice(8));
            descriptor     = message.Slice(HelloHeader, NetickWorld.CompatibilityBytes);
            connectionData = message.Slice(HelloHeader + NetickWorld.CompatibilityBytes);
            return true;
        }

        public static bool WriteReject(Span<byte> destination, NetickCompatibilityResult result)
        {
            if (destination.Length != RejectBytes)
                return false;
            destination[0] = RejectByte;
            destination[1] = (byte)result;
            return true;
        }

        /// <summary>The result a rejection names; an unknown one reads as InvalidDescriptor.</summary>
        public static bool TryReadReject(ReadOnlySpan<byte> message, out NetickCompatibilityResult result)
        {
            result = NetickCompatibilityResult.InvalidDescriptor;
            if (Kind(message) != NetickControlKind.Reject)
                return false;
            byte raw = message[1];
            if (raw > (byte)NetickCompatibilityResult.Compatible && raw <= (byte)NetickCompatibilityResult.ApplicationProtocolMismatch)
                result = (NetickCompatibilityResult)raw;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int RefuseBytes(int dataBytes) => RefuseHeader + dataBytes;

        public static bool WriteRefuse(Span<byte> destination, ConnectionFailedReason reason, ReadOnlySpan<byte> data)
        {
            if (data.Length > MaxData || destination.Length != RefuseBytes(data.Length))
                return false;
            destination[0] = RefuseByte;
            destination[1] = (byte)reason;
            destination[2] = destination[3] = 0;
            data.CopyTo(destination.Slice(RefuseHeader));
            return true;
        }

        /// <summary>Why the session turned the sender away: ServerFull, or else Refused, and the game's bytes.</summary>
        public static bool TryReadRefuse(ReadOnlySpan<byte> message, out ConnectionFailedReason reason, out ReadOnlySpan<byte> data)
        {
            reason = ConnectionFailedReason.Refused;
            data   = default;
            if (Kind(message) != NetickControlKind.Refuse)
                return false;
            if (message[1] == (byte)ConnectionFailedReason.ServerFull)
                reason = ConnectionFailedReason.ServerFull;
            data = message.Slice(RefuseHeader);
            return true;
        }

        public static bool WriteAssignPeerId(Span<byte> destination, uint peer, uint epoch = 0)
        {
            if (destination.Length != AssignBytes)
                return false;
            destination[0] = AssignByte;
            destination[1] = (byte)epoch;
            destination[2] = (byte)(epoch >> 8);
            destination[3] = 0;
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(4), peer);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadAssignPeerId(ReadOnlySpan<byte> message, out uint peer) => TryReadAssignPeerId(message, out peer, out _);

        public static bool TryReadAssignPeerId(ReadOnlySpan<byte> message, out uint peer, out uint epoch)
        {
            peer  = 0;
            epoch = 0;
            if (Kind(message) != NetickControlKind.AssignPeerId)
                return false;
            epoch = (uint)(message[1] | (message[2] << 8));
            peer  = BinaryPrimitives.ReadUInt32LittleEndian(message.Slice(4));
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int KickBytes(int dataBytes) => 1 + dataBytes;

        public static bool WriteKick(Span<byte> destination, ReadOnlySpan<byte> data)
        {
            if (data.Length > MaxData || destination.Length != KickBytes(data.Length))
                return false;
            destination[0] = KickByte;
            data.CopyTo(destination.Slice(1));
            return true;
        }

        public static bool TryReadKick(ReadOnlySpan<byte> message, out ReadOnlySpan<byte> data)
        {
            data = default;
            if (Kind(message) != NetickControlKind.Kick)
                return false;
            data = message.Slice(1);
            return true;
        }

        public static bool WriteBye(Span<byte> destination)
        {
            if (destination.Length != 1)
                return false;
            destination[0] = ByeByte;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int SessionBytes(int settingsBytes) => SessionHeader + settingsBytes;

        /// <summary>A session host's answer to a preflight: the peer id it gave the member (0 for the member's
        /// own), the slot's occupancy epoch, then the session's settings (<see cref="NetickSessionSettings"/>).</summary>
        public static bool WriteSession(Span<byte> destination, uint peer, ReadOnlySpan<byte> settings, uint epoch = 0)
        {
            if (destination.Length != SessionBytes(settings.Length))
                return false;
            destination[0] = SessionByte;
            destination[1] = (byte)epoch;
            destination[2] = (byte)(epoch >> 8);
            destination[3] = 0;
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(4), peer);
            settings.CopyTo(destination.Slice(SessionHeader));
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadSession(ReadOnlySpan<byte> message, out uint peer, out ReadOnlySpan<byte> settings)
            => TryReadSession(message, out peer, out settings, out _);

        public static bool TryReadSession(ReadOnlySpan<byte> message, out uint peer, out ReadOnlySpan<byte> settings, out uint epoch)
        {
            peer     = 0;
            settings = default;
            epoch    = 0;
            if (Kind(message) != NetickControlKind.Session)
                return false;
            epoch    = (uint)(message[1] | (message[2] << 8));
            peer     = BinaryPrimitives.ReadUInt32LittleEndian(message.Slice(4));
            settings = message.Slice(SessionHeader);
            return true;
        }
    }
}
