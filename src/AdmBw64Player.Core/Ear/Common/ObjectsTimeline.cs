namespace AdmBw64Player.Ear;

/// <summary>
/// Where an object is between two of its blocks at one moment: its gains are those of <see cref="From"/>
/// and <see cref="To"/> mixed by <see cref="Mix"/> (0 is all From, 1 is all To). Silent when To is null.
/// </summary>
public readonly record struct TimelinePoint(ObjectsBlock? From, ObjectsBlock? To, double Mix);

/// <summary>
/// Interprets the timing of an object's blocks the way the BEAR does (GainCalcObjects in visr_bear),
/// as a function of time instead of a stream of updates, so playback can start anywhere.
/// </summary>
public static class ObjectsTimeline {
    /// <summary>
    /// The blocks that determine an object's gains at <paramref name="time"/>, in seconds.
    /// </summary>
    /// <param name="blocks">The object's blocks in order of start time.</param>
    public static TimelinePoint At(IReadOnlyList<ObjectsBlock> blocks, double time) {
        // The current block is the last one that has started, as blocks are fed to the renderer when they start
        int current = -1;
        for (int i = 0; i < blocks.Count; i++) {
            if (blocks[i].Start is not double start || blocks[i].Duration == null) {
                return new(null, blocks[i], 1); // An untimed block applies to the whole file
            }
            if (start > time) {
                break;
            }
            current = i;
        }
        if (current < 0) {
            return default;
        }

        ObjectsBlock block = blocks[current];
        double blockStart = block.Start!.Value, blockEnd = blockStart + block.Duration!.Value;
        if (time > blockEnd) {
            return default;
        }

        // A block is only moved into from one that ends exactly where it starts
        ObjectsBlock? previous = current > 0 ? blocks[current - 1] : null;
        bool follows = previous != null && Math.Abs(previous.Start!.Value + previous.Duration!.Value - blockStart) < 1e-9;
        double interpolation = follows ? Math.Min(block.InterpolationLength ?? block.Duration.Value, block.Duration.Value) : 0;
        if (interpolation <= 0 || time >= blockStart + interpolation) {
            return new(null, block, 1);
        }
        return new(previous, block, (time - blockStart) / interpolation);
    }
}
