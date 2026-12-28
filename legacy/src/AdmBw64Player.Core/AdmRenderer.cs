using System.Collections.Immutable;

using AdmBw64Player.Apap;
using AdmBw64Player.Dodo;
using AdmBw64Player.Ear;
using Cavern.Format;
using Cavern.Format.Common;

namespace AdmBw64Player;

/// <summary>
/// Which renderer makes the binaural render. Loudspeakers are always rendered like the EBU ADM Renderer.
/// </summary>
public enum RenderMode {
    /// <summary>
    /// The BEAR, as in the EAR Production Suite: virtual loudspeakers through measured room responses.
    /// </summary>
    Bear,

    /// <summary>
    /// An approximation of Dodo's headphone render: per-band gains for each sound's direction, a synthetic room
    /// whose amount follows each sound's near, mid or far setting, and the LFE kept.
    /// </summary>
    Dodo,

    /// <summary>
    /// An approximation of the render of Apap's spatial mixer: measured head filters for each sound's direction,
    /// the bed from virtual loudspeakers, a measured room, and the LFE kept.
    /// </summary>
    Apap
}

/// <summary>
/// Renders any sample range of an ADM BW64 file to the active <see cref="OutputLayout"/>, the way the
/// EAR Production Suite does: loudspeakers with the EBU ADM Renderer, headphones with the BEAR.
/// Or plays the mix the file was made from in its place for comparison.
/// </summary>
public sealed class AdmRenderer : IDisposable {
    /// <summary>
    /// Samples rendered at a time. Metadata is applied once per block, with ramps in between.
    /// </summary>
    const int blockSize = 1024;

    public int SampleRate => reader.SampleRate;

    public int SourceChannels => reader.ChannelCount;

    /// <summary>
    /// Length of the content in samples per channel.
    /// </summary>
    public long Length => reader.Length;

    /// <summary>
    /// The file carries objects, as opposed to plain channels.
    /// </summary>
    public bool HasObjects { get; }

    /// <summary>
    /// The layout actually rendered. Differs from the requested one when binaural was requested
    /// but cannot be rendered, which <see cref="Notice"/> then explains.
    /// </summary>
    public OutputLayout Layout { get; private set; }

    /// <summary>
    /// Why <see cref="Layout"/> or <see cref="Mode"/> is not what was asked for, if it is not.
    /// </summary>
    public string? Notice { get; private set; }

    /// <summary>
    /// The renderer used for binaural. Changing it takes effect on the frames requested from then on.
    /// </summary>
    public RenderMode Mode {
        get => mode;
        set {
            lock (locker) {
                mode = value;
                Apply(requested);
            }
        }
    }
    RenderMode mode;

    /// <summary>
    /// The layout last asked for, which <see cref="Layout"/> may have had to replace.
    /// </summary>
    OutputLayout requested;

    /// <summary>
    /// Where the listener's head is turned, which the binaural render follows.
    /// </summary>
    public HeadPose HeadPose {
        get => headPose;
        set {
            lock (locker) {
                headPose = value;
                if (renderer is BearRenderer bear) {
                    bear.Pose = value;
                } else if (renderer is DodoRenderer dodo) {
                    dodo.Pose = value;
                } else if (renderer is ApapRenderer apap) {
                    apap.Pose = value;
                }
            }
        }
    }
    HeadPose headPose = new(default, 1, 0, 0, 0);

    /// <summary>
    /// When set, this track is played on the front left and right channels of the layout instead of the render.
    /// The layout stays the same, so switching back and forth never interrupts playback.
    /// </summary>
    public OriginalTrack? Original {
        get => original;
        set => original = value;
    }
    volatile OriginalTrack? original;

    /// <summary>
    /// When not empty, only these channels of the source are played: channels of the file,
    /// or the left (0) and right (1) channels of <see cref="Original"/> while it plays.
    /// </summary>
    public ImmutableSortedSet<int> Solo {
        get => solo;
        set {
            lock (locker) {
                solo = value;
                DiscardRenderedAhead();
            }
        }
    }
    ImmutableSortedSet<int> solo = [];

    /// <summary>
    /// Channels of the source that are not played, whether or not they are part of <see cref="Solo"/>.
    /// Numbered like <see cref="Solo"/>.
    /// </summary>
    public ImmutableSortedSet<int> Muted {
        get => muted;
        set {
            lock (locker) {
                muted = value;
                DiscardRenderedAhead();
            }
        }
    }
    ImmutableSortedSet<int> muted = [];

    /// <summary>
    /// Waveform of what feeds the output: the file's channels, or the two channels of <see cref="Original"/>.
    /// </summary>
    public PeakHistory SourcePeaks => original != null ? originalPeaks : filePeaks;

    /// <summary>
    /// Waveform of what was handed out, in the channels of <see cref="Layout"/>. Replaced when the layout changes.
    /// </summary>
    public PeakHistory OutputPeaks { get; private set; }

    readonly PeakHistory filePeaks, originalPeaks = new(OriginalTrack.Channels);

