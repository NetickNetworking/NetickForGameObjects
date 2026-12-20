using System;
using System.Runtime.CompilerServices;

namespace Netick
{
    /// <summary>The host's side of migration snapshots. After <see cref="Capture"/>, send
    /// <see cref="Delta"/> to members that hold snapshot <see cref="PreviousId"/> whole and
    /// <see cref="Full"/> to the others, over a reliable ordered path. It is a struct that owns memory:
    /// keep it in a field, never copy it (two copies would free it twice), and call <see cref="Free"/> once.</summary>
    public unsafe struct MigrationSnapshotWriter
    {
        private NativeBytes _image, _previous, _full, _delta;
        private int         _length, _previousLength;
        private bool        _fullReady, _deltaReady;

        /// <summary>The newest snapshot; 0 before the first.</summary>
        public uint Id { get; private set; }

        /// <summary>The snapshot <see cref="Delta"/> builds on, or 0 when only <see cref="Full"/> can
        /// be sent: the first snapshot, and one whose world changed size.</summary>
        public uint PreviousId { get; private set; }

        /// <summary>The length in bytes of the newest snapshot's image; a member needs it to read the snapshot.</summary>
        public int ImageLength { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _length; }

        /// <summary>Take a snapshot of <paramref name="world"/>. False leaves the last one current.</summary>
        public bool Capture(NetickWorld world)
        {
            NetickWorldId handle = !world.Id.IsNull ? world.Id : throw new ObjectDisposedException(nameof(NetickWorld));
            int           length = NetickNative.FrameImageBytes(handle);
            if (length <= 0)
                return false;
            // Into the older image's memory: a failure there costs only the previous snapshot.
            _previous.Resize(length);
            if (NetickNative.FrameCaptureImage(handle, (IntPtr)_previous.Ptr, length) < 0)
            {
                if (!_deltaReady)
                    PreviousId = 0;
                return false;
            }

            (_image, _previous)        = (_previous, _image);
            (_length, _previousLength) = (length, _length);
            PreviousId                 = Id != 0 && _previousLength == length ? Id : 0;
            Id++;
            _fullReady  = false;
            _deltaReady = false;
            return true;
        }

        /// <summary>The newest snapshot, whole. Encoded on first use.</summary>
        public ReadOnlySpan<byte> Full
        {
            get
            {
                if (!_fullReady && Id != 0)
                {
                    int bound = NetickNative.FrameEncodeBound(default, _length);
                    _full.Reserve(bound);
                    int length = NetickNative.FrameEncodeKeyframe(default, (IntPtr)_image.Ptr, _length, (IntPtr)_full.Ptr, bound);
                    _full.Resize(Math.Max(0, length));
                    _fullReady = true;
                }

                return _full.Span;
            }
        }

        /// <summary>The newest snapshot as its difference from snapshot <see cref="PreviousId"/>; empty
        /// when that is 0. Encoded on first use.</summary>
        public ReadOnlySpan<byte> Delta
        {
            get
            {
                if (PreviousId == 0)
                    return default;
                if (!_deltaReady)
                {
                    int bound = NetickNative.FrameEncodeBound(default, _length);
                    _delta.Reserve(bound);
                    int length = NetickNative.FrameEncodeDelta(default, (IntPtr)_image.Ptr, _length, (IntPtr)_previous.Ptr, _previousLength, (IntPtr)_delta.Ptr,
                                                               bound);
                    _delta.Resize(Math.Max(0, length));
                    _deltaReady = true;
                }

                return _delta.Span;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Free()
        {
            _image.Free();
            _previous.Free();
            _full.Free();
            _delta.Free();
            this = default;
        }
    }

    /// <summary>A member's side of migration snapshots: the newest one its host sent, kept for a
    /// takeover. It is a struct that owns memory: keep it in a field, never copy it (two
    /// copies would free it twice), and call <see cref="Free"/> once.</summary>
    public unsafe struct MigrationSnapshotReader
    {
        private NativeBytes _image;
        private int         _length;

        /// <summary>The snapshot held; 0 when none is.</summary>
        public uint Id { get; private set; }

        /// <summary>The host the held snapshot came from.</summary>
        public NetworkPlayerId Host { get; private set; }

        public bool HasSnapshot { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Id != 0; }

        /// <summary>Take in one complete snapshot from <paramref name="host"/>: whole when
        /// <paramref name="previousId"/> is 0, else the difference from that snapshot, which must be the
        /// one held and from the same host. <paramref name="imageLength"/> is the writer's
        /// <see cref="MigrationSnapshotWriter.ImageLength"/>. False when it cannot be used; what was held is
        /// then kept, unless the bytes were malformed.</summary>
        internal const int MaxImageBytes = 64 * 1024 * 1024;

        public bool Accept(NetworkPlayerId host, uint id, uint previousId, int imageLength, ReadOnlySpan<byte> data)
        {
            if (id == 0 || imageLength <= 0 || imageLength > MaxImageBytes || data.IsEmpty)
                return false;
            if (previousId != 0 && (previousId != Id || host != Host))
                return false;
            int held = previousId != 0 ? _length : 0;
            _image.Reserve(Math.Max(imageLength, held));
            int got;
            fixed (byte* p = data)
                got = previousId != 0 ? NetickNative.FrameDecodeDelta((IntPtr)p, data.Length, (IntPtr)_image.Ptr, held, (IntPtr)_image.Ptr, imageLength, null)
                                   : NetickNative.FrameDecodeKeyframe((IntPtr)p, data.Length, (IntPtr)_image.Ptr, imageLength, null);
            if (got != imageLength)
            {
                Clear();
                return false;
            }

            _length = imageLength;
            Id      = id;
            Host    = host;
            return true;
        }

        /// <summary>On a host's successor, before <see cref="NetickWorld.ApplyPeerLeave"/>: recover from
        /// the held snapshot what this world never received of <paramref name="lostHost"/>'s objects.
        /// Returns how many objects were recovered or completed, 0 with no snapshot, -1 for a
        /// malformed one.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Backfill(NetickWorld world, NetworkPlayerId lostHost)
        {
            NetickWorldId handle = !world.Id.IsNull ? world.Id : throw new ObjectDisposedException(nameof(NetickWorld));
            return Id == 0 ? 0 : NetickNative.FrameBackfill(handle, (IntPtr)_image.Ptr, _length, lostHost.Native);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Clear()
        {
            Id      = 0;
            Host    = default;
            _length = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Free()
        {
            _image.Free();
            this = default;
        }
    }
}
