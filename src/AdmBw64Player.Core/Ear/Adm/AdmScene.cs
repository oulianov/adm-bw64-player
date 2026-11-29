namespace AdmBw64Player.Ear;

/// <summary>
/// What a file asks the renderer to do: its format and the items to render.
/// </summary>
/// <param name="Channels">Number of channels in the file's interleaved samples.</param>
/// <param name="SampleRate">Sample rate of the file in Hz.</param>
/// <param name="Items">The things to render, in the order the reference renderer selects them.</param>
/// <param name="ChannelNames">One display name per file channel: the audioChannelFormatName, the audioObject name
/// for objects, or "Channel N" for channels nothing refers to.</param>
public sealed record AdmScene(int Channels, int SampleRate, IReadOnlyList<RenderItem> Items, IReadOnlyList<string> ChannelNames);
