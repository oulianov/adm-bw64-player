// Ports the gain caching and interpolation of gain_calc_objects.cpp of visr_bear (GainCalcObjects::Point and PerObject).
using System.Collections;

namespace AdmBw64Player.Ear;

/// <summary>
/// The gains of one object at any time: the gain calculator's results for the object's blocks, mixed as
/// <see cref="ObjectsTimeline"/> says. Results are kept for the blocks in use, so the calculator only runs when
/// playback reaches a new block or <see cref="Invalidate"/> is called.
/// </summary>
/// <param name="channels">Number of gains per block (loudspeakers).</param>
/// <param name="calculate">Computes the direct and diffuse gains of a block.</param>
sealed class ObjectsGains(IReadOnlyList<ObjectsBlock> blocks, int channels, Action<ObjectsBlock, double[], double[]> calculate) {
    /// <summary>
    /// The blocks from one position on. The timeline searches from the start of the list it is given, which for
    /// an object with thousands of blocks would cost more than rendering it.
    /// </summary>
    sealed class Window(IReadOnlyList<ObjectsBlock> blocks) : IReadOnlyList<ObjectsBlock> {
        public int Offset;

        public int Count => blocks.Count - Offset;

        public ObjectsBlock this[int index] => blocks[Offset + index];

        public IEnumerator<ObjectsBlock> GetEnumerator() => blocks.Skip(Offset).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    sealed class Cached(int channels) {
        public ObjectsBlock? Block;
        public readonly double[] Direct = new double[channels], Diffuse = new double[channels];
    }

    readonly Cached first = new(channels), second = new(channels);
    readonly Window window = new(blocks);
    // Start times when all blocks are timed and in order, which is when skipping the blocks already played changes nothing
    readonly double[]? starts = Starts(blocks);
    int current;

    /// <summary>
    /// Forget the calculator's results, as its inputs other than the blocks have changed.
    /// </summary>
    public void Invalidate() => first.Block = second.Block = null;

    /// <summary>
    /// The gains at a time in seconds.
    /// </summary>
    public void At(double time, Span<double> direct, Span<double> diffuse) {
        if (starts != null) {
            // Move to the last block that has started; the timeline also needs the one before it
            if (current >= starts.Length || starts[current] > time) {
                current = 0;
            }
            while (current + 1 < starts.Length && starts[current + 1] <= time) {
                current++;
            }
            window.Offset = Math.Max(current - 1, 0);
        }

        TimelinePoint point = ObjectsTimeline.At(window, time);
        if (point.To == null) {
            direct.Clear();
            diffuse.Clear();
            return;
        }
        Cached to = Gains(point.To, point.From);
        if (point.From == null || point.Mix >= 1) {
            to.Direct.CopyTo(direct);
            to.Diffuse.CopyTo(diffuse);
            return;
        }
        Cached from = Gains(point.From, point.To);
        double p = point.Mix;
        for (int i = 0; i < direct.Length; i++) {
            direct[i] = from.Direct[i] * (1 - p) + to.Direct[i] * p;
            diffuse[i] = from.Diffuse[i] * (1 - p) + to.Diffuse[i] * p;
        }
    }

    /// <summary>
    /// The gains of a block, computed unless they are kept, in which case they replace those of a block
    /// that is not <paramref name="alsoNeeded"/>.
    /// </summary>
    Cached Gains(ObjectsBlock block, ObjectsBlock? alsoNeeded) {
        if (ReferenceEquals(first.Block, block)) {
            return first;
        }
        if (ReferenceEquals(second.Block, block)) {
            return second;
        }
        Cached slot = first.Block != null && ReferenceEquals(first.Block, alsoNeeded) ? second : first;
        slot.Block = null;
        calculate(block, slot.Direct, slot.Diffuse);
        slot.Block = block;
        return slot;
    }

    static double[]? Starts(IReadOnlyList<ObjectsBlock> blocks) {
        double[] starts = new double[blocks.Count];
        for (int i = 0; i < blocks.Count; i++) {
            if (blocks[i].Start is not double start || blocks[i].Duration == null || i > 0 && start < starts[i - 1]) {
                return null;
            }
            starts[i] = start;
        }
        return starts;
    }
}
