using System.Collections.Immutable;
using System.ComponentModel;

using Avalonia.Threading;

namespace AdmBw64Player;

/// <summary>
/// What the player window shows and edits, on top of a <see cref="Player"/>.
/// </summary>
public sealed class MainViewModel : INotifyPropertyChanged, IDisposable {
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// The audio engine is running, so files can be opened.
    /// </summary>
    public bool Ready => player != null;

    public bool Loaded => player?.FilePath != null;

    public string FileName => Path.GetFileName(player?.FilePath) ?? "Drop an ADM BW64 file here";

    public string PlayLabel => Loaded && !player!.Paused ? "Pause" : "Play";

    public double Duration => player?.Duration ?? 0;

    /// <summary>
    /// Playback position in seconds. Setting it to somewhere else than where playback is seeks there.
    /// </summary>
    public double Position {
        get => position;
        set {
            if (Math.Abs(value - position) < seekThreshold) {
                return;
            }
            position = value;
            player?.Seek(value);
        }
    }
    double position;

    public string PositionText => FormatTime(position);

    public string DurationText => FormatTime(Duration);

    public double Volume {
        get => volume;
        set {
            volume = value;
            player?.SetVolume(value);
        }
    }
    double volume = 100;

    /// <summary>
    /// "Automatic" followed by the names of <see cref="OutputLayout.Presets"/>.
    /// </summary>
    public IReadOnlyList<string> LayoutChoices { get; } = ["Automatic", .. OutputLayout.Presets.Select(layout => layout.Name)];

    public int LayoutChoice {
        get => layoutChoice;
        set {
            if (value < 0 || value == layoutChoice) {
                return;
            }
            layoutChoice = value;
            if (player != null) {
                player.LayoutOverride = value == 0 ? null : OutputLayout.Presets[value - 1];
            }
        }
    }
    int layoutChoice;

    /// <summary>
    /// An original mix is loaded, so it can be compared with the render.
    /// </summary>
    public bool HasOriginal => player?.OriginalPath != null;

    /// <summary>
    /// An ADM file is open and no original is being decoded, so one can be picked.
    /// </summary>
    public bool CanAddOriginal => Loaded && !decoding;

    public string OriginalLabel => decoding ? "Decoding" : HasOriginal ? "Change original" : "Add original";

    public string OriginalName => Path.GetFileName(player?.OriginalPath) ?? "";

    /// <summary>
    /// Listen to the original mix (before) instead of the render (after).
    /// </summary>
    public bool PlayOriginal {
        get => player?.PlayOriginal ?? false;
        set {
            if (player != null && player.PlayOriginal != value) {
                player.PlayOriginal = value;
            }
        }
    }

    /// <summary>
    /// Turn the binaural render with a head tracker that sends its orientation over OSC.
    /// </summary>
    public bool HeadTracking {
        get => player?.HeadTracking ?? false;
        set {
            if (player != null) {
                player.HeadTracking = value;
            }
        }
    }

    /// <summary>
    /// Renderers to choose from for binaural. The Dodo and Apap ones are only offered when their data is on this machine.
    /// </summary>
    /// <remarks>Always the same list: a new one on every read would make the selector reset its selection.</remarks>
    public IReadOnlyList<string> RenderModeChoices => renderModeNames[RenderModeSet];

    // The lists for each combination of data found (1 for Dodo's, 2 for Apap's), and the mode of each of their entries
    static readonly IReadOnlyList<string>[] renderModeNames = [
        ["BEAR"], ["BEAR", "Dodo (approximate)"], ["BEAR", "Apap (approximate)"], ["BEAR", "Dodo (approximate)", "Apap (approximate)"],
    ];
    static readonly RenderMode[][] renderModeSets = [
        [RenderMode.Bear], [RenderMode.Bear, RenderMode.Dodo], [RenderMode.Bear, RenderMode.Apap], [RenderMode.Bear, RenderMode.Dodo, RenderMode.Apap],
    ];

    int RenderModeSet => (player is { HasDodoData: true } ? 1 : 0) | (player is { HasApapData: true } ? 2 : 0);

    public int RenderModeChoice {
        get => Math.Max(0, Array.IndexOf(renderModeSets[RenderModeSet], player?.RenderMode ?? RenderMode.Bear));
        set {
            RenderMode[] modes = renderModeSets[RenderModeSet];
            if (player != null && value >= 0 && value < modes.Length && modes[value] != player.RenderMode) {
                player.RenderMode = modes[value];
            }
        }
    }

    public string SourceTitle {
        get {
            if (player?.SourcePeaks is not PeakHistory peaks) {
                return "Source";
            }
            string source = player.PlayOriginal ? "original mix" : $"{peaks.Channels} channels of the file";
            ImmutableSortedSet<int> solo = player.Solo, muted = player.Muted;
            if (solo.IsEmpty && muted.IsEmpty) {
                string muteKey = OperatingSystem.IsMacOS() ? "Cmd" : "Ctrl";
                return $"Source: {source}. Click a channel to play it alone, Shift-click to add more, {muteKey}-click to mute.";
            }
            string title = $"Source: {source}";
            if (!solo.IsEmpty) {
                title += $", playing only {Channels(solo)}";
            }
            if (!muted.IsEmpty) {
                title += $", muted: {Channels(muted)}";
            }
            return title + ".";
        }
    }

    /// <summary>
    /// "channel 3" or "channels 1, 2, 11", with the names shown next to the waveforms.
    /// </summary>
    string Channels(ImmutableSortedSet<int> channels) =>
        (channels.Count == 1 ? "channel " : "channels ") + string.Join(", ", channels.Select(channel => SourceLabels[channel]));

