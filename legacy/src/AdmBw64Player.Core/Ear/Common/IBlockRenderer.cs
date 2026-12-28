namespace AdmBw64Player.Ear;

/// <summary>
/// Renders the channels of a file to an output format, one fixed-size block at a time.
/// Implemented once for loudspeakers and once for headphones.
/// </summary>
public interface IBlockRenderer {
    /// <summary>
    /// Samples per block, for every call to <see cref="Process"/>.
    /// </summary>
    int BlockSize { get; }

    int OutputChannels { get; }

    /// <summary>
    /// How many samples later a sound comes out than it went in, so the caller can line the output up with the file.
    /// </summary>
    int Latency { get; }

    /// <summary>
    /// Render one block.
    /// </summary>
    /// <param name="input">One array of <see cref="BlockSize"/> samples per channel of the file, in file order.
    /// A null entry is a silent (muted) channel.</param>
    /// <param name="blockStart">Position in the file of the block's first sample, which selects the metadata that applies.</param>
    /// <param name="output"><see cref="OutputChannels"/> arrays of <see cref="BlockSize"/> samples, overwritten.</param>
    void Process(ReadOnlySpan<float[]?> input, long blockStart, float[][] output);

    /// <summary>
    /// Forget all history (filter tails, delay lines, gain ramps), as needed before rendering from another position.
    /// </summary>
    void Reset();
}
