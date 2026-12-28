// Ports the behaviour of VISR's rcl::FirFilterMatrix and rcl::InterpolatingFirFilterMatrix (rbbl::MultichannelConvolverUniform
// and rbbl::CrossfadingConvolverUniform), which the BEAR's dsp.cpp uses for its BRIRs, decorrelators and HOA decoder.
namespace AdmBw64Player.Ear;

/// <summary>
/// Filters blocks of several inputs with FIR filters and sums the results into outputs, as told by a list of routes
/// (input, output, filter). The filters are applied in the frequency domain, cut in pieces of one block
/// (uniformly partitioned convolution), so the result is the plain convolution, without added delay.
/// Because the history kept is that of the inputs, new filters apply to sound already played: changing the routes
/// with a crossfade gives, for one block, a linear fade from the old filters' output to the new filters' output.
/// </summary>
public sealed class FirFilterMatrix {
    sealed class Route(int size) {
        public int Input, Output, Partitions;
        // Spectra of the pieces of the filter, one after the other
        public readonly float[] Re = new float[size], Im = new float[size];
    }

    readonly int inputs, outputs, blockSize, maxFilterLength, partitions, bins, windowBlocks;
    readonly RealFft fft;
    // Per input: its last samples, as many as the FFT takes
    readonly float[][] windows;
    // Per input: spectra of the window at each of the last blocks, in a ring that starts at head
    readonly float[][] historyRe, historyIm;
    readonly bool[][] historyActive;
    // Per input: blocks since it last made a sound, to know when its window holds only silence
    readonly int[] quietBlocks;
    readonly float[] sumRe, sumIm, time, previous;
    readonly Stack<Route> spare = new();
    List<Route> routes = [], oldRoutes = [];
    bool fading;
    int head;

    /// <param name="inputs">Number of input channels.</param>
    /// <param name="outputs">Number of output channels.</param>
    /// <param name="blockSize">Samples per call to <see cref="Process"/>.</param>
    /// <param name="maxFilterLength">Length of the longest filter that will be routed.</param>
    public FirFilterMatrix(int inputs, int outputs, int blockSize, int maxFilterLength) {
        ArgumentOutOfRangeException.ThrowIfNegative(inputs);
        ArgumentOutOfRangeException.ThrowIfNegative(outputs);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(blockSize);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxFilterLength);
        this.inputs = inputs;
        this.outputs = outputs;
        this.blockSize = blockSize;
        this.maxFilterLength = maxFilterLength;
        partitions = (maxFilterLength + blockSize - 1) / blockSize;

        // A block of output needs a block of input and the block before it, as filter pieces are a block long
        int size = 8;
        while (size < 2 * blockSize) {
            size *= 2;
        }
        fft = new RealFft(size);
        bins = fft.Bins;
        windowBlocks = (size + blockSize - 1) / blockSize;

