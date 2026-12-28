using System.Collections.Immutable;
using System.Globalization;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;

namespace AdmBw64Player;

/// <summary>
/// Scrolling waveforms of a set of channels, one lane per channel, with the audio being heard at the right edge.
/// When <see cref="CanSolo"/> is set, clicking a lane selects that channel alone, clicking a selected lane
/// selects none, and Shift-clicking adds a lane to the selection or takes it out.
/// Clicking with Control or Command held mutes a lane, or stops muting it.
/// </summary>
public sealed class WaveformView : Control {
    public static readonly StyledProperty<PeakHistory?> PeaksProperty = AvaloniaProperty.Register<WaveformView, PeakHistory?>(nameof(Peaks));

    public static readonly StyledProperty<IReadOnlyList<string>?> LabelsProperty =
        AvaloniaProperty.Register<WaveformView, IReadOnlyList<string>?>(nameof(Labels));

    public static readonly StyledProperty<int> MinimumChannelsProperty = AvaloniaProperty.Register<WaveformView, int>(nameof(MinimumChannels));

    public static readonly StyledProperty<bool> CanSoloProperty = AvaloniaProperty.Register<WaveformView, bool>(nameof(CanSolo));

    public static readonly StyledProperty<ImmutableSortedSet<int>> SoloProperty =
        AvaloniaProperty.Register<WaveformView, ImmutableSortedSet<int>>(nameof(Solo), [], defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<ImmutableSortedSet<int>> MutedProperty =
        AvaloniaProperty.Register<WaveformView, ImmutableSortedSet<int>>(nameof(Muted), [], defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<int> SampleRateProperty = AvaloniaProperty.Register<WaveformView, int>(nameof(SampleRate));

    public static readonly StyledProperty<double> PlayheadProperty = AvaloniaProperty.Register<WaveformView, double>(nameof(Playhead));

    /// <summary>
    /// The recorded audio to draw.
    /// </summary>
    public PeakHistory? Peaks {
        get => GetValue(PeaksProperty);
        set => SetValue(PeaksProperty, value);
    }

    /// <summary>
    /// Name of each channel, in channel order.
    /// </summary>
    public IReadOnlyList<string>? Labels {
        get => GetValue(LabelsProperty);
        set => SetValue(LabelsProperty, value);
    }

    /// <summary>
    /// Lanes to make room for even while fewer channels are shown, so the view keeps its size
    /// when what it shows switches between sources with different channel counts.
    /// </summary>
    public int MinimumChannels {
        get => GetValue(MinimumChannelsProperty);
        set => SetValue(MinimumChannelsProperty, value);
    }

    /// <summary>
    /// Lanes can be clicked to change <see cref="Solo"/>.
    /// </summary>
    public bool CanSolo {
        get => GetValue(CanSoloProperty);
        set => SetValue(CanSoloProperty, value);
    }

    /// <summary>
    /// The only channels being played, drawn at full strength while the others are dimmed. Empty when all play.
    /// </summary>
    public ImmutableSortedSet<int> Solo {
        get => GetValue(SoloProperty);
        set => SetValue(SoloProperty, value);
    }

    /// <summary>
    /// Channels that are silenced whatever <see cref="Solo"/> holds, drawn dimmed.
    /// </summary>
    public ImmutableSortedSet<int> Muted {
        get => GetValue(MutedProperty);
        set => SetValue(MutedProperty, value);
    }

    public int SampleRate {
        get => GetValue(SampleRateProperty);
        set => SetValue(SampleRateProperty, value);
    }

    /// <summary>
    /// Position being heard, in seconds.
    /// </summary>
    public double Playhead {
        get => GetValue(PlayheadProperty);
        set => SetValue(PlayheadProperty, value);
    }

    float[] lows = [], highs = [];
    double[] tops = [], bottoms = [];

    static WaveformView() {
        AffectsRender<WaveformView>(PeaksProperty, LabelsProperty, SampleRateProperty, PlayheadProperty, SoloProperty, MutedProperty);
        AffectsMeasure<WaveformView>(PeaksProperty, MinimumChannelsProperty);
    }

    protected override Size MeasureOverride(Size availableSize) {
        int channels = Math.Max(Math.Max(Peaks?.Channels ?? 0, MinimumChannels), 2);
        double width = double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width;
        return new Size(width, Math.Min(channels * laneHeight, maxHeight));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e) {
        base.OnPointerPressed(e);
        PeakHistory? peaks = Peaks;
        if (!CanSolo || peaks == null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) {
            return;
        }
        int lane = (int)(e.GetPosition(this).Y / LaneHeight(peaks.Channels));
        if (lane >= 0 && lane < peaks.Channels) {
            ImmutableSortedSet<int> solo = Solo, muted = Muted;
            bool soloed = solo.Contains(lane) && !muted.Contains(lane);
            if ((e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0) {
                Muted = muted.Contains(lane) ? muted.Remove(lane) : muted.Add(lane);
            } else {
                // Asking to hear a muted channel ends its muting
                Muted = muted.Remove(lane);
                if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) {
                    Solo = soloed ? solo.Remove(lane) : solo.Add(lane);
                } else {
                    Solo = soloed ? [] : [lane];
                }
            }
            e.Handled = true;
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
        base.OnPropertyChanged(change);
        if (change.Property == CanSoloProperty) {
            Cursor = CanSolo ? new Cursor(StandardCursorType.Hand) : null;
        }
    }

    double LaneHeight(int channels) => Bounds.Height / Math.Max(channels, MinimumChannels);

    public override void Render(DrawingContext context) {
        // Without anything drawn there, the gaps between waveforms would not receive clicks
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));

        PeakHistory? peaks = Peaks;
        int columns = (int)(Bounds.Width - labelWidth);
        if (peaks == null || SampleRate == 0 || columns <= 0) {
            return;
        }

        // The last column ends at the playhead. Columns are aligned to whole groups of buckets,
        // so a bucket never moves from one column to its neighbour between two frames.
        long playheadBucket = (long)(Playhead * SampleRate / PeakHistory.BucketSize);
        long first = (playheadBucket / bucketsPerColumn - columns + 1) * bucketsPerColumn;
        int channels = peaks.Channels, buckets = columns * bucketsPerColumn;
        if (lows.Length != buckets * channels) {
            lows = new float[buckets * channels];
            highs = new float[buckets * channels];
        }
        if (tops.Length != columns) {
            tops = new double[columns];
            bottoms = new double[columns];
        }
        peaks.Read(first, lows, highs);

        IBrush brush = TextElement.GetForeground(this) ?? Brushes.Gray;
        double lane = LaneHeight(channels);
        ImmutableSortedSet<int> solo = Solo, muted = Muted;
        IReadOnlyList<string>? labels = Labels;
        int labelEvery = (int)Math.Ceiling(labelHeight / lane);

        for (int channel = 0; channel < channels; channel++) {
            double middle = (channel + .5) * lane, scale = Math.Max(lane / 2 - 1, .5);
            StreamGeometry shape = new();
            using (StreamGeometryContext outline = shape.Open()) {
                int runStart = -1;
                for (int column = 0; column <= columns; column++) {
                    bool recorded = column < columns && Envelope(column, channel, channels, middle, scale);
                    if (recorded && runStart < 0) {
                        runStart = column;
                    } else if (!recorded && runStart >= 0) {
                        // Close the stretch that just ended: along its top, then back along its bottom
                        outline.BeginFigure(new Point(labelWidth + runStart, tops[runStart]), true);
                        for (int i = runStart; i < column; i++) {
                            outline.LineTo(new Point(labelWidth + i + 1, tops[i]));
                        }
                        for (int i = column - 1; i >= runStart; i--) {
                            outline.LineTo(new Point(labelWidth + i + 1, bottoms[i]));
                        }
                        outline.LineTo(new Point(labelWidth + runStart, bottoms[runStart]));
                        outline.EndFigure(true);
                        runStart = -1;
                    }
                }
            }
            // Channels that are not played stay visible, only fainter
            bool plays = !muted.Contains(channel) && (solo.IsEmpty || solo.Contains(channel));
            using (context.PushOpacity(plays ? 1 : mutedOpacity)) {
                context.DrawGeometry(brush, null, shape);

                if (labels != null && channel < labels.Count && (channel % labelEvery == 0 || solo.Contains(channel) || muted.Contains(channel))) {
                    FormattedText text = new(labels[channel], CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                        Typeface.Default, labelSize, brush);
                    context.DrawText(text, new Point(0, middle - text.Height / 2));
                }
            }
        }
    }

    /// <summary>
    /// Work out the vertical extent of one column of one channel into <see cref="tops"/> and <see cref="bottoms"/>.
    /// </summary>
    /// <returns>False when nothing was played at that position, which leaves a gap.</returns>
    bool Envelope(int column, int channel, int channels, double middle, double scale) {
        float low = float.PositiveInfinity, high = float.NegativeInfinity;
        for (int bucket = column * bucketsPerColumn; bucket < (column + 1) * bucketsPerColumn; bucket++) {
            float bucketLow = lows[bucket * channels + channel], bucketHigh = highs[bucket * channels + channel];
            if (!float.IsNaN(bucketLow)) {
                low = Math.Min(low, bucketLow);
                high = Math.Max(high, bucketHigh);
            }
        }
        if (low > high) {
            return false;
        }

        // Silence still gets a hairline, so a playing but quiet channel differs from one with no data
        tops[column] = middle - Math.Clamp(high, -1, 1) * scale - .5;
        bottoms[column] = middle - Math.Clamp(low, -1, 1) * scale + .5;
        return true;
    }

    /// <summary>
    /// One column covers this many buckets: about 10 ms per pixel at 48 kHz.
    /// </summary>
    const int bucketsPerColumn = 2;

    const double laneHeight = 16, maxHeight = 224, labelWidth = 34, labelSize = 10, labelHeight = 11, mutedOpacity = .3;
}
