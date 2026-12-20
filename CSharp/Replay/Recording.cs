using System;
using System.IO;
using System.Runtime.CompilerServices;

namespace Netick
{
    /// <summary>Records a world once per tick, keeping every frame or only the recent seconds a killcam replays. Frames leave through <see cref="TryGetLastFrame"/>. A struct that owns memory:
    /// keep it in a field or component, never copy it, and <see cref="Stop"/> it when done.</summary>
    public struct NetickRecorder
    {
        private NetickFrameStream _stream;
        private NetickWorld       _world;
        private float             _tickRate;
        private int               _rate, _interval;
        private bool              _ring;
        private bool              _streamsOut;

        /// <summary>The frames recorded.</summary>
        public NetickFrameStream Stream { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _stream; }

        public bool IsRecording { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _stream.IsValid; }

        /// <summary>Seconds of history kept in memory; 0 keeps everything, or nothing while frames stream out.</summary>
        public float KeepSeconds { get; private set; }

        /// <summary>Messages sent to everyone are recorded with the frames, while they stream out. The recorder turns the world's message recording on and off with it.</summary>
        public bool RecordsMessages { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _stream.IsValid && _streamsOut; }

        /// <summary>Seconds held in memory now.</summary>
        public float BufferedSeconds
            => _stream.IsValid && _stream.FrameCount >= 2 ? (_stream.FrameInfo(_stream.FrameCount - 1).Tick - _stream.FrameInfo(0).Tick) / _tickRate : 0f;

        /// <summary>Start recording <paramref name="world"/>, replacing any recording in progress. <paramref name="keepSeconds"/>
        /// bounds memory to the most recent history; <paramref name="keyframeSeconds"/> is how often a self-contained
        /// frame is stored. <paramref name="streamsOut"/>: each frame leaves as it is recorded (<see cref="TryGetLastFrame"/>,
        /// then <see cref="Taken"/>), so memory holds only the kept seconds.</summary>
        public void Start(NetickWorld world, float tickRate, float keepSeconds, float keyframeSeconds, bool includePrivateState, bool streamsOut)
        {
            Stop();
            (_world, _tickRate, _streamsOut) = (world, tickRate, streamsOut);
            _rate                            = Math.Max(1, (int)Math.Round(tickRate));
            _interval                        = Math.Max(1, (int)Math.Round(keyframeSeconds * _rate));
            KeepSeconds                      = Math.Max(0f, keepSeconds);
            _stream                          = new NetickFrameStream(world, _interval);
            _stream.ExcludePrivate(!includePrivateState);
            Fit();
        }

        public void Stop()
        {
            _stream.Dispose();
            _stream     = default;
            _streamsOut = false;
            Fit();
            _world = default;
        }

        /// <summary>Record the world's current tick. False when the frame was not stored: the recording has a gap.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Record() => _stream.Record(_world, _world.Tick) >= 0;

        /// <summary>The frame recorded last, for a file; valid until the next record.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetLastFrame(out ReadOnlySpan<byte> bytes, out Tick tick, out bool isKeyframe) => _stream.TryGetLastFrame(out bytes, out tick, out isKeyframe);

        /// <summary>Streaming out: the frame recorded last left; memory keeps it only while it holds history.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Taken()
        {
            if (_streamsOut && !_ring)
                _stream.Clear();
        }

        private void Fit()
        {
            if (_world.IsValid)
                _world.SetReplayRecording(RecordsMessages);
            if (!_stream.IsValid)
                return;
            _ring = KeepSeconds > 0f;
            // The ring drops whole keyframe runs, so one more run is held than asked for.
            _stream.SetRing(_ring ? (int)Math.Ceiling(KeepSeconds * _rate) + _interval : 0);
        }
    }

    /// <summary>Takes the messages recorded with each frame as playback steps through it.</summary>
    public interface INetickRecordedMessages
    {
        void OnMessage(ReadOnlySpan<byte> message);
    }

    public enum NetickPlaybackResult : byte
    {
        Playing,
        /// <summary>The last moment was reached, and <see cref="NetickPlayback.StopAtEnd"/> is set.</summary>
        Ended,
        /// <summary>The file does not hold the frames needed.</summary>
        ReadFailed,
        /// <summary>A frame did not decode.</summary>
        DecodeFailed,
    }

    /// <summary>Plays recorded frames into a world on its own clock: a clip, or a file read as it plays. A struct that
    /// owns memory: keep it in a field or component, never copy it, and <see cref="Close"/> it when done. Its settings
    /// outlast <see cref="Close"/>.</summary>
    public struct NetickPlayback
    {
        private const int FeedAhead = 8;

