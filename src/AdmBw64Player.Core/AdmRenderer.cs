using System.Collections.Immutable;

using Cavern;
using Cavern.Channels;
using Cavern.Filters;
using Cavern.Format;
using Cavern.Format.Common;
using Cavern.Format.Decoders;
using Cavern.Format.Renderers;
using Cavern.Utilities;
using Cavern.Virtualizer;

namespace AdmBw64Player;

/// <summary>
/// Renders any sample range of an ADM BW64 file to the active <see cref="OutputLayout"/> with Cavern,
/// or plays the mix it was made from in its place for comparison.
/// Cavern keeps the output layout in static state, so only one renderer may be alive at a time.
/// </summary>
public sealed class AdmRenderer : IDisposable {
    /// <summary>
    /// Object positions are updated once per this many samples.
    /// </summary>
    const int updateRate = 256;

    /// <summary>
    /// Updates rendered per block, so the headphone virtualizer convolves a reasonably long buffer.
    /// </summary>
    const int updatesPerBlock = 4;

    public int SampleRate => reader.SampleRate;

    public int SourceChannels => reader.ChannelCount;

    /// <summary>
    /// Length of the content in samples per channel.
    /// </summary>
    public long Length => reader.Length;

    /// <summary>
    /// The file carries object metadata, as opposed to plain channels.
    /// </summary>
    public bool HasObjects => renderer.HasObjects;