    /// <summary>
    /// The source channels that are silenced, empty when none is.
    /// </summary>
    public ImmutableSortedSet<int> MutedChannels {
        get => player?.Muted ?? [];
        set {
            if (player != null && !player.Muted.SetEquals(value)) {
                player.Muted = value;
            }
        }
    }

    /// <summary>
    /// The only source channels being played, empty when all of them are.
    /// </summary>
    public ImmutableSortedSet<int> SoloChannels {
        get => player?.Solo ?? [];
        set {
            if (player != null && !player.Solo.SetEquals(value)) {
                player.Solo = value;
            }
        }
    }

    public string OutputTitle => player == null ? "Output" : $"Output: {player.Layout.Name}";

    public PeakHistory? SourcePeaks => player?.SourcePeaks;

    /// <summary>
    /// Channels of the file, which the source waveforms keep room for while the original's two are shown.
    /// </summary>
    public int SourceChannels => player?.SourceChannels ?? 0;

    public PeakHistory? OutputPeaks => player?.OutputPeaks;

    /// <summary>
    /// Left and right for the original, numbers for the channels of the file.
    /// </summary>
    public IReadOnlyList<string> SourceLabels {
        get {
            int channels = player?.SourcePeaks?.Channels ?? 0;
            if (player is { PlayOriginal: true }) {
                return ["L", "R"];
            }
            if (sourceLabels.Count != channels) {
                sourceLabels = [.. Enumerable.Range(1, channels).Select(channel => channel.ToString())];
            }
            return sourceLabels;
        }
    }
    IReadOnlyList<string> sourceLabels = [];

    public IReadOnlyList<string> OutputLabels {
        get {
            OutputLayout layout = player?.Layout ?? OutputLayout.Stereo;
            if (layout != outputLabelsLayout) {
                outputLabelsLayout = layout;
                outputLabels = layout.ChannelLabels;
            }
            return outputLabels;
        }
    }
    IReadOnlyList<string> outputLabels = OutputLayout.Stereo.ChannelLabels;
    OutputLayout outputLabelsLayout = OutputLayout.Stereo;

    public int SampleRate => player?.SampleRate ?? 0;

    /// <summary>
    /// Position being heard right now, in seconds. Not a bound property: the window polls it for the waveforms.
    /// </summary>
    public double Playhead => player?.Playhead ?? 0;

    /// <summary>
    /// The output device and what is rendered for it, like "MacBook Pro Speakers, rendering Stereo".
    /// </summary>
    public string OutputText {
        get {
            if (player == null) {
                return "";
            }
            string device = string.IsNullOrEmpty(player.Device?.Name) ? "System default" : player.Device.Name;
            return $"{device}, rendering {player.Layout.Name}";
        }
    }

    /// <summary>
    /// The one thing that needs attention, or null.
    /// </summary>
    public string? Status {
        get {
            if (failure != null) {
                return failure;
            }
            if (player == null) {
                return null;
            }
            if (player.Warning != null) {
                return player.Warning;
            }
            if (Loaded && player.DeviceChannels is int channels && channels != player.Layout.ChannelCount) {
                return $"The device plays {channels} channels, so the {player.Layout.Name} render is mixed down to fit.";
            }
            if (Loaded && !player.HasObjects) {
                return "This file has no object metadata. Its channels are rendered as a fixed bed.";
            }
            return null;
        }
    }

    readonly Player? player;
    string? failure;
    bool decoding;

    public MainViewModel() {
        string? mpv = MpvPlayer.FindExecutable();
        if (mpv == null) {
            failure = "The mpv-cavern audio engine is missing. Build it with legacy/scripts/build-mpv.sh.";
            return;
        }
        try {
            player = new Player(mpv, Player.FindBearData(), Player.FindDodoData(), Player.FindApapData());
        } catch (Exception e) when (e is IOException or Win32Exception) {
            failure = "The audio engine could not start. " + e.Message;
            return;
        }
        player.Changed += () => Dispatcher.UIThread.Post(Refresh);
    }

    public void Open(string path) {
        if (player == null) {
            return;
        }
        try {
            failure = null;
            player.Open(path);
        } catch (Exception e) {
            // The readers throw their own exception types for files they cannot parse
            failure = $"{Path.GetFileName(path)} could not be opened. {e.Message}";
        }
        Refresh();
    }

    /// <summary>
    /// Decode the mix the open file was made from, in the background, so it can be compared with the render.
    /// </summary>
    public async Task LoadOriginal(string path) {
        if (player == null || !CanAddOriginal) {
            return;
        }
        decoding = true;
        failure = null;
        Refresh();
        try {
            await Task.Run(() => player.LoadOriginal(path));
        } catch (Exception e) when (e is IOException or Win32Exception) {
            failure = $"{Path.GetFileName(path)} could not be decoded. {e.Message}";
        }
        decoding = false;
        Refresh();
    }

    public void TogglePause() => player?.TogglePause();

    public void Dispose() {
        if (Interlocked.Exchange(ref disposed, 1) == 0) {
            player?.Dispose();
        }
    }
    int disposed;

    /// <summary>
    /// Take the player's state over. Everything is cheap to re-read, so every property is refreshed.
    /// </summary>
    void Refresh() {
        position = player?.Position ?? 0;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    static string FormatTime(double seconds) {
        TimeSpan time = TimeSpan.FromSeconds(seconds);
        return $"{(int)time.TotalMinutes}:{time.Seconds:00}";
    }

    /// <summary>
    /// Position changes below this many seconds are the slider echoing playback, not the listener seeking.
    /// </summary>
    const double seekThreshold = .25;
}
