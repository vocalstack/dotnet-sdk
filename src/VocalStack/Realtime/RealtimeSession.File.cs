using System;
using System.Globalization;
using System.IO;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;

namespace VocalStack;

public sealed partial class RealtimeSession
{
    private sealed class FileRun
    {
        private readonly SemaphoreSlim _signal = new(0, int.MaxValue);

        public FileRun(string? path, byte[]? bytes, Stream? stream, long origin, int chunkBytes)
        {
            Path = path;
            Bytes = bytes;
            Stream = stream;
            Origin = origin;
            ChunkBytes = Math.Max(1, chunkBytes);
            Stamp = StampNow();
            Reread = Stamp is not null;
        }

        public string? Path { get; }
        public byte[]? Bytes { get; }
        public Stream? Stream { get; }
        public long Origin { get; }
        public int ChunkBytes { get; }
        public (long Length, long Ticks)? Stamp { get; }
        public bool Reread { get; }
        public long? RewindTo { get; set; }
        public long? End { get; set; }
        public bool EofQueued { get; set; }
        public bool Pumping { get; set; }
        public TaskCompletionSource FirstPass { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public (long, long)? StampNow()
        {
            if (Bytes is not null) return (Bytes.LongLength, 0);
            if (Path is not null)
            {
                try
                {
                    var info = new FileInfo(Path);
                    if (!info.Exists) return null;
                    if ((info.Attributes & (FileAttributes.Device | FileAttributes.Directory)) != 0) return null;
                    return (info.Length, info.LastWriteTimeUtc.Ticks);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    return null;
                }
            }
            if (Stream is { CanSeek: true } s)
            {
                try
                {
                    return (s.Length, 0);
                }
                catch (NotSupportedException)
                {
                    return null;
                }
            }
            return null;
        }

        public void Wake()
        {
            try
            {
                _signal.Release();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public async Task WaitAsync(CancellationToken ct)
        {
            try
            {
                await _signal.WaitAsync(TimeSpan.FromMilliseconds(20), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    public Task SendFileAsync(string path, int chunkBytes = FileChunkBytes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        return SendFileAsync(new FileRun(path, null, null, 0, chunkBytes), cancellationToken);
    }

    public Task SendFileAsync(byte[] file, int chunkBytes = FileChunkBytes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        return SendFileAsync(new FileRun(null, file, null, 0, chunkBytes), cancellationToken);
    }

    public Task SendFileAsync(Stream file, int chunkBytes = FileChunkBytes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        return SendFileAsync(new FileRun(null, null, file, 0, chunkBytes), cancellationToken);
    }

    private async Task SendFileAsync(FileRun probe, CancellationToken ct)
    {
        if (!probe.Reread && _ringBytes > 0)
        {
            await SendOnceAsync(probe, ct).ConfigureAwait(false);
            return;
        }
        FileRun run;
        lock (_lock)
        {
            if (_closed || _error is not null || DoneReason is not null) return;
            run = new FileRun(probe.Path, probe.Bytes, probe.Stream, _sent, probe.ChunkBytes);
            if (_file is not null) throw new InvalidOperationException("a file is already being sent on this realtime session");
            _file = run;
            run.Pumping = true;
            _ring.Clear();
            _ringStart = _sent;
        }
        var pump = Task.Run(() => PumpAsync(run));
        using (ct.Register(() => run.FirstPass.TrySetCanceled(ct)))
        {
            var first = await Task.WhenAny(run.FirstPass.Task, pump).ConfigureAwait(false);
            if (first == pump) await pump.ConfigureAwait(false);
            await run.FirstPass.Task.ConfigureAwait(false);
        }
    }

    private async Task SendOnceAsync(FileRun probe, CancellationToken ct)
    {
        Stream s;
        try
        {
            s = probe.Stream ?? (probe.Path is not null ? new FileStream(probe.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, true) : new MemoryStream(probe.Bytes!));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            await CloseAsync().ConfigureAwait(false);
            throw;
        }
        try
        {
            await SendAudioAsync(s, probe.ChunkBytes, true, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException)
        {
            await CloseAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            if (probe.Stream is null) await s.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task PumpAsync(FileRun f)
    {
        Stream? handle = null;
        var pos = f.Origin;
        var opened = false;
        var first = true;
        var buf = new byte[f.ChunkBytes];
        try
        {
            while (true)
            {
                bool rewound;
                bool canRead;
                lock (_lock)
                {
                    if (_closed || _error is not null || DoneReason is not null || _ended) break;
                    rewound = f.RewindTo is not null;
                    if (rewound)
                    {
                        pos = f.RewindTo!.Value;
                        f.RewindTo = null;
                    }
                    else
                    {
                        pos = _sent;
                    }
                    canRead = !_holding && _sent - _pos < FileWindowBytes && (f.End is null || pos < f.End);
                }
                if (rewound)
                {
                    first = false;
                    if (pos < f.Origin || !f.Reread) throw NotReadable(pos - f.Origin);
                    var stamp = f.StampNow();
                    if (stamp is null) throw NotReadAgain(new FileNotFoundException("it is no longer there"));
                    if (stamp != f.Stamp) throw FileChanged();
                    if (handle is not null && handle.CanSeek) handle.Seek(pos - f.Origin, SeekOrigin.Begin);
                    else if (f.Stream is { CanSeek: true } s) s.Seek(pos - f.Origin, SeekOrigin.Begin);
                    else if (handle is not null)
                    {
                        await handle.DisposeAsync().ConfigureAwait(false);
                        handle = null;
                        opened = false;
                    }
                    continue;
                }
                if (!canRead)
                {
                    await f.WaitAsync(_closing.Token).ConfigureAwait(false);
                    continue;
                }
                int n;
                if (f.Bytes is not null)
                {
                    var off = pos - f.Origin;
                    n = (int)Math.Min(buf.Length, Math.Max(0, f.Bytes.LongLength - off));
                    if (n > 0) Buffer.BlockCopy(f.Bytes, (int)off, buf, 0, n);
                }
                else
                {
                    if (!opened)
                    {
                        if (f.Path is not null)
                        {
                            handle = new FileStream(f.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, true);
                            if (pos > f.Origin) handle.Seek(pos - f.Origin, SeekOrigin.Begin);
                        }
                        else
                        {
                            handle = f.Stream!;
                        }
                        opened = true;
                    }
                    n = await handle!.ReadAsync(buf.AsMemory(), _closing.Token).ConfigureAwait(false);
                }
                var queueEof = false;
                lock (_lock)
                {
                    if (f.RewindTo is not null || pos != _sent) continue;
                    if (n == 0)
                    {
                        f.End = pos;
                        if (!f.EofQueued)
                        {
                            f.EofQueued = true;
                            queueEof = true;
                        }
                    }
                    else
                    {
                        var chunk = new byte[n];
                        Buffer.BlockCopy(buf, 0, chunk, 0, n);
                        _ring.Add(new Chunk(chunk, n));
                        _sent += n;
                    }
                }
                if (queueEof)
                {
                    QueueText("{\"type\":\"eof\"}");
                    lock (_lock) f.Pumping = false;
                    f.FirstPass.TrySetResult();
                    first = false;
                }
                else
                {
                    Signal();
                }
            }
        }
        catch (VocalStackException e)
        {
            Fail(e);
            AbortSocket();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            if (first)
            {
                f.FirstPass.TrySetException(e);
                await CloseAsync().ConfigureAwait(false);
                return;
            }
            Fail(NotReadAgain(e));
            AbortSocket();
        }
        finally
        {
            lock (_lock) f.Pumping = false;
            f.FirstPass.TrySetResult();
            if (handle is not null && f.Stream is null) await handle.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void AbortSocket()
    {
        WebSocket ws;
        lock (_lock) ws = _ws;
        try
        {
            ws.Abort();
        }
        catch (Exception)
        {
        }
    }

    private static VocalStackException NotReadable(long start) => new(
        "engine_lost",
        $"The server restarted while the file was being sent and asked for it again from byte {start.ToString(CultureInfo.InvariantCulture)}, but this source can be read only once (a pipe, a device, a stream that cannot seek); send the file again in a new realtime session.",
        retryable: true);

    private static VocalStackException FileChanged() => new(
        "engine_lost",
        "The server restarted while the file was being sent, and the file has changed since it was first read; send it again in a new realtime session.",
        retryable: true);

    private static VocalStackException NotReadAgain(Exception cause) => new(
        "engine_lost",
        $"The server restarted while the file was being sent, and the file could not be read again: {cause.Message}",
        retryable: true,
        innerException: cause);
}