    readonly AudioReader reader;
    readonly AdmScene scene;
    readonly BearData? bearData;
    readonly DodoData? dodoData;
    readonly ApapData? apapData;
    readonly string path;
    readonly object locker = new();

    /// <summary>
    /// The renderer for <see cref="Layout"/>, and for each channel handed out, the renderer's channel that feeds it (-1 for silence).
    /// </summary>
    IBlockRenderer renderer;
    int[] routing;

    /// <summary>
    /// One block of the file as read, the same split by channel, the channels given to the renderer (null when not played),
    /// and what the renderer made of them.
    /// </summary>
    readonly float[] interleaved;
    readonly float[][] channels;
    readonly float[]?[] played;
    float[][] rendered;

    /// <summary>
    /// Rendered frames not handed out yet, interleaved in <see cref="Layout"/>.
    /// </summary>
    float[] pending = [];
    int pendingStart, pendingFrames;

    /// <summary>
    /// Sample the next handed out frame belongs to, and sample of the file the renderer is given next.
    /// The renderer is ahead by its own delay, so what it puts out lines up with the file.
    /// </summary>
    long position, readPosition;

    /// <summary>
    /// Frames to drop from the renderer's output, the rest of its delay after starting from a new position.
    /// </summary>
    int discard;

    /// <summary>
    /// The renderer has to start over from <see cref="position"/>: after a seek, or a change it has not rendered with.
    /// </summary>
    bool restart = true;

    /// <param name="bearData">Impulse responses for the binaural render; without them it is replaced by stereo.</param>
    /// <param name="dodoData">Tables for <see cref="RenderMode.Dodo"/>; without them that mode is replaced by the BEAR.</param>
    /// <param name="apapData">Filters for <see cref="RenderMode.Apap"/>; without them that mode is replaced by the BEAR.</param>
    public AdmRenderer(string path, OutputLayout layout, BearData? bearData = null, DodoData? dodoData = null, ApapData? apapData = null) {
        this.bearData = bearData;
        this.dodoData = dodoData;
        this.apapData = apapData;
        this.path = path;
        scene = AdmReader.Read(path);
        reader = new RIFFWaveReader(path);
        try {
            reader.ReadHeader();
        } catch (SyncException e) {
            reader.Dispose();
            throw new NotSupportedException("Only RIFF WAVE and BW64 files can be played.", e);
        } catch {
            reader.Dispose();
            throw;
        }

        HasObjects = scene.Items.Any(item => item is ObjectsItem);
        filePeaks = new PeakHistory(SourceChannels);
        interleaved = new float[blockSize * SourceChannels];
        channels = [.. Enumerable.Range(0, SourceChannels).Select(_ => new float[blockSize])];
        played = new float[]?[SourceChannels];
        Apply(layout);
    }

    /// <summary>
    /// Switch the output layout. Frames requested from now on are rendered to it.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.MemberNotNull(nameof(renderer), nameof(routing), nameof(rendered), nameof(OutputPeaks))]
    public void Apply(OutputLayout layout) {
        lock (locker) {
            requested = layout;
            Notice = null;
            bool dodo = layout.Binaural && mode == RenderMode.Dodo;
            if (dodo && dodoData == null) {
                Notice = "The Dodo render mode needs its filters in local/filters. Using the BEAR.";
                dodo = false;
            } else if (dodo && dodoData!.SampleRate != SampleRate) {
                Notice = $"The Dodo render mode needs a {dodoData.SampleRate} Hz file. Using the BEAR.";
                dodo = false;
            }

            bool apap = layout.Binaural && mode == RenderMode.Apap;
            if (apap && apapData == null) {
                Notice = "The Apap render mode needs its filters in local/filters. Using the BEAR.";
                apap = false;
            } else if (apap && apapData!.SampleRate != SampleRate) {
                Notice = $"The Apap render mode needs a {apapData.SampleRate} Hz file. Using the BEAR.";
                apap = false;
            }

            if (dodo || apap) {
                // Its own data is enough: the BEAR's is not needed
            } else if (layout.Binaural && bearData == null) {
                Notice = "Binaural needs the BEAR data file (scripts/fetch-bear-data.sh). Playing in stereo.";
                layout = OutputLayout.Stereo;
            } else if (layout.Binaural && bearData!.SampleRate != SampleRate) {
                Notice = $"Binaural needs a {bearData.SampleRate} Hz file. Playing in stereo.";
                layout = OutputLayout.Stereo;
            }

            if (dodo) {
                renderer = new DodoRenderer(dodoData!, scene.Items, DodoMetadata.ReadRenderModes(path, scene), blockSize, SampleRate) {
                    Pose = headPose
                };
                routing = [0, 1];
            } else if (apap) {
                renderer = new ApapRenderer(apapData!, scene.Items, blockSize, SampleRate) {
                    Pose = headPose
                };
                routing = [0, 1];
            } else if (layout.Binaural) {
                renderer = new BearRenderer(bearData!, scene.Items, blockSize, SampleRate) {
                    Pose = headPose
                };
                routing = [0, 1];
            } else {
                (EarLayout earLayout, routing) = layout.ToEar();
                renderer = new LoudspeakerRenderer(earLayout, scene.Items, blockSize, SampleRate);
            }
            rendered = [.. Enumerable.Range(0, renderer.OutputChannels).Select(_ => new float[blockSize])];

            if (Layout != layout || OutputPeaks == null) {
                OutputPeaks = new PeakHistory(layout.ChannelCount);
            }
            Layout = layout;
            DiscardRenderedAhead();
        }
    }

