using System.Numerics;

using AdmBw64Player.Ear;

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
/// What is rendered to: a set of loudspeakers, or two headphone channels through the binaural renderer.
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
    /// The BS.2051 layout to render with, and for each stream channel the channel of that layout which feeds it,
    /// or -1 for a loudspeaker the layout has no use for. The layout is the largest one whose loudspeakers
    /// (other than the LFE) are all there; a lone surround or height pair is used wherever the device says it is.
    /// </summary>
    public (EarLayout Layout, int[] Routing) ToEar() {
        List<Speaker> speakers = [.. Speakers];
        foreach ((EarLayout layout, Speaker[][] choices) in EarLayouts) {
            int[] routing = [.. Enumerable.Repeat(-1, speakers.Count)];
            bool fits = true;
            for (int channel = 0; channel < choices.Length && fits; channel++) {
                int at = choices[channel].Select(speaker => speakers.IndexOf(speaker)).FirstOrDefault(index => index >= 0 && routing[index] < 0, -1);
                if (at >= 0) {
                    routing[at] = channel;
                } else {
                    fits = layout.Channels[channel].IsLfe; // Without a subwoofer the LFE has nowhere to go, as in stereo
                }
            }
            if (fits) {
                return (layout, routing);
            }
        }
        throw new ArgumentOutOfRangeException(nameof(ChannelMask), ChannelMask, "A layout needs at least the front left and right loudspeakers.");
    }

    /// <summary>
    /// The layouts to choose from, largest first, with the loudspeakers that can serve as each of their channels.
    /// 7.1.2 is not in BS.2051: like the EAR Production Suite, it is 7.1 with a pair of height loudspeakers from 22.2,
    /// here the ones at the sides, which is where its common definition puts them.
    /// </summary>
    static readonly (EarLayout Layout, Speaker[][] Choices)[] EarLayouts = [
        (Bs2051.Get("4+7+0"), [.. SevenOne, [Speaker.TopFrontLeft], [Speaker.TopFrontRight], [Speaker.TopBackLeft], [Speaker.TopBackRight]]),
        (new EarLayout("2+7+0", [.. Bs2051.Get("0+7+0").Channels,
            .. Bs2051.Get("9+10+3").Channels.Where(channel => channel.Name is "U+090" or "U-090")]),
            [.. SevenOne, [Speaker.TopSideLeft, Speaker.TopFrontLeft], [Speaker.TopSideRight, Speaker.TopFrontRight]]),
        (Bs2051.Get("4+5+0"), [.. FiveOne, [Speaker.TopFrontLeft], [Speaker.TopFrontRight], [Speaker.TopBackLeft], [Speaker.TopBackRight]]),
        (Bs2051.Get("0+7+0"), SevenOne),
        (Bs2051.Get("2+5+0"), [.. FiveOne, [Speaker.TopFrontLeft, Speaker.TopSideLeft], [Speaker.TopFrontRight, Speaker.TopSideRight]]),
        (Bs2051.Get("0+5+0"), FiveOne),
        (Bs2051.Get("0+2+0"), [[Speaker.FrontLeft], [Speaker.FrontRight]])
    ];

    static Speaker[][] FiveOne => [[Speaker.FrontLeft], [Speaker.FrontRight], [Speaker.FrontCenter], [Speaker.Lfe],
        [Speaker.BackLeft, Speaker.SideLeft], [Speaker.BackRight, Speaker.SideRight]];

    static Speaker[][] SevenOne => [[Speaker.FrontLeft], [Speaker.FrontRight], [Speaker.FrontCenter], [Speaker.Lfe],
        [Speaker.SideLeft], [Speaker.SideRight], [Speaker.BackLeft], [Speaker.BackRight]];

    bool Has(Speaker speaker) => (ChannelMask & (1UL << (int)speaker)) != 0;

    static bool IsHeight(Speaker speaker) => speaker is >= Speaker.TopCenter and <= Speaker.TopBackRight or Speaker.TopSideLeft or Speaker.TopSideRight;

    static ulong Mask(IEnumerable<Speaker> speakers) => speakers.Aggregate(0UL, (mask, speaker) => mask | (1UL << (int)speaker));
}