        windows = new float[inputs][];
        historyRe = new float[inputs][];
        historyIm = new float[inputs][];
        historyActive = new bool[inputs][];
        quietBlocks = new int[inputs];
        for (int i = 0; i < inputs; i++) {
            windows[i] = new float[size];
            historyRe[i] = new float[partitions * bins];
            historyIm[i] = new float[partitions * bins];
            historyActive[i] = new bool[partitions];
            quietBlocks[i] = windowBlocks;
        }
        sumRe = new float[bins];
        sumIm = new float[bins];
        time = new float[size];
        previous = new float[blockSize];
    }

    /// <summary>
    /// Replace the routes. Each route adds one input, filtered, to one output; several routes may share inputs and outputs.
    /// </summary>
    /// <param name="crossfade">Fade from the previous routes to these over the next block instead of switching at once.</param>
    public void SetRoutes(IReadOnlyList<(int Input, int Output, float[] Filter)> routes, bool crossfade) {
        for (int i = 0; i < routes.Count; i++) {
            (int input, int output, float[] filter) = routes[i];
            if (input < 0 || input >= inputs || output < 0 || output >= outputs) {
                throw new ArgumentOutOfRangeException(nameof(routes), $"Route {i} uses a channel that does not exist.");
            }
            if (filter.Length > maxFilterLength) {
                throw new ArgumentException($"The filter of route {i} is longer than {maxFilterLength} samples.", nameof(routes));
            }
        }

        // A fade that was asked for but never rendered is dropped
        Recycle(oldRoutes);
        fading = crossfade;
        if (crossfade) {
            (oldRoutes, this.routes) = (this.routes, oldRoutes);
        } else {
            Recycle(this.routes);
        }

        for (int i = 0; i < routes.Count; i++) {
            (int input, int output, float[] filter) = routes[i];
            Route route = spare.Count > 0 ? spare.Pop() : new Route(partitions * bins);
            route.Input = input;
            route.Output = output;
            route.Partitions = (filter.Length + blockSize - 1) / blockSize;
            for (int p = 0; p < route.Partitions; p++) {
                int start = p * blockSize, length = Math.Min(blockSize, filter.Length - start);
                filter.AsSpan(start, length).CopyTo(time);
                Array.Clear(time, length, time.Length - length);
                fft.Forward(time, route.Re.AsSpan(p * bins, bins), route.Im.AsSpan(p * bins, bins));
            }
            this.routes.Add(route);
        }
    }

    /// <summary>
    /// Filter one block.
    /// </summary>
    /// <param name="input">One block per input. A null or missing entry is silence; silent inputs cost almost nothing.</param>
    /// <param name="output">One block per output, overwritten.</param>
    public void Process(ReadOnlySpan<float[]?> input, float[][] output) {
        head = (head + partitions - 1) % partitions;
        for (int i = 0; i < inputs; i++) {
            float[]? block = i < input.Length ? input[i] : null;
            bool sound = block != null && block.AsSpan(0, blockSize).IndexOfAnyExcept(0f) >= 0;
            historyActive[i][head] = sound || quietBlocks[i] + 1 < windowBlocks;
            if (!sound && quietBlocks[i] >= windowBlocks) {
                continue;
            }

            float[] window = windows[i];
            Array.Copy(window, blockSize, window, 0, window.Length - blockSize);
            if (sound) {
                block.AsSpan(0, blockSize).CopyTo(window.AsSpan(window.Length - blockSize));
                quietBlocks[i] = 0;
            } else {
                Array.Clear(window, window.Length - blockSize, blockSize);
                quietBlocks[i]++;
            }
            if (historyActive[i][head]) {
                fft.Forward(window, historyRe[i].AsSpan(head * bins, bins), historyIm[i].AsSpan(head * bins, bins));
            }
        }

        for (int o = 0; o < outputs; o++) {
            Span<float> block = output[o].AsSpan(0, blockSize);
            if (fading) {
                Render(oldRoutes, o, previous);
            }
            Render(routes, o, block);
            if (fading) {
                // Same ramp as the gains: the new filters are fully in on the last sample
                float step = 1f / blockSize;
                for (int n = 0; n < blockSize; n++) {
                    block[n] = previous[n] + (block[n] - previous[n]) * ((n + 1) * step);
                }
            }
        }
        if (fading) {
            Recycle(oldRoutes);
            fading = false;
        }
    }

    /// <summary>
    /// Forget the inputs received so far. The routes stay.
    /// </summary>
    public void Reset() {
        for (int i = 0; i < inputs; i++) {
            Array.Clear(windows[i]);
            Array.Clear(historyActive[i]);
            quietBlocks[i] = windowBlocks;
        }
        Recycle(oldRoutes);
        fading = false;
    }

    void Recycle(List<Route> list) {
        foreach (Route route in list) {
            spare.Push(route);
        }
        list.Clear();
    }

    /// <summary>
    /// The block one set of routes gives on one output: each piece of each filter applied to the input as it was
    /// that many blocks ago, summed as spectra, then transformed back once.
    /// </summary>
    void Render(List<Route> list, int output, Span<float> block) {
        bool any = false;
        foreach (Route route in list) {
            if (route.Output != output) {
                continue;
            }
            for (int p = 0; p < route.Partitions; p++) {
                int slot = (head + p) % partitions;
                if (!historyActive[route.Input][slot]) {
                    continue;
                }
                if (!any) {
                    Array.Clear(sumRe);
                    Array.Clear(sumIm);
                    any = true;
                }
                RealFft.MultiplyAdd(historyRe[route.Input].AsSpan(slot * bins, bins), historyIm[route.Input].AsSpan(slot * bins, bins),
                    route.Re.AsSpan(p * bins, bins), route.Im.AsSpan(p * bins, bins), sumRe, sumIm);
            }
        }
        if (any) {
            // The start of the transform is wrapped around; its last block is the valid output
            fft.Inverse(sumRe, sumIm, time);
            time.AsSpan(time.Length - blockSize).CopyTo(block);
        } else {
            block.Clear();
        }
    }
}
