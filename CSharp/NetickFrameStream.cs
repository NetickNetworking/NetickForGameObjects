using System;
using System.Runtime.CompilerServices;

namespace Netick
{
    /// <summary>One recorded frame's location within <see cref="NetickFrameStream.Data"/>.</summary>
    public readonly struct FrameIndexEntry
    {
        public readonly Tick Tick;
        public readonly int  Offset;
        public readonly int  Length;
        public readonly bool IsKeyframe;

        public FrameIndexEntry(Tick tick, int offset, int length, bool isKeyframe)
        {
            Tick       = tick;
            Offset     = offset;
            Length     = length;
            IsKeyframe = isKeyframe;
        }
    }

    /// <summary>A native frame recorder, named by its id, using the allocator of the world it was created
    /// against. A value you may copy freely, as <see cref="NetickWorld"/> is: Dispose it once (or with a
    /// `using`), and every copy then fails safely, with <see cref="IsValid"/> false.</summary>
    public unsafe struct NetickFrameStream : IDisposable
    {
        private NetickFrameStreamId _id;

        private NetickFrameStreamId Live { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => !_id.IsNull ? _id : throw new ObjectDisposedException(nameof(NetickFrameStream)); }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static NetickWorldId Of(NetickWorld world)
            => !world.Id.IsNull ? world.Id : throw new ObjectDisposedException(nameof(NetickWorld));

        /// <summary>Create a recorder over <paramref name="world"/>. <paramref name="keyframeInterval"/> is
        /// the frames between keyframes (&lt;= 0: every frame a keyframe). A positive
        /// <paramref name="ringFrames"/> keeps a bounded killcam ring; 0 keeps every frame.</summary>
        public NetickFrameStream(NetickWorld world, int keyframeInterval, int ringFrames = 0)
        {
            _id = NetickNative.FrameStreamCreate(Of(world), keyframeInterval, ringFrames);
            if (_id.IsNull)
                throw new InvalidOperationException("FrameStreamCreate failed: out of memory, or NK_MAX_FRAME_STREAMS streams exist");
        }

        /// <summary>The native stream's id.</summary>
        public NetickFrameStreamId Id { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _id; }

