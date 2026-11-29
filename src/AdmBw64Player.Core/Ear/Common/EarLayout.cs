namespace AdmBw64Player.Ear;

/// <summary>
/// One loudspeaker of a layout: where it really is, where the layout says it should be,
/// and the range of positions it may take while still being that loudspeaker.
/// </summary>
public sealed record EarChannel(string Name, PolarPosition Position, PolarPosition NominalPosition,
    (double Min, double Max) AzimuthRange, (double Min, double Max) ElevationRange, bool IsLfe = false);

/// <summary>
/// A loudspeaker layout the EAR renders to. The channel order is the order of the rendered channels.
/// </summary>
public sealed class EarLayout(string name, IReadOnlyList<EarChannel> channels) {
    public string Name { get; } = name;

    public IReadOnlyList<EarChannel> Channels { get; } = channels;

    /// <summary>
    /// The same layout with the LFE channels removed, which is what sound is panned over.
    /// </summary>
    public EarLayout WithoutLfe => new(Name, [.. Channels.Where(channel => !channel.IsLfe)]);

    public IReadOnlyList<string> ChannelNames => [.. Channels.Select(channel => channel.Name)];

    /// <summary>
    /// Index of the channel with this name, or -1.
    /// </summary>
    public int IndexOf(string channelName) {
        for (int i = 0; i < Channels.Count; i++) {
            if (Channels[i].Name == channelName) {
                return i;
            }
        }
        return -1;
    }
}