    /// <summary>
    /// A source channel is played when it is not muted and, if any channel is soloed, is one of those.
    /// </summary>
    bool Plays(int channel) => !muted.Contains(channel) && (solo.IsEmpty || solo.Contains(channel));

    /// <summary>
    /// Forget what was rendered beyond the frames already handed out, after a change it does not reflect.
    /// </summary>
    void DiscardRenderedAhead() {
        pendingFrames = 0;
        restart = true;
    }

    /// <summary>
    /// Render <paramref name="frames"/> frames starting at the sample <paramref name="start"/>.
    /// Anything outside the content is silence.
    /// </summary>
    /// <returns>The layout of the frames written to <paramref name="target"/>, interleaved from index 0.</returns>
    public OutputLayout Render(long start, int frames, ref float[] target) {
        lock (locker) {
            int outputs = Layout.ChannelCount;
            if (target.Length < frames * outputs) {
                target = new float[frames * outputs];
            }
            Array.Clear(target, 0, frames * outputs);

            int skipped = (int)Math.Clamp(-start, 0, frames);
            int available = (int)Math.Clamp(Length - start, 0, frames);
            if (original is OriginalTrack track) {
                PlayOriginal(track, start, frames, target);
            } else if (available > skipped) {
                if (start + skipped != position) {
                    position = start + skipped;
                    DiscardRenderedAhead();
                }

                int written = skipped;
                while (written < available) {
                    if (pendingFrames == 0) {
                        RenderBlock(outputs);
                    }
                    int take = Math.Min(available - written, pendingFrames);
                    Array.Copy(pending, pendingStart * outputs, target, written * outputs, take * outputs);
                    pendingStart += take;
                    pendingFrames -= take;
                    written += take;
                }
                position = start + available;
            }
            OutputPeaks.Add(start, target.AsSpan(0, frames * outputs));
            return Layout;
        }
    }

    public void Dispose() {
        lock (locker) {
            reader.Dispose();
        }
    }

    /// <summary>
    /// Put the original's left and right on the layout's front pair, leaving every other channel silent.
    /// </summary>
    void PlayOriginal(OriginalTrack track, long start, int frames, float[] target) {
        ReadOnlySpan<float> stereo = track.Slice(start, frames, out int offset);
        originalPeaks.Add(start + offset, stereo);

        List<Speaker> speakers = [.. Layout.Speakers];
        int outputs = speakers.Count;
        for (int side = 0; side < OriginalTrack.Channels; side++) {
            int channel = speakers.IndexOf(side == 0 ? Speaker.FrontLeft : Speaker.FrontRight);
            if (channel < 0 || !Plays(side)) {
                continue; // A layout without a front pair has nowhere to play it
            }
            for (int frame = 0; frame < stereo.Length / OriginalTrack.Channels; frame++) {
                target[(offset + frame) * outputs + channel] = stereo[frame * OriginalTrack.Channels + side];
            }
        }
    }

    /// <summary>
    /// Render the next frames of the file into <see cref="pending"/>.
    /// </summary>
    void RenderBlock(int outputs) {
        if (restart) {
            renderer.Reset();
            readPosition = position;
            if (readPosition < Length) {
                reader.Seek(readPosition);
            }
            discard = renderer.Latency;
            restart = false;
        }

        // The first blocks after a start may be all delay, with nothing to hand out yet
        do {
            int frames = (int)Math.Clamp(Length - readPosition, 0, blockSize);
            if (frames != 0) {
                reader.ReadBlock(interleaved, 0, (long)frames * SourceChannels);
            }
            for (int channel = 0; channel < channels.Length; channel++) {
                float[] samples = channels[channel];
                for (int frame = 0; frame < frames; frame++) {
                    samples[frame] = interleaved[frame * channels.Length + channel];
                }
                Array.Clear(samples, frames, blockSize - frames); // Past the end, only the renderer's tail is left to play
                played[channel] = Plays(channel) ? samples : null;
            }
            if (frames != 0) {
                filePeaks.Add(readPosition, channels, frames);
            }

            renderer.Process(played, readPosition, rendered);
            readPosition += blockSize;
            pendingStart = Math.Min(discard, blockSize);
            pendingFrames = blockSize - pendingStart;
            discard -= pendingStart;
        } while (pendingFrames == 0);

        if (pending.Length != blockSize * outputs) {
            pending = new float[blockSize * outputs];
        }
        for (int output = 0; output < outputs; output++) {
            float[]? source = routing[output] < 0 ? null : rendered[routing[output]];
            for (int frame = pendingStart; frame < blockSize; frame++) {
                pending[frame * outputs + output] = source == null ? 0 : source[frame];
            }
        }
    }
}
