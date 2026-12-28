namespace AdmBw64Player.Ear;

/// <summary>
/// Position of a DirectSpeakers channel in polar coordinates, with the optional bounds ADM allows.
/// </summary>
public sealed record PolarSpeakerPosition(double Azimuth = 0, double Elevation = 0, double Distance = 1) {
    public double? AzimuthMin { get; init; }
    public double? AzimuthMax { get; init; }
    public double? ElevationMin { get; init; }
    public double? ElevationMax { get; init; }
    public double? DistanceMin { get; init; }
    public double? DistanceMax { get; init; }

    /// <summary>
    /// "left" or "right" when the channel is locked to that screen edge.
    /// </summary>
    public string? ScreenEdgeLockHorizontal { get; init; }

    /// <summary>
    /// "top" or "bottom" when the channel is locked to that screen edge.
    /// </summary>
    public string? ScreenEdgeLockVertical { get; init; }
}

/// <summary>
/// Position of a DirectSpeakers channel in Cartesian coordinates, with the optional bounds ADM allows.
/// </summary>
public sealed record CartesianSpeakerPosition(double X = 0, double Y = 1, double Z = 0) {
    public double? XMin { get; init; }
    public double? XMax { get; init; }
    public double? YMin { get; init; }
    public double? YMax { get; init; }
    public double? ZMin { get; init; }
    public double? ZMax { get; init; }
    public string? ScreenEdgeLockHorizontal { get; init; }
    public string? ScreenEdgeLockVertical { get; init; }
}

/// <summary>
/// What the renderer needs to know about a DirectSpeakers channel (a bed channel).
/// Exactly one of <see cref="Polar"/> and <see cref="Cartesian"/> is set.
/// </summary>
public sealed record DirectSpeakersTypeMetadata {
    /// <summary>
    /// Speaker labels in order of priority, like "M+030" or "urn:itu:bs:2051:0:speaker:M+030".
    /// </summary>
    public IReadOnlyList<string> SpeakerLabels { get; init; } = [];

    public PolarSpeakerPosition? Polar { get; init; } = new();

    public CartesianSpeakerPosition? Cartesian { get; init; }

    /// <summary>
    /// The channel's low-pass frequency in Hz, which marks it as LFE when it is 200 Hz or lower.
    /// </summary>
    public double? LowPass { get; init; }

    public double? HighPass { get; init; }

    /// <summary>
    /// The pack the channel belongs to, like "AP_00010003", which selects downmix rules.
    /// </summary>
    public string? AudioPackFormatId { get; init; }
}

/// <summary>
/// What the renderer needs to know about one block of an Objects channel.
/// The position is <see cref="CartesianPosition"/> when <see cref="Cartesian"/> is set, <see cref="Position"/> otherwise.
/// </summary>
public sealed record ObjectsTypeMetadata {
    public PolarPosition Position { get; init; } = new(0, 0);

    public CartesianPosition CartesianPosition { get; init; } = new(0, 1, 0);

    public bool Cartesian { get; init; }

    /// <summary>
    /// Extent: degrees for polar blocks, room units for Cartesian ones.
    /// </summary>
    public double Width { get; init; }

    public double Height { get; init; }

    public double Depth { get; init; }

    /// <summary>
    /// Linear gain.
    /// </summary>
    public double Gain { get; init; } = 1;

    /// <summary>
    /// 0 for a fully direct sound to 1 for a fully diffuse one.
    /// </summary>
    public double Diffuse { get; init; }
}

/// <summary>
/// What the renderer needs to know about a group of HOA (ambisonics) channels.
/// </summary>
public sealed record HoaTypeMetadata {
    /// <summary>
    /// Order of each channel.
    /// </summary>
    public IReadOnlyList<int> Orders { get; init; } = [];

    /// <summary>
    /// Degree of each channel.
    /// </summary>
    public IReadOnlyList<int> Degrees { get; init; } = [];

    /// <summary>
    /// "SN3D", "N3D" or "FuMa".
    /// </summary>
    public string Normalization { get; init; } = "SN3D";

    public double NfcRefDist { get; init; }

    public bool ScreenRef { get; init; }
}

/// <summary>
/// One audioBlockFormat of an Objects channel. Times are in seconds from the start of the file;
/// a block without a start time and duration lasts for the whole file.
/// </summary>
public sealed record ObjectsBlock(ObjectsTypeMetadata Metadata, double? Start = null, double? Duration = null) {
    /// <summary>
    /// How long the move from the previous block takes, from jumpPosition's interpolationLength.
    /// Null means the whole block, unless the block does not directly follow another one.
    /// </summary>
    public double? InterpolationLength { get; init; }
}

/// <summary>
/// Something to render: channels of the file with the metadata that says how.
/// Channel numbers are zero-based positions in the file's interleaved samples.
/// </summary>
public abstract record RenderItem;

/// <summary>
/// An object: one channel whose metadata changes over time.
/// </summary>
public sealed record ObjectsItem(int Channel, IReadOnlyList<ObjectsBlock> Blocks) : RenderItem;

/// <summary>
/// A bed channel: one channel meant for one loudspeaker.
/// </summary>
public sealed record DirectSpeakersItem(int Channel, DirectSpeakersTypeMetadata Metadata) : RenderItem;

/// <summary>
/// An ambisonics stream: one file channel per entry of the metadata's orders and degrees.
/// </summary>
public sealed record HoaItem(IReadOnlyList<int> Channels, HoaTypeMetadata Metadata) : RenderItem;
