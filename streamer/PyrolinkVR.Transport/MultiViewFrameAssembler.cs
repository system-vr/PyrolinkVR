namespace PyrolinkVR.Transport;

/// <summary>
/// Reassembles one **frame** made of several independently-coded views.
///
/// <para>
/// The adopted bandwidth architecture codes four views per frame (focus and
/// peripheral, per eye), and each is a separate coded unit with its own fragment
/// count. So a frame is not one reassembly problem, it is four — and this owns the
/// four of them.
/// </para>
///
/// <para>
/// Why per-view rather than one flat fragment space: the completeness frontier is
/// what makes decode-while-streaming work, and a frontier only means something
/// within a view. If all four views shared one index space, a missing focus
/// fragment would block peripheral decoding that has nothing to do with it.
/// </para>
/// </summary>
public sealed class MultiViewFrameAssembler
{
    private readonly FrameReassembler?[] _views;

    public MultiViewFrameAssembler(uint frameIndex, int maxFragmentSize, int viewCount = 4)
    {
        if (viewCount <= 0) throw new ArgumentOutOfRangeException(nameof(viewCount));
        if (maxFragmentSize <= 0) throw new ArgumentOutOfRangeException(nameof(maxFragmentSize));

        FrameIndex = frameIndex;
        MaxFragmentSize = maxFragmentSize;
        ViewCount = viewCount;
        _views = new FrameReassembler?[viewCount];
    }

    public uint FrameIndex { get; }
    public int MaxFragmentSize { get; }
    public int ViewCount { get; }

    /// <summary>
    /// Stores one fragment. The view's reassembler is created on first sight of
    /// that view, using the fragment count from the header — so the assembler does
    /// not need the frame's shape up front, and a frame with only two views costs
    /// only two.
    /// </summary>
    public bool Add(byte viewIndex, ushort fragmentCount, ushort fragmentIndex, ReadOnlySpan<byte> payload)
    {
        if (viewIndex >= ViewCount) return false;
        if (fragmentCount == 0) return false;
        if (fragmentIndex >= fragmentCount) return false;

        var view = _views[viewIndex];
        if (view is null)
        {
            view = new FrameReassembler(FrameIndex, fragmentCount, MaxFragmentSize);
            _views[viewIndex] = view;
        }
        else if (view.FragmentCount != fragmentCount)
        {
            // Two different fragment counts for the same view means the sender and
            // receiver disagree about the frame's shape. Drop rather than guess: a
            // wrong reassembly produces a corrupt frame that decodes to garbage.
            return false;
        }

        return view.Add(fragmentIndex, payload);
    }

    /// <summary>The reassembler for one view, or null if no fragment of it has arrived.</summary>
    public FrameReassembler? View(int viewIndex)
        => (uint)viewIndex < (uint)ViewCount ? _views[viewIndex] : null;

    /// <summary>How many bytes a view has delivered so far; 0 if none arrived.</summary>
    public int BytesReceived(int viewIndex) => View(viewIndex)?.ReceivedBytes ?? 0;

    /// <summary>True when at least one view is complete. Enough to start compositing that view.</summary>
    public bool AnyViewComplete
    {
        get
        {
            foreach (var v in _views)
            {
                if (v is not null && v.IsComplete) return true;
            }
            return false;
        }
    }

    /// <summary>True when every view that has been seen is complete.</summary>
    public bool AllSeenViewsComplete
    {
        get
        {
            var any = false;
            foreach (var v in _views)
            {
                if (v is null) continue;
                any = true;
                if (!v.IsComplete) return false;
            }
            return any;
        }
    }

    /// <summary>
    /// Views that have arrived but are incomplete, which is the set a repair
    /// mechanism would target. A view that has not arrived at all is not listed:
    /// that is a connection problem, not a loss problem.
    /// </summary>
    public IReadOnlyList<int> IncompleteViews()
    {
        List<int>? incomplete = null;
        for (var i = 0; i < _views.Length; i++)
        {
            var v = _views[i];
            if (v is null || v.IsComplete) continue;
            (incomplete ??= []).Add(i);
        }
        return incomplete ?? (IReadOnlyList<int>)Array.Empty<int>();
    }

    /// <summary>Total bytes received across all views.</summary>
    public int TotalBytesReceived
    {
        get
        {
            var total = 0;
            foreach (var v in _views)
            {
                if (v is not null) total += v.ReceivedBytes;
            }
            return total;
        }
    }
}