        /// <summary>Whether the stream still exists: false for the default value and, on every copy, once
        /// it is disposed.</summary>
        public bool IsValid { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => NetickNative.FrameStreamIsValid(_id) != 0; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Dispose()
        {
            if (!_id.IsNull)
                NetickNative.FrameStreamDestroy(_id);
            _id = default;
        }

        /// <summary>Record input-owner-only and state-owner-only state as zeros: for a recording shown to peers who never held it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void ExcludePrivate(bool exclude)
            => NetickNative.FrameStreamExcludePrivate(Live, (byte)(exclude ? 1 : 0));

        /// <summary>Capture <paramref name="world"/> at <paramref name="tick"/> and append it: a keyframe on
        /// an interval boundary or after the world grew, a delta otherwise. Ticks must not decrease. Returns
        /// the encoded byte length, or -1 on error.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Record(NetickWorld world, Tick tick)
            => NetickNative.FrameStreamRecord(Live, Of(world), tick.Native);

        /// <summary>The latest recorded frame, for fan-out: record once and hand it to every consumer (a
        /// file, a host-migration baseline when it is a keyframe). The bytes point into core
        /// memory, valid until the next Record, Clear or Dispose. False when nothing was recorded since the
        /// last Clear.</summary>
        public bool TryGetLastFrame(out ReadOnlySpan<byte> bytes, out Tick tick, out bool isKeyframe)
        {
            IntPtr p;
            int    len;
            byte   key;
            uint   native = Tick.Invalid.Native;
            bool   found  = NetickNative.FrameStreamLastFrame(Live, &p, &len, &native, &key) != 0;
            tick = Tick.FromNative(native);
            if (!found || p == IntPtr.Zero)
            {
                bytes      = default;
                isKeyframe = false;
                return false;
            }

            bytes      = new ReadOnlySpan<byte>(p.ToPointer(), len);
            isKeyframe = key != 0;
            return true;
        }

        /// <summary>Make the next recorded frame a keyframe, whatever the interval, so a late-joining
        /// consumer can begin decoding there. Existing consumers just see an early keyframe.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void ForceKeyframe() => NetickNative.FrameStreamForceKeyframe(Live);

        /// <summary>Discard retained output after consuming it while keeping the recorder ready to
        /// continue. This keeps an unbounded recorder near one frame of buffered output.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Clear() => NetickNative.FrameStreamClear(Live);

        /// <summary>Reconstruct <paramref name="playWorld"/> at the latest recorded frame at or before
        /// <paramref name="targetTick"/>: the nearest keyframe, then deltas forward. Repeatable into the same
        /// world. State only; recorded messages are the consumer's. Returns 0, or -1 when no frame is at or
        /// before the target.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Seek(NetickWorld playWorld, Tick targetTick)
            => NetickNative.FrameStreamSeek(Live, Of(playWorld), targetTick.Native);

        /// <summary>Play forward: apply every frame after the last one applied to <paramref name="playWorld"/>,
        /// through the latest tick at or before <paramref name="targetTick"/>, keeping interpolation
        /// continuous. A target behind the last frame, or a first call, seeks instead. Returns the frames
        /// applied, or -1.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Advance(NetickWorld playWorld, Tick targetTick)
            => NetickNative.FrameStreamAdvance(Live, Of(playWorld), targetTick.Native);

        /// <summary>The messages recorded with the frame applied last, in order: start the cursor at zero
        /// and call until false. Advance one frame at a time to see every frame's.</summary>
        public bool NextMessage(ref int cursor, out ReadOnlySpan<byte> message)
        {
            IntPtr p;
            int    len;
            bool   next;
            fixed (int* c = &cursor)
                next = NetickNative.FrameStreamNextMessage(Live, c, &p, &len) != 0;
            if (!next)
            {
                message = default;
                return false;
            }

            message = new ReadOnlySpan<byte>(p.ToPointer(), len);
            return true;
        }

        /// <summary>Append an already-encoded frame (a saved recording, a clip).
        /// The first must be a keyframe and ticks must not decrease. False for bytes that are not one.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Append(ReadOnlySpan<byte> frame, Tick tick)
        {
            fixed (byte* p = frame)
                return NetickNative.FrameStreamAppend(Live, (IntPtr)p, frame.Length, tick.Native) != 0;
        }

        /// <summary>The index of the latest frame at or before <paramref name="tick"/>, or -1 when there is none.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int FrameAt(Tick tick) => NetickNative.FrameStreamFrameAt(Live, tick.Native);

        /// <summary>Change how many frames a ring keeps; 0 keeps every frame. A smaller ring evicts
        /// when the next frame is stored.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetRing(int ringFrames) => NetickNative.FrameStreamSetRing(Live, ringFrames);

        public int FrameCount { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => NetickNative.FrameStreamFrameCount(Live); }

        /// <summary>The whole recorded byte blob, in core memory: persist it with the per-frame index
        /// (<see cref="FrameInfo"/>). Valid until the next Record, Clear or Dispose.</summary>
        public ReadOnlySpan<byte> Data
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                IntPtr p = NetickNative.FrameStreamData(Live);
                int    n = NetickNative.FrameStreamSize(Live);
                return p == IntPtr.Zero ? ReadOnlySpan<byte>.Empty : new ReadOnlySpan<byte>(p.ToPointer(), n);
            }
        }

        /// <summary>Frame <paramref name="index"/>: its tick, its offset and length within
        /// <see cref="Data"/>, and whether it is a keyframe. Throws for an index outside
        /// [0, <see cref="FrameCount"/>).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public FrameIndexEntry FrameInfo(int index)
        {
            uint tick;
            int off, len;
            byte key;
            if (NetickNative.FrameStreamFrameInfo(Live, index, &tick, &off, &len, &key) == 0)
                throw new ArgumentOutOfRangeException(nameof(index));
            return new FrameIndexEntry(Tick.FromNative(tick), off, len, key != 0);
        }
    }
}
