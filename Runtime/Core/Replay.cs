using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace Netick.Unity
{
    /// <summary>Plays recorded frames on a replay sandbox's own world, and owns them: a clip held in memory, or a file
    /// that streams in as it plays. Its objects spawn the way a client's proxies do.</summary>
    public sealed class Replay
    {
        private readonly NetworkSandbox _sb;
        private NetickPlayback          _pb;
        private ReplayInfo              _info;
        private ReplayFileReader        _file;

        internal Replay(NetworkSandbox sandbox) => _sb = sandbox;

        internal int HeldFrames { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _pb.HeldFrames; }

        internal Tick  SampleTick { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _pb.SampleTick; }
        internal float Alpha      { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _pb.Alpha; }

        internal bool Seeked { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _pb.Jumped; }

        /// <summary>A replay sandbox: recorded frames play here.</summary>
        public bool IsPlaying { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _pb.IsActive; }

        /// <summary>Hold the current moment.</summary>
        public bool Paused { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _pb.Paused; [MethodImpl(MethodImplOptions.AggressiveInlining)] set => _pb.Paused = value; }

        /// <summary>Playback rate; 1 is real time. Belongs to this replay, not to Time.timeScale.</summary>
        public float Speed { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _pb.Speed; [MethodImpl(MethodImplOptions.AggressiveInlining)] set => _pb.Speed = value; }

        /// <summary>Seconds into the recording.</summary>
        public float Position { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _pb.Position; }

        /// <summary>The recording's length in seconds.</summary>
        public float Duration { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _pb.Duration; }

        /// <summary><see cref="Position"/> over <see cref="Duration"/>, from 0 to 1.</summary>
        public float PositionNormalized { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Duration > 0f ? Position / Duration : 0f; }

        /// <summary>The recorded frame shown, from 0.</summary>
        public int FrameIndex { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _pb.FrameIndex(_file); }

        /// <summary>The recorded frames the recording holds.</summary>
        public int FrameCount { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _pb.FrameCount(_file); }

        /// <summary>Shut the sandbox down when the recording ends. Off by default: the replay holds its
        /// last moment until <see cref="NetworkSandbox.Shutdown"/>.</summary>
        public bool StopAtEnd { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _pb.StopAtEnd; [MethodImpl(MethodImplOptions.AggressiveInlining)] set => _pb.StopAtEnd = value; }

        /// <summary>The bytes the recorder was given to describe the recording; empty when none.</summary>
        public ReadOnlySpan<byte> Metadata { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _info.Metadata; }

        /// <summary>The game data recorded with the moment being shown; empty when there was none.</summary>
        public ReadOnlySpan<byte> GameData { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => IsPlaying ? _sb.World.FrameUserData : default; }

        /// <summary>A seek moved the replay from the tick shown before to the one shown
        /// now. Raised once objects show the new moment; the RPCs recorded in between do not run.</summary>
        public event Action<Tick, Tick> OnSeeked;

        /// <summary>Jump to <paramref name="time"/> seconds into the recording.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SeekToTime(float time) => _pb.SeekToTime(time);

        /// <summary>Jump <paramref name="offset"/> seconds from <see cref="Position"/>; negative goes back.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SeekToTimeRelative(float offset) => _pb.SeekToTime(Position + offset);

        /// <summary>Jump to recorded frame <paramref name="frame"/>, from 0.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SeekToFrame(int frame) => _pb.SeekToFrame(frame, _file);

        /// <summary>Jump <paramref name="offset"/> recorded frames from <see cref="FrameIndex"/>; negative goes back.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SeekToFrameRelative(int offset) => _pb.SeekToFrame(FrameIndex + offset, _file);

        internal static string Mismatch(string recorded, ulong recordedPrefabs, string gameVersion, ulong prefabs)
            => recorded != gameVersion ? $"it was recorded by version '{recorded}' of the game, and this is '{gameVersion}'"
             : recordedPrefabs != prefabs ? "it was recorded with a different prefab list" : null;

        internal void BeginPlayback(ReplayClip clip)
        {
            StopAtEnd = false;
            if (!_pb.Begin(_sb.World, clip))
                throw new InvalidOperationException("The recording does not decode.");
            _info = clip.Info;
        }

        /// <summary>A replay sandbox starts on a file: its own world plays the frames as they are read,
        /// and holds at the end. The sandbox owns <paramref name="file"/>.</summary>
        internal void BeginPlayback(ReplayFileReader file)
        {
            _file     = file;
            StopAtEnd = false;
            if (!_pb.Begin(_sb.World, file))
            {
                Close();
                throw new InvalidOperationException("The recording does not decode.");
            }

            _info = file.Info;
        }

        internal bool Advance(float deltaTime)
        {
            var                  rpcs = new RecordedRpcs { Rpc = _sb.Rpc };
            NetickPlaybackResult r    = _pb.Advance(deltaTime, ref rpcs, _file);
            if (r == NetickPlaybackResult.ReadFailed)
                _sb.LogWarning("Replay stopped: the file could not be read.");
            else if (r == NetickPlaybackResult.DecodeFailed)
                _sb.LogWarning("Replay stopped: a frame did not decode.");
            return r == NetickPlaybackResult.Playing;
        }

        internal void RaiseSeeked()
        {
            if (!_pb.Seeked || OnSeeked == null)
                return;
            try
            {
                OnSeeked(_pb.SeekedFrom, _pb.SampleTick);
            }
            catch (Exception e)
            {
                _sb.LogException(e);
            }
        }

        internal void Close()
        {
            _pb.Close();   // the world it played on is the sandbox's own
            _file?.Dispose();
            _file = null;
            _info = default;
        }

        private struct RecordedRpcs : INetickRecordedMessages
        {
            public RpcDispatcher Rpc;

            public void OnMessage(ReadOnlySpan<byte> message) => Rpc.DispatchRecorded(message);
        }
    }

    /// <summary>Records what a sandbox holds, a frame per tick, for clips and files: a server the whole session, a
    /// client what it received.</summary>
    public sealed class Recorder
    {
        private readonly NetworkSandbox _sb;
        private NetickRecorder          _rec;
        private ReplayFileWriter        _file;
        private NativeBytes             _metadata;
        private bool                    _warned;

        internal Recorder(NetworkSandbox sandbox) => (_sb, IncludePrivateState) = (sandbox, !sandbox.IsServer);

        /// <summary>Record input-owner-only state: on by default for a client or peer, off for a server, whose recording others may see.</summary>
        public bool IncludePrivateState { get; set; }

        /// <summary>Compress the recording file, on its writer thread, or the main thread per block without <see cref="ReplayFile.UseThreads"/>.</summary>
        public bool CompressFile { get; set; }

        /// <summary>Seconds between keyframes (default 1): shorter seeks faster and records larger.</summary>
        public float KeyframeInterval { get; set; } = 1f;

        /// <summary>The bytes given to <see cref="SetMetadata"/>; empty when none.</summary>
        public ReadOnlySpan<byte> Metadata { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _metadata.Span; }

        /// <summary>Bytes describing the recording, copied: a file stores them at its start, a clip when it is cut.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetMetadata(ReadOnlySpan<byte> data) => _metadata.Set(data);

        public bool IsRecording { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _rec.IsRecording; }

        /// <summary>The file being written, or null.</summary>
        public string FilePath { get; private set; }

        /// <summary>Bytes written to the file so far; 0 without one.</summary>
        public long FileBytes { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _file?.BytesWritten ?? 0; }

        /// <summary>Seconds of history kept in memory; 0 keeps everything, or nothing when the recording goes to a file.</summary>
        public float KeepSeconds { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _rec.KeepSeconds; }

        /// <summary>Seconds currently held in memory.</summary>
        public float BufferedSeconds { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _rec.BufferedSeconds; }

        /// <summary>Start recording, replacing any in progress; <paramref name="keepSeconds"/> bounds memory to recent history. A <paramref name="file"/> also
        /// gets every frame and RPC sent to everyone, on a background thread if <see cref="ReplayFile.UseThreads"/> allows.</summary>
        public void Start(float keepSeconds = 0f, string file = null)
        {
            _sb.CheckHasPeerId();
            Stop();
            if (file != null)
                _file = new ReplayFileWriter(file, _sb.CoreConfig, _sb.TickRate, _sb.GameVersion, _sb.PrefabsFingerprint, _metadata.Span, CompressFile);
            (FilePath, _warned) = (file, false);
            try
            {
                _rec.Start(_sb.World, _sb.TickRate, keepSeconds, KeyframeInterval, IncludePrivateState, streamsOut: file != null);
            }
            catch
            {
                Stop();
                throw;
            }

            RecordRpcs();
            _sb.LogLifecycle(file != null ? $"Recording started, to '{file}'." : "Recording started.");
        }

        /// <summary>Stop recording; await the task before moving or uploading the file.</summary>
        public Task Stop()
        {
            if (_rec.IsRecording)
                _sb.LogLifecycle("Recording stopped.");
            Task written = _file != null ? _file.Close() : Task.CompletedTask;
            (_file, FilePath) = (null, null);
            _rec.Stop();
            RecordRpcs();
            return written;
        }

        /// <summary>Game bytes recorded with every tick until replaced (empty clears); a replay returns those of the tick it shows.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetGameData(ReadOnlySpan<byte> data) => _sb.World.SetFrameUserData(data);

        /// <summary>The last <paramref name="seconds"/> in memory as a clip you dispose, or null if none.</summary>
        public ReplayClip Clip(float seconds = float.MaxValue) =>
            _rec.IsRecording ? ReplayClip.Cut(_rec.Stream, _sb.CoreConfig, _sb.TickRate, Math.Max(0f, seconds), _sb.GameVersion, _sb.PrefabsFingerprint, _metadata.Span) : null;

        internal void Release()
        {
            Stop();
            _metadata.Free();
        }

        internal void OnTick()
        {
            if (!_rec.IsRecording)
                return;
            using (_sb.Monitor.WriteReplayProfiler.Auto())
                Record();
        }

        private void Record()
        {
            if (!_rec.Record())
            {
                if (!_warned)
                    _sb.LogWarning("A recorded frame could not be stored; the recording has a gap.");
                _warned = true;
            }
            else if (_file != null && _rec.TryGetLastFrame(out ReadOnlySpan<byte> frame, out Tick tick, out bool keyframe) && !_file.Write(tick, frame, keyframe))
                Stop();
            else if (_file != null)
                _rec.Taken();
        }

        private void RecordRpcs()
        {
            if (_sb.Rpc != null)
                _sb.Rpc.Recording = _rec.RecordsMessages;
        }
    }
}