        private NetickFrameStream _stream;
        private NetickWorld       _world;
        private float             _rate;
        private Tick              _first, _last;
        private double            _pos;
        private int               _fed;
        private Tick              _appliedTick;
        private bool              _ownsWorld, _bounded, _feeds, _seek, _jumpPending, _applied, _paused;
        private bool              _holdsAtEnd, _speedSet;
        private float             _speed;

        /// <summary>The world being played into; none (default) when nothing plays.</summary>
        public NetickWorld World { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _world; }

        public bool IsActive { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _stream.IsValid; }

        /// <summary>Frames held in memory to play from.</summary>
        public int HeldFrames { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _stream.IsValid ? _stream.FrameCount : 0; }

        /// <summary>Rendering brackets this tick and the next, at <see cref="Alpha"/>.</summary>
        public Tick SampleTick { get; private set; }

        public float Alpha { get; private set; }

        /// <summary>The last advance jumped to its moment (the first, a seek, a file read again) instead of
        /// playing up to it.</summary>
        public bool Jumped { get; private set; }

        /// <summary>The last advance landed a seek (<see cref="SeekToTime"/>, <see cref="SeekToFrame"/>), from <see cref="SeekedFrom"/>.</summary>
        public bool Seeked { get; private set; }

        public Tick SeekedFrom { get; private set; }

        /// <summary>Hold the moment.</summary>
        public bool Paused
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _paused;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set => _paused = value;
        }

