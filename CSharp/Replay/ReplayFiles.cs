using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Netick
{
    public enum ReplayFileStatus
    {
        /// <summary>A recording this game can play.</summary>
        Ok,
        NotFound,
        /// <summary>Not a recording, or not one this version of Netick reads.</summary>
        NotARecording,
        /// <summary>Recorded by another version of the game, or with other content: a replay refuses it.</summary>
        VersionMismatch
    }

    /// <summary>What a recording holds: a clip's, a file's, or what <see cref="ReplayFile.ReadInfo"/> found.</summary>
    public readonly struct ReplayInfo
    {
        public ReplayFileStatus Status             { get; }
        /// <summary>The version of the game that recorded it.</summary>
        public string           GameVersion        { get; }
        /// <summary>What identified what the game could spawn when it was recorded.</summary>
        public ulong            ContentFingerprint { get; }
        public float            TickRate           { get; }
        /// <summary>The tick playback starts at.</summary>
        public Tick             StartTick          { get; }
        public Tick             LastTick           { get; }
        public int              FrameCount         { get; }
        /// <summary>The most frames from one keyframe to the next; 0 when only the info was read.</summary>
        public int              LongestKeyframeRun { get; }
        /// <summary>Its recorder closed it; a file cut short plays up to its last whole tick.</summary>
        public bool             IsComplete         { get; }
        public bool             IsCompressed       { get; }
        /// <summary>The bytes the recorder was given to describe it; empty when none.</summary>
        public byte[]           Metadata           { get; }
        public int              MaxEntities        { get; }
        public int              MaxPeers           { get; }
        public int              MaxGroups          { get; }
        public ulong            StateBlockBytes    { get; }

        /// <summary>Playable seconds.</summary>
        public float Duration { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => TickRate > 0f && LastTick >= StartTick ? (LastTick - StartTick) / TickRate : 0f; }

        internal ReplayInfo(ReplayFileStatus status) : this() => (Status, Metadata) = (status, Array.Empty<byte>());

        internal unsafe ReplayInfo(in NetickReplayInfo raw, ReplayFileStatus status = ReplayFileStatus.Ok)
        {
            Status             = status;
            GameVersion        = raw.GameVersionBytes > 0 ? Encoding.UTF8.GetString(raw.GameVersion, raw.GameVersionBytes) : string.Empty;
            ContentFingerprint = raw.ContentFingerprint;
            TickRate           = raw.TickRate;
            StartTick          = Tick.FromNative(raw.StartTick);
            LastTick           = Tick.FromNative(raw.LastTick);
            FrameCount         = raw.FrameCount;
            LongestKeyframeRun = raw.LongestKeyframeRun;
            IsComplete         = raw.Complete != 0;
            IsCompressed       = raw.Compressed != 0;
            Metadata           = new ReadOnlySpan<byte>(raw.Metadata, raw.MetadataBytes).ToArray();
            MaxEntities        = raw.MaxEntities;
            MaxPeers           = raw.MaxPeers;
            MaxGroups          = raw.MaxGroups;
            StateBlockBytes    = raw.StateBlockBytes;
        }
    }

    /// <summary>Replay files, kept in <see cref="Storage"/>: a new file's path, the latest one in a folder, what one
    /// holds, and opening one to play. Their bytes move to and from storage on threads of their own, so the game never
    /// waits on the disk or on compression.</summary>
    public static unsafe class ReplayFile
    {
        /// <summary>Replay files are written and read on threads of their own. Set false where threads are not
        /// available; off by default on WebGL. Read when a file starts being written or read.</summary>
        public static bool UseThreads { get; set; }
#if UNITY_WEBGL && !UNITY_EDITOR
            = false;
#else
            = true;
#endif

        /// <summary>Where recordings are written and read: files on disk unless set.</summary>
        public static IReplayStorage Storage
        {
            get => _storage;
            set => _storage = value ?? throw new ArgumentNullException(nameof(value));
        }

        private static IReplayStorage _storage = new DiskReplayStorage();

        public const string Extension = "nreplay";

        internal static int BlockBytes;

        /// <summary>A path in <paramref name="folder"/> no recording has: the time it is made, then a part of its own.</summary>
        public static string NewPath(string folder)
            => Path.Combine(folder, $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss}_{Guid.NewGuid().ToString("N").Substring(0, 8)}.{Extension}");

        /// <summary>The recording file in <paramref name="folder"/> written last; null when there is none.</summary>
        public static string Latest(string folder)
            => Directory.Exists(folder)
                ? new DirectoryInfo(folder).GetFiles($"*.{Extension}").OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault()?.FullName
                : null;

        /// <summary>What the recording at <paramref name="address"/> holds, from a few small reads however long it is.
        /// <see cref="ReplayFileStatus.VersionMismatch"/> when recorded by a game version other than
        /// <paramref name="gameVersion"/>, or, when <paramref name="contentFingerprint"/> is given, with other content.</summary>
        public static ReplayInfo ReadInfo(string address, string gameVersion, ulong? contentFingerprint = null)
        {
            var buffer = new NativeBytes();
            var reader = default(NetickReplayReaderId);
            try
            {
                ReplayFileWriter.WaitFor(address, _storage);
                using Stream file = _storage.Open(address);
                if (file == null)
                    return new ReplayInfo(ReplayFileStatus.NotFound);
                reader = NetickNative.ReplayReaderCreate(file.Length, 1, null);
                NetickReplayInfo raw;
                if (reader.IsNull || !ReplayIO.Serve(reader, file, ref buffer) || NetickNative.ReplayReaderInfo(reader, &raw) == 0)
                    return new ReplayInfo(ReplayFileStatus.NotARecording);
                var info = new ReplayInfo(in raw);
                return Plays(info, gameVersion, contentFingerprint) ? info : new ReplayInfo(in raw, ReplayFileStatus.VersionMismatch);
            }
            catch (Exception)
            {
                return new ReplayInfo(ReplayFileStatus.NotARecording);
            }
            finally
            {
                if (!reader.IsNull)
                    NetickNative.ReplayReaderDestroy(reader);
                buffer.Free();
            }
        }

        /// <summary><see cref="ReadInfo"/> on a background thread when <see cref="UseThreads"/> allows.</summary>
        public static Task<ReplayInfo> ReadInfoAsync(string address, string gameVersion, ulong? contentFingerprint = null)
            => UseThreads ? Task.Run(() => ReadInfo(address, gameVersion, contentFingerprint)) : Task.FromResult(ReadInfo(address, gameVersion, contentFingerprint));

        /// <summary>Wait until every closed recording this process is still writing is complete; one still open is not
        /// waited for. Close the recordings, then call it as the application quits, if it can quit without the
        /// process ending; the end of the process waits by itself.</summary>
        public static void WaitForWrites() => ReplayFileWriter.WaitForAll();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool Plays(in ReplayInfo info, string gameVersion, ulong? content)
            => info.GameVersion == gameVersion && (!content.HasValue || content.Value == info.ContentFingerprint);
    }

    /// <summary>Where recordings are kept (<see cref="ReplayFile.Storage"/>). An address names one recording, as a
    /// path names a file.</summary>
    public interface IReplayStorage
    {
        /// <summary>A new recording at <paramref name="address"/>, replacing any there, written from start to end and
        /// disposed once complete. Throw when it cannot be made.</summary>
        Stream Create(string address);

        /// <summary>The recording at <paramref name="address"/> to read, able to seek; null when there is none.</summary>
        Stream Open(string address);
    }

    /// <summary>Recordings as files on disk: an address is a path. A folder that does not exist is made.</summary>
    public sealed class DiskReplayStorage : IReplayStorage
    {
        public Stream Create(string address)
        {
            string folder = Path.GetDirectoryName(Path.GetFullPath(address));
            if (!string.IsNullOrEmpty(folder))
                Directory.CreateDirectory(folder);
            return new FileStream(address, FileMode.Create, FileAccess.Write, FileShare.Read, 1);
        }

        public Stream Open(string address)
            => File.Exists(address) ? new FileStream(address, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, ReplayIO.Chunk) : null;
    }

    /// <summary>Writes a recording to a file as it happens, one frame per tick. Frames gather in native memory and
    /// go to a thread of its own a batch at a time; the thread gives them to the core's writer and appends what it
    /// hands back. The file is complete once the task <see cref="Close"/> returns completes; a closed file still
    /// being written is waited for by anything in this process that opens it, and by the process ending.</summary>
    public sealed unsafe class ReplayFileWriter
    {
        private const int FileBatch = 1 << 16;

        private static readonly Dictionary<string, ReplayFileWriter> Writing = new();

        private readonly string                     _address, _key;
        private readonly Stream                     _file;
        private readonly TaskCompletionSource<bool> _written = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Thread                     _thread;
        private readonly Queue<NativeBytes>         _queue   = new();
        private readonly Stack<NativeBytes>         _free    = new();
        private NativeBytes                         _batch;
        private bool                                _closing;
        private volatile bool                       _closed, _failed;
        private NetickReplayWriterId                _writer;   // used by the thread doing the writing
        private long                                _at;

        static ReplayFileWriter() => AppDomain.CurrentDomain.ProcessExit += (_, _) => WaitForAll();

        /// <summary>Create the file. The world's <paramref name="config"/>, the game's version and
        /// <paramref name="contentFingerprint"/> (what identifies what the game can spawn, so a replay can refuse a
        /// recording it would play wrong) and <paramref name="metadata"/> of your own describe it.
        /// <paramref name="threaded"/> defaults to <see cref="ReplayFile.UseThreads"/>, <paramref name="storage"/> to
        /// <see cref="ReplayFile.Storage"/>. Throws when the file cannot be created.</summary>
        public ReplayFileWriter(
            string              address,
            in NetickConfigData config,
            float               tickRate,
            string              gameVersion,
            ulong               contentFingerprint,
            ReadOnlySpan<byte>  metadata,
            bool                compress = false,
            bool?               threaded = null,
            IReplayStorage      storage  = null)
        {
            storage  ??= ReplayFile.Storage;
            _address = address;
            _key     = Key(address, storage);
            byte* version = stackalloc byte[ReplayIO.MaxVersion];
            fixed (byte* m = metadata)
            {
                NetickReplayDesc desc = ReplayIO.Desc(tickRate, contentFingerprint, gameVersion, version, m, metadata.Length, compress);
                NetickConfigData cfg  = config;
                _writer = NetickNative.ReplayWriterCreate(&cfg, &desc);
            }

            if (_writer.IsNull)
                throw new InvalidOperationException("ReplayWriterCreate failed: out of memory, or too many writers exist");
            WaitFor(_key);   // a recording to this file that is still being written finishes first
            try
            {
                _file = storage.Create(address);
            }
            catch
            {
                NetickNative.ReplayWriterDestroy(_writer);
                throw;
            }

            if (threaded ?? ReplayFile.UseThreads)
            {
                lock (Writing)
                    Writing[_key] = this;
                _thread = new Thread(Run) { IsBackground = true, Name = "Netick Replay Writer" };
                _thread.Start();
            }
            else
                Write(default);
        }

        /// <summary>Bytes in the file so far; frames still gathered or queued are not counted yet.</summary>
        public long BytesWritten => Interlocked.Read(ref _at);

        /// <summary>Write the frame recorded at <paramref name="tick"/>. False once the file can no longer be written;
        /// the reason is logged.</summary>
        public bool Write(Tick tick, ReadOnlySpan<byte> frame, bool keyframe)
        {
            if (_closed)
                throw new ObjectDisposedException(nameof(ReplayFileWriter));
            if (_batch.Length >= FileBatch)
                Hand();
            if ((uint)frame.Length > 0x7FFFFFF0u)
                throw new ArgumentOutOfRangeException(nameof(frame));
            int  at   = _batch.Length;
            long need = (long)at + 8 + (((long)frame.Length + 3) & ~3L);
            if (need > int.MaxValue)
                throw new OverflowException("Replay batch exceeded maximum size.");
            _batch.Resize((int)need);
            byte* b = _batch.Ptr + at;
            *(uint*)b       = tick.Native;
            *(uint*)(b + 4) = (uint)frame.Length | (keyframe ? 1u << 31 : 0u);
            frame.CopyTo(new Span<byte>(b + 8, frame.Length));
            return !_failed;
        }

        /// <summary>Write the last frames and end the file. The task completes once it is complete.</summary>
        public Task Close()
        {
            if (_closed)
                return _written.Task;
            _closed = true;
            if (_batch.Length > 0)
                Hand();
            if (_thread == null)
                Finish();
            else
                lock (_queue)
                {
                    _closing = true;
                    Monitor.Pulse(_queue);
                }

            _batch.Free();
            return _written.Task;
        }

        private void Hand()
        {
            if (_thread == null || _failed)
            {
                Write(_batch);
                _batch.Clear();
                return;
            }

            lock (_queue)
            {
                _queue.Enqueue(_batch);
                _batch = _free.Count > 0 ? _free.Pop() : default;
                Monitor.Pulse(_queue);
            }
        }

        private void Run()
        {
            Write(default);
            while (true)
            {
                NativeBytes batch;
                lock (_queue)
                {
                    while (_queue.Count == 0 && !_closing)
                        Monitor.Wait(_queue);
                    if (_queue.Count == 0)
                        break;
                    batch = _queue.Dequeue();
                }

                Write(batch);
                batch.Clear();
                lock (_queue)
                    _free.Push(batch);
            }

            Finish();
            lock (_queue)
                while (_free.Count > 0)
                    _free.Pop().Free();
            lock (Writing)
            {
                if (Writing.TryGetValue(_key, out ReplayFileWriter w) && w == this)
                    Writing.Remove(_key);
                Monitor.PulseAll(Writing);
            }
        }

        private void Write(NativeBytes batch)
        {
            if (_failed)
                return;
            try
            {
                byte* b = batch.Ptr;
                for (int at = 0; at < batch.Length;)
                {
                    uint word   = *(uint*)(b + at + 4);
                    int  length = (int)(word & ~(1u << 31));
                    if (NetickNative.ReplayWriterWrite(_writer, b + at + 8, length, *(uint*)(b + at), (byte)(word >> 31)) == 0)
                        throw new IOException("the recording refused a frame, or ran out of memory");
                    at += 8 + ((length + 3) & ~3);
                }

                Pop();
            }
            catch (Exception e)
            {
                Fail(e);
            }
        }

        private void Pop()
        {
            IntPtr bytes;
            int    length;
            while (NetickNative.ReplayWriterPop(_writer, &bytes, &length) != 0)
            {
                ReplayIO.Write(_file, new ReadOnlySpan<byte>(bytes.ToPointer(), length));
                Interlocked.Add(ref _at, length);   // read from the game's thread
            }
        }

        private void Finish()
        {
            try
            {
                if (!_failed)
                {
                    NetickNative.ReplayWriterClose(_writer);
                    Pop();
                }
            }
            catch (Exception e)
            {
                Fail(e);
            }
            finally
            {
                try
                {
                    _file.Dispose();
                }
                catch (Exception e)
                {
                    Fail(e);
                }
            }

            NetickNative.ReplayWriterDestroy(_writer);
            _writer = default;
            _written.TrySetResult(!_failed);
        }

        private void Fail(Exception e)
        {
            if (_failed)
                return;
            _failed = true;
            NetickLogger.LogWarning($"[Netick] Recording to '{_address}' stopped: {e.Message}");
        }

        // What names one recording: a file by its full path, in any case on Windows, which ignores it; else the
        // address as given.
        internal static string Key(string address, IReplayStorage storage)
        {
            if (storage is not DiskReplayStorage)
                return address;
            string full = Path.GetFullPath(address);
            return RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? full.ToUpperInvariant() : full;
        }

        internal static void WaitFor(string address, IReplayStorage storage) => WaitFor(Key(address, storage));

        // A recording still open is never waited for: only its Close ends it, perhaps on the waiting thread.
        private static void WaitFor(string key)
        {
            lock (Writing)
                while (Writing.TryGetValue(key, out ReplayFileWriter w) && w._closed)
                    Monitor.Wait(Writing);
        }

        internal static void WaitForAll()
        {
            lock (Writing)
                while (AnyClosed())
                    Monitor.Wait(Writing);
        }

        private static bool AnyClosed()
        {
            foreach (ReplayFileWriter w in Writing.Values)
                if (w._closed)
                    return true;
            return false;
        }
    }

    /// <summary>Reads a recording from a file as it plays: the core's reader holds the index and the bytes around the
    /// frames being taken, and names what it needs next; a thread of its own reads it ahead when
    /// <see cref="ReplayFile.UseThreads"/> allows. Memory does not grow with the length of the recording.</summary>
    public sealed unsafe class ReplayFileReader : IDisposable
    {
        private NetickReplayReaderId _reader;
        private Stream               _file;
        private NativeBytes          _buffer;
        // With a thread: one read at a time, asked for by the caller's thread and made by the thread.
        private Thread          _thread;
        private readonly object _lock = new();
        private NativeBytes     _read;
        private long            _askAt;
        private int             _askLength;
        private bool            _asked, _done, _readFailed, _stop;

        public ReplayInfo Info { get; private set; }

        internal NetickReplayReaderId Id => _reader;

        private ReplayFileReader() { }

        /// <summary>The recording at <paramref name="address"/>, or null when there is none or it is not one. A recording
        /// to it that this process is still writing finishes first. <paramref name="threaded"/> defaults to
        /// <see cref="ReplayFile.UseThreads"/>, <paramref name="storage"/> to <see cref="ReplayFile.Storage"/>.</summary>
        public static ReplayFileReader Open(string address, bool? threaded = null, IReplayStorage storage = null)
        {
            storage ??= ReplayFile.Storage;
            ReplayFileWriter.WaitFor(address, storage);
            Stream file = storage.Open(address);
            if (file == null)
                return null;
            if (!file.CanSeek)
            {
                file.Dispose();
                throw new InvalidOperationException("A replay storage must open recordings as streams that can seek.");
            }

            var reader = new ReplayFileReader { _file = file };
            try
            {
                NetickReplayInfo raw;
                reader._reader = NetickNative.ReplayReaderCreate(file.Length, 0, null);
                if (reader._reader.IsNull || !ReplayIO.Serve(reader._reader, file, ref reader._buffer) || NetickNative.ReplayReaderInfo(reader._reader, &raw) == 0)
                {
                    reader.Dispose();
                    return null;
                }

                reader.Info = new ReplayInfo(in raw);
            }
            catch (Exception)
            {
                reader.Dispose();
                return null;
            }

            if (threaded ?? ReplayFile.UseThreads)
            {
                reader._thread = new Thread(reader.Run) { IsBackground = true, Name = "Netick Replay Reader" };
                reader._thread.Start();
            }

            return reader;
        }

        /// <summary>The latest frame at or before <paramref name="tick"/>, or -1 when there is none.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int FrameAt(Tick tick) => NetickNative.ReplayReaderFrameAt(_reader, tick.Native);

        /// <summary>The keyframe <paramref name="frame"/> decodes from.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int KeyframeOf(int frame) => NetickNative.ReplayReaderKeyframeOf(_reader, frame);

        /// <summary>Frames will be taken from <paramref name="frame"/> on: read ahead from there.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void ReadFrom(int frame) => NetickNative.ReplayReaderReadFrom(_reader, frame);

        /// <summary>The bytes of <paramref name="frame"/>, valid until the next call; waits for them to be read. False
        /// when the file does not hold the frame whole and undamaged.</summary>
        public bool Take(int frame, out Tick tick, out ReadOnlySpan<byte> bytes)
        {
            while (true)
            {
                IntPtr p;
                int    length;
                uint   at;
                int    got = NetickNative.ReplayReaderTake(_reader, frame, &p, &length, &at);
                tick  = Tick.FromNative(at);
                bytes = got > 0 ? new ReadOnlySpan<byte>(p.ToPointer(), length) : default;
                if (got != 0 || !Pump(wait: true))
                    return got > 0;
            }
        }

        internal bool Pump(bool wait)
        {
            if (_thread == null)
                return ReplayIO.Serve(_reader, _file, ref _buffer);
            lock (_lock)
                while (true)
                {
                    if (_done)
                    {
                        _done = _asked = false;
                        if (_readFailed)
                            return false;
                        NetickNative.ReplayReaderSupply(_reader, _askAt, _read.Ptr, _askLength);
                        if (wait)
                            return true;
                    }

                    long offset;
                    int  length;
                    if (!_asked && NetickNative.ReplayReaderNeed(_reader, &offset, &length) != 0)
                    {
                        (_askAt, _askLength, _asked) = (offset, length, true);
                        Monitor.PulseAll(_lock);
                    }

                    if (!wait || !_asked)
                        return true;
                    while (!_done && !_stop)
                        Monitor.Wait(_lock);
                    if (_stop)
                        return false;
                }
        }

        private void Run()
        {
            while (true)
            {
                long at;
                int  length;
                lock (_lock)
                {
                    while (!_stop && (!_asked || _done))
                        Monitor.Wait(_lock);
                    if (_stop)
                        return;
                    (at, length) = (_askAt, _askLength);
                }

                bool read;
                try
                {
                    read = ReplayIO.ReadAt(_file, at, length, ref _read);
                }
                catch (Exception)
                {
                    read = false;
                }

                lock (_lock)
                {
                    (_readFailed, _done) = (!read, true);
                    Monitor.PulseAll(_lock);
                }
            }
        }

        public void Dispose()
        {
            if (_thread != null)
            {
                lock (_lock)
                {
                    _stop = true;
                    Monitor.PulseAll(_lock);
                }

                _thread.Join();
                _thread = null;
            }

            if (!_reader.IsNull)
                NetickNative.ReplayReaderDestroy(_reader);
            _reader = default;
            _file?.Dispose();
            _file = null;
            _buffer.Free();
            _read.Free();
        }
    }

    internal static unsafe class ReplayIO
    {
        internal const int Chunk = 1 << 16;

        internal static bool Serve(NetickReplayReaderId reader, Stream file, ref NativeBytes buffer)
        {
            long offset;
            int  length;
            while (NetickNative.ReplayReaderNeed(reader, &offset, &length) != 0)
            {
                if (!ReadAt(file, offset, length, ref buffer))
                    return false;
                NetickNative.ReplayReaderSupply(reader, offset, buffer.Ptr, length);
            }

            return true;
        }

        internal static bool ReadAt(Stream file, long offset, int length, ref NativeBytes to)
        {
            file.Position = offset;
            return ReadFully(file, to.Resize(length));
        }

        internal static bool ReadFully(Stream from, Span<byte> to)
        {
            for (int at = 0, got; at < to.Length; at += got)
                if ((got = from.Read(to.Slice(at, Math.Min(Chunk, to.Length - at)))) <= 0)
                    return false;
            return true;
        }

        internal static void Write(Stream to, ReadOnlySpan<byte> bytes)
        {
            for (int at = 0; at < bytes.Length; at += Chunk)
                to.Write(bytes.Slice(at, Math.Min(Chunk, bytes.Length - at)));
        }

        internal const int MaxVersion = 1024;   // NK_REPLAY_MAX_VERSION_BYTES

        /// <summary>A recording's description for the core. <paramref name="version"/> holds <see cref="MaxVersion"/>
        /// bytes; it and <paramref name="metadata"/> must stay valid while the description is used.</summary>
        internal static NetickReplayDesc Desc(float tickRate, ulong contentFingerprint, string gameVersion, byte* version, byte* metadata, int metadataBytes, bool compress, Tick startTick = default)
        {
            gameVersion ??= string.Empty;
            int versionBytes = Encoding.UTF8.GetByteCount(gameVersion);
            if (!(tickRate > 0f) || versionBytes > MaxVersion)
                throw new ArgumentException("A recording needs a positive tick rate and a game version of at most 1024 bytes.");
            Encoding.UTF8.GetBytes(gameVersion, new Span<byte>(version, versionBytes));
            return new NetickReplayDesc
            {
                ContentFingerprint = contentFingerprint,
                GameVersion        = version,
                GameVersionBytes   = versionBytes,
                Metadata           = metadata,
                MetadataBytes      = metadataBytes,
                TickRate           = tickRate,
                Compress           = compress ? 1 : 0,
                BlockBytes         = ReplayFile.BlockBytes,
                StartTick          = startTick.Native,
            };
        }

        internal static NetickReplayReaderId OpenInMemory(byte* bytes, int length, bool infoOnly)
        {
            NetickReplayReaderId reader = NetickNative.ReplayReaderCreate(length, (byte)(infoOnly ? 1 : 0), null);
            ServeMemory(reader, bytes);
            return reader;
        }

        internal static void ServeMemory(NetickReplayReaderId reader, byte* bytes)
        {
            long offset;
            int  length;
            while (NetickNative.ReplayReaderNeed(reader, &offset, &length) != 0)
                NetickNative.ReplayReaderSupply(reader, offset, bytes + offset, length);
        }
    }
}
