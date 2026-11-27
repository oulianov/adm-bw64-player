using System.Numerics;

using Cavern.Channels;

namespace AdmBw64Player;

/// <summary>
/// A loudspeaker position. The value is its FFmpeg channel mask bit, which mpv uses for channel maps
/// and which matches the WAVE channel mask for the first 18 positions.
/// </summary>
public enum Speaker {
    FrontLeft = 0,
    FrontRight = 1,
    FrontCenter = 2,
    Lfe = 3,
    BackLeft = 4,
    BackRight = 5,
    FrontLeftOfCenter = 6,
    FrontRightOfCenter = 7,
    BackCenter = 8,
    SideLeft = 9,
    SideRight = 10,
    TopCenter = 11,
    TopFrontLeft = 12,
    TopFrontCenter = 13,
    TopFrontRight = 14,
    TopBackLeft = 15,
    TopBackCenter = 16,
    TopBackRight = 17,
    WideLeft = 31,
    WideRight = 32,
    TopSideLeft = 36,
    TopSideRight = 37
}

/// <summary>
/// What Cavern renders to: a set of loudspeakers, or two headphone channels through the virtualizer.
/// Channels are always interleaved in ascending mask bit order, the order mpv derives from the mask.
/// </summary>
public readonly record struct OutputLayout(ulong ChannelMask, bool Binaural) {
    public static readonly OutputLayout BinauralHeadphones = new(Mask([Speaker.FrontLeft, Speaker.FrontRight]), true);

    public static readonly OutputLayout Stereo = Of(Speaker.FrontLeft, Speaker.FrontRight);

    public static readonly OutputLayout Surround51 = Of(Speaker.FrontLeft, Speaker.FrontRight, Speaker.FrontCenter, Speaker.Lfe,
        Speaker.BackLeft, Speaker.BackRight);

    public static readonly OutputLayout Surround71 = Of(Speaker.FrontLeft, Speaker.FrontRight, Speaker.FrontCenter, Speaker.Lfe,
        Speaker.BackLeft, Speaker.BackRight, Speaker.SideLeft, Speaker.SideRight);

    public static readonly OutputLayout Surround512 = Of(Speaker.FrontLeft, Speaker.FrontRight, Speaker.FrontCenter, Speaker.Lfe,
        Speaker.BackLeft, Speaker.BackRight, Speaker.TopFrontLeft, Speaker.TopFrontRight);

    public static readonly OutputLayout Surround514 = Of(Speaker.FrontLeft, Speaker.FrontRight, Speaker.FrontCenter, Speaker.Lfe,
        Speaker.BackLeft, Speaker.BackRight, Speaker.TopFrontLeft, Speaker.TopFrontRight, Speaker.TopBackLeft, Speaker.TopBackRight);

    public static readonly OutputLayout Surround714 = Of(Speaker.FrontLeft, Speaker.FrontRight, Speaker.FrontCenter, Speaker.Lfe,
        Speaker.BackLeft, Speaker.BackRight, Speaker.SideLeft, Speaker.SideRight,
        Speaker.TopFrontLeft, Speaker.TopFrontRight, Speaker.TopBackLeft, Speaker.TopBackRight);

    /// <summary>
    /// Layouts offered when the listener overrides the detected one.
    /// </summary>
    public static readonly IReadOnlyList<OutputLayout> Presets =
        [BinauralHeadphones, Stereo, Surround51, Surround71, Surround512, Surround514, Surround714];

    public int ChannelCount => BitOperations.PopCount(ChannelMask);

    /// <summary>
    /// The loudspeakers in stream channel order.
    /// </summary>
    public IReadOnlyList<Speaker> Speakers {
        get {
            List<Speaker> result = [];
            for (int bit = 0; bit < 64; bit++) {
                if ((ChannelMask & (1UL << bit)) != 0) {
                    result.Add((Speaker)bit);
                }
            }
            return result;
        }
    }

    /// <summary>
    /// "Binaural", "Stereo", or the main.LFE.height speaker counts such as "5.1.2".
    /// </summary>
    public string Name {
        get {
            if (Binaural) {
                return "Binaural";
            }
            int lfe = Has(Speaker.Lfe) ? 1 : 0;
            int height = Speakers.Count(IsHeight);
            int main = ChannelCount - lfe - height;
            if (main == 2 && lfe == 0 && height == 0) {
                return "Stereo";
            }
            return height == 0 ? $"{main}.{lfe}" : $"{main}.{lfe}.{height}";
        }
    }

    /// <summary>
    /// Short names of the stream channels in order, like "L", "R", "C", "LFE", "Ls", "Rs".
    /// </summary>
    public IReadOnlyList<string> ChannelLabels {
        get {
            // With both surround pairs present they need telling apart, a lone pair is just "the surrounds"
            bool twoSurroundPairs = Has(Speaker.BackLeft) && Has(Speaker.SideLeft);
            return [.. Speakers.Select(speaker => speaker switch {
                Speaker.FrontLeft => "L",
                Speaker.FrontRight => "R",
                Speaker.FrontCenter => "C",
                Speaker.Lfe => "LFE",
                Speaker.BackLeft => twoSurroundPairs ? "Lrs" : "Ls",
                Speaker.BackRight => twoSurroundPairs ? "Rrs" : "Rs",
                Speaker.FrontLeftOfCenter => "Lc",
                Speaker.FrontRightOfCenter => "Rc",
                Speaker.BackCenter => "Cs",
                Speaker.SideLeft => twoSurroundPairs ? "Lss" : "Ls",
                Speaker.SideRight => twoSurroundPairs ? "Rss" : "Rs",
                Speaker.TopCenter => "Tc",
                Speaker.TopFrontLeft => "Ltf",
                Speaker.TopFrontCenter => "Ctf",
                Speaker.TopFrontRight => "Rtf",
                Speaker.TopBackLeft => "Ltr",
                Speaker.TopBackCenter => "Ctr",
                Speaker.TopBackRight => "Rtr",
                Speaker.WideLeft => "Lw",
                Speaker.WideRight => "Rw",
                Speaker.TopSideLeft => "Lts",
                Speaker.TopSideRight => "Rts",
                _ => "?"
            })];
        }
    }

    public static OutputLayout Of(params Speaker[] speakers) => new(Mask(speakers), false);

    /// <summary>
    /// The layout made of these loudspeakers, or null when a position repeats, is unknown, or none are given.
    /// </summary>
    public static OutputLayout? FromSpeakers(IReadOnlyCollection<Speaker> speakers) {
        ulong mask = Mask(speakers);
        bool known = speakers.All(Enum.IsDefined);
        return known && speakers.Count != 0 && BitOperations.PopCount(mask) == speakers.Count ? new(mask, false) : null;
    }

    /// <summary>
    /// Where Cavern should place each stream channel. A lone surround or height pair goes to the sides,
    /// because that is where Cavern puts them in 5.1 and 5.1.2 regardless of how the device labels them.
    /// </summary>
    public ReferenceChannel[] ToCavernChannels() {
        bool twoSurroundPairs = Has(Speaker.BackLeft) && Has(Speaker.SideLeft);
        int heightPairs = (Has(Speaker.TopFrontLeft) ? 1 : 0) + (Has(Speaker.TopSideLeft) ? 1 : 0) + (Has(Speaker.TopBackLeft) ? 1 : 0);
        bool frontHeights = heightPairs > 1 || twoSurroundPairs;
        bool rearHeights = heightPairs > 1;

        return [.. Speakers.Select(speaker => speaker switch {
            Speaker.FrontLeft => ReferenceChannel.FrontLeft,
            Speaker.FrontRight => ReferenceChannel.FrontRight,
            Speaker.FrontCenter => ReferenceChannel.FrontCenter,
            Speaker.Lfe => ReferenceChannel.ScreenLFE,
            Speaker.BackLeft => twoSurroundPairs ? ReferenceChannel.RearLeft : ReferenceChannel.SideLeft,
            Speaker.BackRight => twoSurroundPairs ? ReferenceChannel.RearRight : ReferenceChannel.SideRight,
            Speaker.FrontLeftOfCenter => ReferenceChannel.FrontLeftCenter,
            Speaker.FrontRightOfCenter => ReferenceChannel.FrontRightCenter,
            Speaker.BackCenter => ReferenceChannel.RearCenter,
            Speaker.SideLeft => ReferenceChannel.SideLeft,
            Speaker.SideRight => ReferenceChannel.SideRight,
            Speaker.TopCenter => ReferenceChannel.GodsVoice,
            Speaker.TopFrontLeft => frontHeights ? ReferenceChannel.TopFrontLeft : ReferenceChannel.TopSideLeft,
            Speaker.TopFrontCenter => ReferenceChannel.TopFrontCenter,
            Speaker.TopFrontRight => frontHeights ? ReferenceChannel.TopFrontRight : ReferenceChannel.TopSideRight,
            Speaker.TopBackLeft => rearHeights ? ReferenceChannel.TopRearLeft : ReferenceChannel.TopSideLeft,
            Speaker.TopBackCenter => ReferenceChannel.TopRearCenter,
            Speaker.TopBackRight => rearHeights ? ReferenceChannel.TopRearRight : ReferenceChannel.TopSideRight,
            Speaker.WideLeft => ReferenceChannel.WideLeft,
            Speaker.WideRight => ReferenceChannel.WideRight,
            Speaker.TopSideLeft => ReferenceChannel.TopSideLeft,
            Speaker.TopSideRight => ReferenceChannel.TopSideRight,
            _ => throw new ArgumentOutOfRangeException(nameof(ChannelMask), speaker, "Not a loudspeaker Cavern can render to.")
        })];
    }

    bool Has(Speaker speaker) => (ChannelMask & (1UL << (int)speaker)) != 0;

    static bool IsHeight(Speaker speaker) => speaker is >= Speaker.TopCenter and <= Speaker.TopBackRight or Speaker.TopSideLeft or Speaker.TopSideRight;

    static ulong Mask(IEnumerable<Speaker> speakers) => speakers.Aggregate(0UL, (mask, speaker) => mask | (1UL << (int)speaker));
}