        /// <summary>Playback rate; 1 (the default) is real time.</summary>
        public float Speed
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _speedSet ? _speed : 1f;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set => (_speed, _speedSet) = (value, true);
        }

        /// <summary>End at the last moment (the default); false holds it.</summary>
        public bool StopAtEnd
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !_holdsAtEnd;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set => _holdsAtEnd = !value;
        }

        /// <summary>Seconds into what can be shown.</summary>
        public float Position => Window(out Tick first, out _) ? Math.Max(0f, (float)((_pos - first) / _rate)) : 0f;

        public float Duration => Window(out Tick first, out Tick last) && _rate > 0f ? (last - first) / _rate : 0f;

        /// <summary>The recorded frames that can be shown. <paramref name="file"/>: the reader being played.</summary>
        public int FrameCount(ReplayFileReader file = null)
            => Window(out Tick first, out Tick last) ? FrameAt(last, file) - FrameAt(first, file) + 1 : 0;

        /// <summary>The frame shown, from 0. <paramref name="file"/>: the reader being played.</summary>
        public int FrameIndex(ReplayFileReader file = null)
            => Window(out Tick first, out _) ? Math.Max(0, FrameAt((int)Math.Floor(_pos), file) - FrameAt(first, file)) : 0;

        /// <summary>The ticks that can be shown. False when nothing plays.</summary>
        public bool Window(out Tick first, out Tick last)
        {
            (first, last) = (_first, _last);
            return _bounded && _last >= _first;
        }

        /// <summary>Play <paramref name="clip"/> into <paramref name="world"/>, which shows its first moment at once.
        /// False when it does not decode. The clip may be disposed afterwards.</summary>
        public bool Begin(NetickWorld world, ReplayClip clip)
        {
            Close();
            ReplayInfo info = clip.Info;
            if (!info.StartTick.IsValid || !info.LastTick.IsValid || info.LastTick < info.StartTick)
                return false;
            (_world, _rate, _first, _last) = (world, info.TickRate, info.StartTick, info.LastTick);
            _stream                        = new NetickFrameStream(world, 0);
            if (!clip.AppendTo(_stream) || _stream.Seek(world, _first) != 0)
            {
                Close();
                return false;
            }

            Started();
            return true;
        }

        /// <summary>Play <paramref name="clip"/> into a world of its own beside the live session that
        /// <paramref name="config"/> configures: state only, with no connections and a local peer id no recorded
        /// entity was born with.</summary>
        public bool BeginHeadless(in NetickConfigData config, ReplayClip clip)
        {
            NetickConfigData cfg = config;
            cfg.LocalPeer             = (uint)cfg.MaxPeers;
            cfg.MaxPeers              += 1;
            cfg.MaxConnections        = 1;
            cfg.MaxSnapshots          = 8;
            cfg.MultiThreading        = false;
            cfg.Relay                 = false;
            cfg.SyncDivisors          = false;
            cfg.ReliableStateOverflow = false;
            var world = new NetickWorld(in cfg);
            if (!Begin(world, clip))
            {
                world.Dispose();
                return false;
            }

            _ownsWorld = true;
            return true;
        }

        /// <summary>Play <paramref name="file"/> into <paramref name="world"/>, reading it as it plays: pass it to every
        /// advance. False when it cannot be read or does not decode.</summary>
        public bool Begin(NetickWorld world, ReplayFileReader file)
        {
            Close();
            ReplayInfo info = file.Info;
            if (!info.StartTick.IsValid || !info.LastTick.IsValid || info.LastTick < info.StartTick)
                return false;
            (_world, _rate, _first, _last, _feeds) = (world, info.TickRate, info.StartTick, info.LastTick, true);
            // Two keyframe runs and the frames fed ahead: the run being shown always stays.
            _stream = new NetickFrameStream(world, 0, 2 * info.LongestKeyframeRun + FeedAhead + 1);
            if (!Feed(file, _first, jump: true) || _stream.Seek(world, _first) != 0)
            {
                Close();
                return false;
            }

            Started();
            return true;
        }

        /// <summary>Jump to <paramref name="time"/> seconds into what plays, on the next advance.</summary>
        public void SeekToTime(float time)
        {
            if (Window(out Tick first, out _) && !float.IsNaN(time))
                (_pos, _seek) = (first + Math.Clamp(time, 0f, Duration) * _rate, true);
        }

        /// <summary>Jump to recorded frame <paramref name="frame"/>, from 0, on the next advance. <paramref name="file"/>:
        /// the reader being played.</summary>
        public void SeekToFrame(int frame, ReplayFileReader file = null)
        {
            if (!Window(out Tick first, out Tick last))
                return;
            // The first tick that shows the frame is its own; the one shown first may come before the window.
            int target = FrameAt(first, file) + Math.Clamp(frame, 0, FrameCount(file) - 1);
            int lo = first.Value, hi = last.Value;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (FrameAt(mid, file) >= target)
                    hi = mid;
                else
                    lo = mid + 1;
            }

            (_pos, _seek) = (lo, true);
        }

        /// <summary>Move the clock <paramref name="deltaTime"/> seconds and bring the world to that moment, the frames
        /// together and their messages skipped. <paramref name="file"/>: the reader being played.</summary>
        public NetickPlaybackResult Advance(float deltaTime, ReplayFileReader file = null)
        {
            NoMessages none = default;
            return Run(deltaTime, ref none, step: false, file);
        }

        /// <summary>Move the clock and play the world to that moment one frame at a time, handing
        /// <paramref name="messages"/> each frame's messages once the world shows it. A jump lands without them.</summary>
        public NetickPlaybackResult Advance<T>(float deltaTime, ref T messages, ReplayFileReader file = null) where T : INetickRecordedMessages
            => Run(deltaTime, ref messages, step: true, file);

        /// <summary>Drop what plays, and the world when it is <see cref="BeginHeadless"/>'s.</summary>
        public void Close()
        {
            _stream.Dispose();
            if (_ownsWorld)
                _world.Dispose();
            (_stream, _world, _rate, _first, _last, _appliedTick, _pos, _fed) = (default, default, 0f, default, default, default, 0, -1);
            _ownsWorld                                                        = _bounded = _feeds = _seek = _jumpPending = _applied = false;
            (SampleTick, SeekedFrom, Alpha, Jumped, Seeked)                   = (default, default, 0f, false, false);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int FrameAt(Tick tick, ReplayFileReader file) => _feeds ? (file?.FrameAt(tick) ?? -1) : _stream.FrameAt(tick);

        private void Started() => (_bounded, _pos, _applied, _appliedTick, _jumpPending) = (true, _first, true, _first, true);

        private NetickPlaybackResult Run<T>(float deltaTime, ref T messages, bool step, ReplayFileReader file) where T : INetickRecordedMessages
        {
            Jumped = Seeked = false;
            if (!_stream.IsValid)
                return NetickPlaybackResult.Ended;
            if (!Window(out Tick first, out Tick last))
                return NetickPlaybackResult.Ended;
            file?.Pump(wait: false);

            double rate  = _rate;
            double speed = float.IsFinite(Speed) && Speed > 0f ? Speed : 0.0;
            double dt    = float.IsFinite(deltaTime) ? deltaTime : 0.0;
            if (!_paused)
                _pos += dt * speed * rate;
            if (double.IsNaN(_pos))
                _pos = first;

            bool ended = _pos >= last;
            _pos = Math.Clamp(_pos, first, last);
            Tick  sample = (int)Math.Floor(_pos);
            float alpha  = (float)(_pos - sample);
            if (sample >= last)
                (sample, alpha) = last > first ? (last - 1, 1f) : (last, 0f);

            Tick target = sample < last ? sample + 1 : last;
            bool seek   = _seek;
            bool jump   = _seek || _jumpPending || !_applied;
            if (_feeds && (file == null || !Feed(file, target, jump)))
                return NetickPlaybackResult.ReadFailed;

            bool applied = Apply(target, step, ref messages);
            (Jumped, _seek, _jumpPending) = (jump, false, false);
            if (!applied)
                return NetickPlaybackResult.DecodeFailed;
            (Seeked, SeekedFrom, SampleTick, Alpha) = (seek, SampleTick, sample, alpha);
            return !(ended && StopAtEnd) ? NetickPlaybackResult.Playing : NetickPlaybackResult.Ended;
        }

        private bool Apply<T>(Tick target, bool step, ref T messages) where T : INetickRecordedMessages
        {
            if (_seek || !_applied)
            {
                if (_stream.Seek(_world, target) != 0)
                    return false;
                (_applied, _appliedTick) = (true, target);
                return true;
            }

            if (!step)
            {
                _appliedTick = target;
                return _stream.Advance(_world, target) >= 0;
            }

            for (int i = _stream.FrameAt(_appliedTick) + 1, n = _stream.FrameCount; i < n; i++)
            {
                Tick tick = _stream.FrameInfo(i).Tick;
                if (tick > target)
                    break;
                if (_stream.Advance(_world, tick) < 0)
                    return false;
                _appliedTick = tick;
                int cursor = 0;
                while (_stream.NextMessage(ref cursor, out ReadOnlySpan<byte> message))
                    messages.OnMessage(message);
            }

            return true;
        }

        private bool Feed(ReplayFileReader file, Tick target, bool jump)
        {
            int want = Math.Max(0, file.FrameAt(target));
            int key  = file.KeyframeOf(want);
            if (_stream.FrameCount == 0 || target < _stream.FrameInfo(0).Tick || (jump && key > _fed))
            {
                _stream.Clear();
                file.ReadFrom(key);
                (_fed, _applied) = (key - 1, false);
            }

            for (int last = Math.Min(want + FeedAhead, file.Info.FrameCount - 1); _fed < last; _fed++)
                if (!file.Take(_fed + 1, out Tick tick, out ReadOnlySpan<byte> frame) || !_stream.Append(frame, tick))
                    return false;
            return true;
        }

        private struct NoMessages : INetickRecordedMessages
        {
            public void OnMessage(ReadOnlySpan<byte> message) { }
        }
    }

    /// <summary>A recording held whole in memory: a killcam cut from a recorder, a file loaded, or a clip received.
    /// Its bytes are a replay file, so a clip is sent and saved as it is.</summary>
    public sealed unsafe class ReplayClip : IDisposable
    {
        private NativeBytes _bytes;

        public ReplayInfo Info { get; }

        /// <summary>The whole clip: what is sent, and what <see cref="Save"/> writes. Valid until it is disposed.</summary>
        public ReadOnlySpan<byte> Bytes { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _bytes.Span; }

        private ReplayClip(ref NativeBytes bytes, in ReplayInfo info) => (_bytes, Info) = (bytes.Take(), info);

        /// <summary>A clip that takes over <paramref name="bytes"/>; null, with them freed, when they are not a recording.</summary>
        private static ReplayClip Adopt(ref NativeBytes bytes)
        {
            NetickReplayReaderId reader = ReplayIO.OpenInMemory(bytes.Ptr, bytes.Length, infoOnly: true);
            NetickReplayInfo     raw;
            bool                 ok   = NetickNative.ReplayReaderInfo(reader, &raw) != 0;
            var                  info = ok ? new ReplayInfo(in raw) : default;
            NetickNative.ReplayReaderDestroy(reader);
            if (ok && info.FrameCount > 0)
                return new ReplayClip(ref bytes, in info);
            bytes.Free();
            return null;
        }

        /// <summary>The frames of <paramref name="stream"/> covering its last <paramref name="seconds"/>, from the keyframe
        /// that governs that moment; playback starts at the moment. Null when it holds none. The rest describe it as a
        /// file is described.</summary>
        public static ReplayClip Cut(
            NetickFrameStream   stream,
            in NetickConfigData config,
            float               tickRate,
            float               seconds,
            string              gameVersion,
            ulong               contentFingerprint,
            ReadOnlySpan<byte>  metadata)
        {
            int n = stream.FrameCount;
            if (n == 0 || tickRate <= 0f)
                return null;
            Tick last = stream.FrameInfo(n - 1).Tick, head = stream.FrameInfo(0).Tick;
            Tick from  = seconds < (last - head) / tickRate ? last - (int)Math.Ceiling(Math.Max(0f, seconds) * tickRate) : head;
            int  first = stream.FrameAt(from);
            while (first > 0 && !stream.FrameInfo(first).IsKeyframe)
                first--;

            var                  bytes   = new NativeBytes();
            NetickReplayWriterId writer  = default;
            byte*                version = stackalloc byte[ReplayIO.MaxVersion];
            try
            {
                fixed (byte* m = metadata)
                {
                    NetickReplayDesc desc = ReplayIO.Desc(tickRate, contentFingerprint, gameVersion, version, m, metadata.Length, compress: false, startTick: from);
                    NetickConfigData cfg  = config;
                    writer = NetickNative.ReplayWriterCreate(&cfg, &desc);
                    if (writer.IsNull)
                    {
                        bytes.Free();
                        return null;
                    }

                    ReadOnlySpan<byte> data = stream.Data;
                    for (int i = first; i < n; i++)
                    {
                        FrameIndexEntry f = stream.FrameInfo(i);
                        fixed (byte* frame = data.Slice(f.Offset, f.Length))
                            NetickNative.ReplayWriterWrite(writer, frame, f.Length, f.Tick.Native, (byte)(f.IsKeyframe ? 1 : 0));
                    }

                    NetickNative.ReplayWriterClose(writer);
                    IntPtr popped;
                    int    length;
                    while (NetickNative.ReplayWriterPop(writer, &popped, &length) != 0)
                        bytes.Append(new ReadOnlySpan<byte>(popped.ToPointer(), length));
                }

                return Adopt(ref bytes);
            }
            catch
            {
                bytes.Free();
                throw;
            }
            finally
            {
                if (!writer.IsNull)
                    NetickNative.ReplayWriterDestroy(writer);
            }
        }

        /// <summary>Load every frame into <paramref name="stream"/>. False when a frame does not load.</summary>
        public bool AppendTo(NetickFrameStream stream)
        {
            NetickReplayReaderId reader = ReplayIO.OpenInMemory(_bytes.Ptr, _bytes.Length, infoOnly: false);
            if (reader.IsNull)
                return false;
            try
            {
                bool ok = true;
                for (int i = 0; ok && i < Info.FrameCount; i++)
                {
                    IntPtr frame;
                    int    length;
                    uint   tick;
                    int    got;
                    while ((got = NetickNative.ReplayReaderTake(reader, i, &frame, &length, &tick)) == 0)
                        ReplayIO.ServeMemory(reader, _bytes.Ptr);
                    ok = got > 0 && stream.Append(new ReadOnlySpan<byte>(frame.ToPointer(), length), Tick.FromNative(tick));
                }

                return ok;
            }
            finally
            {
                NetickNative.ReplayReaderDestroy(reader);
            }
        }

        /// <summary>A clip from the bytes of a clip or a whole replay file, copied; null when they are not one.</summary>
        public static ReplayClip FromBytes(ReadOnlySpan<byte> bytes)
        {
            var copy = new NativeBytes();
            copy.Set(bytes);
            return Adopt(ref copy);
        }

        /// <summary>Write this clip as a recording to <paramref name="address"/> in <paramref name="storage"/> (by default
        /// <see cref="ReplayFile.Storage"/>).</summary>
        public void Save(string address, IReplayStorage storage = null)
        {
            storage ??= ReplayFile.Storage;
            ReplayFileWriter.WaitFor(address, storage);
            using Stream file = storage.Create(address);
            ReplayIO.Write(file, Bytes);
        }

        /// <summary>Read a whole recording into memory; null when there is none at <paramref name="address"/> or it is not
        /// one. <see cref="ReplayFileReader"/> plays one without loading it whole.</summary>
        public static ReplayClip Load(string address, IReplayStorage storage = null)
        {
            storage ??= ReplayFile.Storage;
            ReplayFileWriter.WaitFor(address, storage);
            var bytes = new NativeBytes();
            try
            {
                using (Stream file = storage.Open(address))
                    if (file == null || file.Length > int.MaxValue || !ReplayIO.ReadFully(file, bytes.Resize((int)file.Length)))
                    {
                        bytes.Free();
                        return null;
                    }

                return Adopt(ref bytes);
            }
            catch
            {
                bytes.Free();
                throw;
            }
        }

        public void Dispose()
        {
            _bytes.Free();
            GC.SuppressFinalize(this);
        }

        ~ReplayClip() => _bytes.Free();
    }
}