    /// <summary>
    /// The layout actually rendered. Differs from the requested one when binaural was requested for a file
    /// whose sample rate the virtualizer's filters do not cover.
    /// </summary>
    public OutputLayout Layout { get; private set; }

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
    /// When not empty, only these channels of the source are played: channels of the file, muting every other one
    /// with Cavern's own switch for that, or the left (0) and right (1) channels of <see cref="Original"/>
    /// while it plays.
    /// </summary>
    public ImmutableSortedSet<int> Solo {
        get => solo;
        set {
            lock (locker) {
                solo = value;
                ApplyAudibility();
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
                ApplyAudibility();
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
    readonly Renderer renderer;
    readonly Listener listener;
    readonly object locker = new();

    /// <summary>
    /// Headphone virtualization and its limiter, applied to whole rendered blocks the way Cavernize does it.
    /// Null when rendering to loudspeakers.
    /// </summary>
    /// <remarks><see cref="Listener.HeadphoneVirtualizer"/> is not used: with it, rendering several updates
    /// at once overruns the listener's buffer on the first block.</remarks>
    VirtualizerFilter? virtualizer;
    Normalizer? virtualizerLimiter;

    /// <summary>
    /// Rendered frames not handed out yet, interleaved in <see cref="Layout"/>.
    /// </summary>
    float[] pending = [];
    int pendingStart, pendingFrames;

    /// <summary>
    /// Sample the next handed out frame belongs to.
    /// </summary>
    long position;

    public AdmRenderer(string path, OutputLayout layout) {
        reader = new TappedReader(path, this);
        try {
            renderer = reader.GetRenderer();
        } catch (SyncException e) {
            reader.Dispose();
            throw new NotSupportedException("Only RIFF WAVE and BW64 files can be played.", e);
        } catch {
            reader.Dispose();
            throw;
        }
        filePeaks = new PeakHistory(reader.ChannelCount);
        OutputPeaks = new PeakHistory(layout.ChannelCount);

        listener = new Listener(false) {
            SampleRate = reader.SampleRate,
            UpdateRate = updateRate,
            AudioQuality = QualityModes.Perfect,
            LFESeparation = true,
            LimiterOnly = true
        };
        listener.AttachSources(renderer.Objects);
        Apply(layout);
    }

    /// <summary>
    /// Switch the output layout. Frames requested from now on are rendered to it.
    /// </summary>
    public void Apply(OutputLayout layout) {
        lock (locker) {
            if (layout.Binaural && SampleRate != VirtualizerFilter.FilterSampleRate) {
                layout = OutputLayout.Stereo;
            }

            int overheads = 0;
            Listener.HeadphoneVirtualizer = false;
            if (layout.Binaural) {
                virtualizer = new VirtualizerFilter();
                virtualizer.SetLayout(); // Replaces the listener's channels with the virtual speakers
                virtualizerLimiter = new Normalizer(true) {
                    decayFactor = 10f * updateRate / SampleRate
                };
            } else {
                virtualizer = null;
                virtualizerLimiter = null;
                ReferenceChannel[] references = layout.ToCavernChannels();
                Channel[] channels = new Channel[references.Length];
                for (int i = 0; i < channels.Length; i++) {
                    channels[i] = new Channel(ChannelPrototype.AlternativePositions[(int)references[i]],
                        references[i] == ReferenceChannel.ScreenLFE);
                }
                Listener.ReplaceChannels(channels);
                overheads = channels.GetOverheadChannelCount();
            }

            // Same headroom as Cavernize: objects folded into fewer than 4 overheads could clip
            listener.Volume = HasObjects && overheads < 4 ? .707f : 1;
            if (Layout != layout) {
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
    /// Make Cavern mute exactly the channels of the file that are not played.
    /// </summary>
    void ApplyAudibility() {
        for (int i = 0; i < renderer.Objects.Count; i++) {
            renderer.Objects[i].Mute = !Plays(i);
        }
        DiscardRenderedAhead();
    }

    /// <summary>
    /// Forget what was rendered beyond the frames already handed out, after a change it does not reflect.
    /// </summary>
    void DiscardRenderedAhead() {
        if (pendingFrames != 0) {
            pendingFrames = 0;
            reader.Seek(position);
        }
    }

    /// <summary>
    /// Render <paramref name="frames"/> frames starting at the sample <paramref name="start"/>.
    /// Anything outside the content is silence.
    /// </summary>
    /// <returns>The layout of the frames written to <paramref name="target"/>, interleaved from index 0.</returns>
    public OutputLayout Render(long start, int frames, ref float[] target) {
        lock (locker) {
            int channels = Layout.ChannelCount;
            if (target.Length < frames * channels) {
                target = new float[frames * channels];
            }
            Array.Clear(target, 0, frames * channels);

            int skipped = (int)Math.Clamp(-start, 0, frames);
            int available = (int)Math.Clamp(Length - start, 0, frames);
            if (original is OriginalTrack track) {
                PlayOriginal(track, start, frames, target);
            } else if (available > skipped) {
                if (start + skipped != position) {
                    position = start + skipped;
                    pendingFrames = 0;
                    reader.Seek(position);
                }

                int written = skipped;
                while (written < available) {
                    if (pendingFrames == 0) {
                        RenderBlock(channels);
                    }
                    int take = Math.Min(available - written, pendingFrames);
                    Array.Copy(pending, pendingStart * channels, target, written * channels, take * channels);
                    pendingStart += take;
                    pendingFrames -= take;
                    written += take;
                }
                position = start + available;
            }
            OutputPeaks.Add(start, target.AsSpan(0, frames * channels));
            return Layout;
        }
    }

    public void Dispose() {
        lock (locker) {
            listener.DetachAllSources();
            renderer.Dispose();
            reader.Dispose();
        }
    }

    /// <summary>
    /// Put the original's left and right on the layout's front pair, leaving every other channel silent.
    /// </summary>
    void PlayOriginal(OriginalTrack track, long start, int frames, float[] target) {
        ReadOnlySpan<float> stereo = track.Slice(start, frames, out int offset);
        originalPeaks.Add(start + offset, stereo);

        IReadOnlyList<Speaker> speakers = Layout.Speakers;
        int channels = speakers.Count;
        for (int side = 0; side < OriginalTrack.Channels; side++) {
            int channel = speakers.IndexOf(side == 0 ? Speaker.FrontLeft : Speaker.FrontRight);
            if (channel < 0 || !Plays(side)) {
                continue; // A layout without a front pair has nowhere to play it
            }
            for (int frame = 0; frame < stereo.Length / OriginalTrack.Channels; frame++) {
                target[(offset + frame) * channels + channel] = stereo[frame * OriginalTrack.Channels + side];
            }
        }
    }

    /// <summary>
    /// Render the next block of the file into <see cref="pending"/>.
    /// </summary>
    void RenderBlock(int channels) {
        float[] block = listener.Render(updatesPerBlock);
        int rendered = Listener.Channels.Length;
        virtualizer?.Process(block, SampleRate);
        virtualizerLimiter?.Process(block);
        pendingStart = 0;
        pendingFrames = block.Length / rendered;

        if (rendered == channels) {
            pending = block;
            return;
        }

        // The virtualizer takes a block for its own virtual speakers and leaves the two ears in the first two channels
        if (pending.Length != pendingFrames * channels || ReferenceEquals(pending, block)) {
            pending = new float[pendingFrames * channels];
        }
        for (int frame = 0; frame < pendingFrames; frame++) {
            Array.Copy(block, frame * rendered, pending, frame * channels, channels);
        }
    }

    /// <summary>
    /// A WAVE reader whose renderer reports the source samples it feeds to Cavern.
    /// </summary>
    sealed class TappedReader(string path, AdmRenderer owner) : RIFFWaveReader(path) {
        public override RIFFWaveRenderer CreateRenderer(RIFFWaveDecoder decoder) => new TappedRenderer(decoder, owner);
    }

    sealed class TappedRenderer(RIFFWaveDecoder decoder, AdmRenderer owner) : RIFFWaveRenderer(decoder) {
        public override void Update(int samples) {
            long start = stream.Position;
            base.Update(samples);
            owner.filePeaks.Add(start, objectSamples, samples);
        }
    }
}
