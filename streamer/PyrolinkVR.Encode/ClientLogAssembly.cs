using System.Text;

namespace PyrolinkVR.Encode;

/// <summary>
/// Reassembles the headset's log from the <c>CLOG</c> chunks that arrive on the control
/// channel.
/// </summary>
/// <remarks>
/// <para>
/// The log is pulled, not pushed: the streamer asks with <c>LOGR</c> and the client answers
/// with a numbered sequence of chunks. That ordering matters at teardown, because a client
/// that pushed its log on disconnect would be racing the <c>BYE</c> that ends the session.
/// </para>
/// <para>
/// Every chunk carries the request sequence it belongs to. A snapshot request can still be
/// in flight when the session ends and a final request goes out, and without that id a late
/// chunk from the snapshot would be spliced into the final bundle.
/// </para>
/// <para>
/// Chunks are stored by index rather than appended in arrival order, so a reordered or
/// retransmitted chunk lands in the right place instead of corrupting the text.
/// </para>
/// </remarks>
public sealed class ClientLogAssembly
{
    private readonly object _lock = new();
    private readonly Dictionary<ushort, byte[]> _chunks = [];
    private byte _requestSeq;
    private ushort _chunkCount;
    private uint _totalBytes;
    private bool _started;
    private string? _failure;

    /// <summary>The request sequence currently being assembled, or 0 before the first request.</summary>
    public byte RequestSeq
    {
        get { lock (_lock) return _requestSeq; }
    }

    /// <summary>How many chunks the current request will produce, once known.</summary>
    public ushort ChunkCount
    {
        get { lock (_lock) return _chunkCount; }
    }

    /// <summary>How many distinct chunks have arrived for the current request.</summary>
    public int ReceivedCount
    {
        get { lock (_lock) return _chunks.Count; }
    }

    /// <summary>True once every chunk of the current request has arrived.</summary>
    public bool IsComplete
    {
        get
        {
            lock (_lock)
                return _started && _chunkCount > 0 && _chunks.Count == _chunkCount;
        }
    }

    /// <summary>
    /// Why the last request produced nothing, or null when it succeeded or is still running.
    /// </summary>
    public string? Failure
    {
        get { lock (_lock) return _failure; }
    }

    /// <summary>
    /// Starts a new request, discarding anything left over from the previous one.
    /// </summary>
    /// <param name="requestSeq">The sequence written into the <c>LOGR</c> payload.</param>
    public void Begin(byte requestSeq)
    {
        lock (_lock)
        {
            _requestSeq = requestSeq;
            _chunks.Clear();
            _chunkCount = 0;
            _totalBytes = 0;
            _started = true;
            _failure = null;
        }
    }

    /// <summary>
    /// Records a chunk.
    /// </summary>
    /// <returns>
    /// True when the chunk belonged to the current request and was stored; false when it was
    /// stale, malformed or a duplicate.
    /// </returns>
    public bool Accept(StreamerScheduling.LogChunk chunk, ReadOnlySpan<byte> payload)
    {
        lock (_lock)
        {
            if (!_started || chunk.RequestSeq != _requestSeq) return false;
            const int MaxChunksPerUpload = 2048;
            const uint MaxTotalBytesPerUpload = 4 * 1024 * 1024;
            const int MaxChunkSize = 1200;
            if (chunk.ChunkCount == 0 || chunk.ChunkCount > MaxChunksPerUpload ||
                chunk.TotalBytes > MaxTotalBytesPerUpload ||
                chunk.TotalBytes > (ulong)chunk.ChunkCount * MaxChunkSize)
            {
                _failure = "the headset sent an oversized log transfer header";
                return false;
            }

            // The first chunk fixes the shape of the transfer. A later chunk that disagrees
            // means the client restarted the request without telling us, so the safest
            // reading is that the whole transfer is suspect.
            if (_chunkCount == 0)
            {
                _chunkCount = chunk.ChunkCount;
                _totalBytes = chunk.TotalBytes;
            }
            else if (chunk.ChunkCount != _chunkCount)
            {
                _failure = "the headset changed the chunk count mid-transfer";
                return false;
            }

            if (_chunks.ContainsKey(chunk.ChunkIndex)) return false;

            var data = payload.Slice(chunk.DataOffset, chunk.DataLength).ToArray();
            _chunks[chunk.ChunkIndex] = data;
            return true;
        }
    }

    /// <summary>
    /// The chunk index the streamer is still waiting for, or null when nothing is missing.
    /// </summary>
    public ushort? NextMissing()
    {
        lock (_lock)
        {
            if (!_started || _chunkCount == 0) return null;
            for (ushort i = 0; i < _chunkCount; i++)
            {
                if (!_chunks.ContainsKey(i)) return i;
            }
            return null;
        }
    }

    /// <summary>
    /// Joins the chunks into text, or returns null when the transfer is incomplete.
    /// </summary>
    /// <param name="maxBytes">Cap applied from the end, or 0 for no cap.</param>
    public string? TryTakeText(int maxBytes = 0)
    {
        byte[] joined;
        lock (_lock)
        {
            if (!_started || _chunkCount == 0 || _chunks.Count != _chunkCount) return null;

            var total = 0;
            for (ushort i = 0; i < _chunkCount; i++) total += _chunks[i].Length;

            joined = new byte[total];
            var offset = 0;
            for (ushort i = 0; i < _chunkCount; i++)
            {
                var data = _chunks[i];
                data.CopyTo(joined, offset);
                offset += data.Length;
            }

            // Consumed: a second call must not hand back the same text for a new bundle.
            _chunks.Clear();
            _chunkCount = 0;
            _started = false;
        }

        var text = Encoding.UTF8.GetString(joined);
        return maxBytes > 0 ? CapFromEnd(text, maxBytes) : text;
    }

    /// <summary>Records why the request produced nothing, for the bundle's manifest.</summary>
    public void Fail(string reason)
    {
        lock (_lock) _failure = reason;
    }

    /// <summary>Forgets the current request without producing text.</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _chunks.Clear();
            _chunkCount = 0;
            _totalBytes = 0;
            _started = false;
        }
    }

    /// <summary>Total size the client announced for the current request.</summary>
    public uint TotalBytes
    {
        get { lock (_lock) return _totalBytes; }
    }

    private static string CapFromEnd(string text, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes) return text;

        // Walk back from the end until the budget is spent, then start at the next line
        // boundary so the bundle never begins with half a line.
        var budget = maxBytes;
        var index = text.Length;
        while (index > 0 && budget > 0)
        {
            index--;
            budget -= Encoding.UTF8.GetByteCount(text.AsSpan(index, 1));
        }

        var newline = text.IndexOf('\n', index);
        return newline >= 0 ? text[(newline + 1)..] : text[index..];
    }
}
