using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;

using AdmBw64Player.Apap;
using AdmBw64Player.Dodo;
using AdmBw64Player.Ear;

namespace AdmBw64Player;

/// <summary>
/// Plays ADM BW64 files: they are rendered for whatever the system currently outputs to,
/// mpv-cavern pulls that render through its CavernPipe decoder and plays it.
/// </summary>
public sealed class Player : IDisposable {
    /// <summary>
    /// Something a user interface would show has changed. Called from background threads.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// The opened file, or null when nothing is loaded.
    /// </summary>
    public string? FilePath { get; private set; }

    /// <summary>
    /// Length of the opened file in seconds.
    /// </summary>
    public double Duration { get; private set; }

    /// <summary>
    /// Playback position in seconds.
    /// </summary>
    public double Position { get; private set; }

    /// <summary>
    /// Playback position in seconds, moving smoothly between the updates mpv sends.
    /// </summary>
    public double Playhead => Paused || ended || FilePath == null ? Position :
        Math.Min(Position + Stopwatch.GetElapsedTime(positionTime).TotalSeconds, Duration);

    public bool Paused { get; private set; } = true;

    /// <summary>
    /// Sample rate of the opened file, 0 when nothing is loaded.
    /// </summary>
    public int SampleRate { get; private set; }

    /// <summary>
    /// The mix the opened file was made from, loaded with <see cref="LoadOriginal"/> to compare both.
    /// </summary>
    public string? OriginalPath { get; private set; }

    /// <summary>
    /// Play the original mix instead of the render, at the same position and without interrupting playback.
    /// </summary>
    public bool PlayOriginal {
        get => playOriginal;
        set {
            lock (locker) {
                bool switched = playOriginal != (value && original != null);
                playOriginal = value && original != null;
                if (renderer != null) {
                    renderer.Original = playOriginal ? original : null;
                    if (switched) {
                        renderer.Solo = renderer.Muted = []; // The channels to pick from are not the same anymore
                    }
                }
            }
            Changed?.Invoke();
        }
    }
    bool playOriginal;

    /// <summary>
    /// Play only some channels of the source: channels of the file, or the left (0) and right (1)
    /// of the original mix while that plays. Empty plays everything that is not in <see cref="Muted"/>.
    /// </summary>
    public ImmutableSortedSet<int> Solo {
        get => renderer?.Solo ?? [];
        set {
            lock (locker) {
                if (renderer != null) {
                    renderer.Solo = ValidChannels(value);
                }
            }
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// Channels of the source that are silenced, numbered like <see cref="Solo"/>.
    /// </summary>
    public ImmutableSortedSet<int> Muted {
        get => renderer?.Muted ?? [];
        set {
            lock (locker) {
                if (renderer != null) {
                    renderer.Muted = ValidChannels(value);
                }
            }
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// Keep the channels that exist in what is currently the source.
    /// </summary>
    ImmutableSortedSet<int> ValidChannels(ImmutableSortedSet<int> channels) {
        int count = playOriginal ? OriginalTrack.Channels : renderer?.SourceChannels ?? 0;
        return [.. channels.Where(channel => channel >= 0 && channel < count)];
    }

    /// <summary>
    /// Number of channels in the opened file, 0 when nothing is loaded.
    /// </summary>
    public int SourceChannels => renderer?.SourceChannels ?? 0;

    /// <summary>
    /// Waveform of the channels feeding the output: the file's own, or the original mix's while it plays.
    /// </summary>
    public PeakHistory? SourcePeaks => renderer?.SourcePeaks;

    /// <summary>
    /// Waveform of the channels sent to the device.
    /// </summary>
    public PeakHistory? OutputPeaks => renderer?.OutputPeaks;

    /// <summary>
    /// The file carries objects, as opposed to plain channels.
    /// </summary>
    public bool HasObjects { get; private set; }

    /// <summary>
    /// The system's output device, when it could be detected.
    /// </summary>
    public OutputDevice? Device { get; private set; }

    /// <summary>
    /// Layout chosen by the listener, or null to follow <see cref="Device"/>.
    /// </summary>
    public OutputLayout? LayoutOverride {
        get => layoutOverride;
        set {
            layoutOverride = value;
            ApplyLayout();
        }
    }
    OutputLayout? layoutOverride;

    /// <summary>
    /// The layout Cavern renders to.
    /// </summary>
    public OutputLayout Layout => renderer?.Layout ?? TargetLayout;

    /// <summary>
    /// Number of channels the audio device was opened with, once it is open.
    /// When this differs from <see cref="Layout"/>, the device did not take the render as is.
    /// </summary>
    public int? DeviceChannels { get; private set; }

    /// <summary>
    /// Latest problem reported by mpv or the render connection.
    /// </summary>
    public string? Warning { get; private set; }

    /// <summary>
    /// Follow a head tracker that sends its orientation over OSC to <see cref="HeadTracker.DefaultPort"/>,
    /// like the EAR Production Suite does. Only the binaural render turns with the head.
    /// </summary>
    public bool HeadTracking {
        get => headTracker != null;
        set {
            if (value == HeadTracking) {
                return;
            }
            headTracker?.Dispose();
            headTracker = null;
            headPose = new(default, 1, 0, 0, 0);
            if (value) {
                try {
                    headTracker = new HeadTracker(HeadTracker.DefaultPort, OnHeadPose);
                } catch (System.Net.Sockets.SocketException e) {
                    Warn($"Head tracking cannot listen on port {HeadTracker.DefaultPort}: {e.Message}");
                }
            }
            OnHeadPose(headPose);
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// The renderer used for binaural: the BEAR, or the approximation of Dodo's or of Apap's when its data is there.
    /// </summary>
    public RenderMode RenderMode {
        get => renderMode;
        set {
            lock (locker) {
                renderMode = value;
                if (renderer != null) {
                    renderer.Mode = value;
                    Warning = renderer.Notice ?? Warning;
                }
            }
            Changed?.Invoke();
        }
    }
    RenderMode renderMode;

    /// <summary>
    /// The Dodo render mode can be chosen: its tables were found.
    /// </summary>
    public bool HasDodoData => dodoData != null;

    /// <summary>
    /// The Apap render mode can be chosen: its filters and presets were found.
    /// </summary>
    public bool HasApapData => apapData != null;

    OutputLayout TargetLayout => layoutOverride ?? Device?.Layout ?? OutputLayout.Stereo;

    readonly RenderPipeServer server = new();
    readonly string mpvExecutable;
    readonly MpvPlayer mpv;
    readonly IDisposable? deviceWatch;
    readonly object locker = new();
    readonly BearData? bearData;
    readonly DodoData? dodoData;
    readonly ApapData? apapData;
    AdmRenderer? renderer;
    OriginalTrack? original;
    HeadTracker? headTracker;
    HeadPose headPose = new(default, 1, 0, 0, 0);
    long positionTime;
    bool ended, disposed;

    /// <param name="mpvExecutable">Path of the mpv-cavern binary, see <see cref="MpvPlayer.FindExecutable"/></param>
    /// <param name="bearDataPath">Path of the BEAR data file the binaural render needs, see <see cref="FindBearData"/>.
    /// Without it, headphones get stereo.</param>
    /// <param name="dodoDataFolder">Folder of the filters for <see cref="RenderMode.Dodo"/>, see <see cref="FindDodoData"/>.</param>
    /// <param name="apapDataFolder">Folder of the filters for <see cref="RenderMode.Apap"/>, see <see cref="FindApapData"/>.</param>
    public Player(string mpvExecutable, string? bearDataPath = null, string? dodoDataFolder = null, string? apapDataFolder = null) {
        this.mpvExecutable = mpvExecutable;
        if (apapDataFolder != null) {
            try {
                apapData = ApapData.Load(apapDataFolder);
            } catch (Exception e) when (e is IOException or InvalidDataException) {
                Warning = $"The Apap render mode is unavailable. {e.Message}";
            }
        }
        if (dodoDataFolder != null) {
            try {
                dodoData = DodoData.Load(dodoDataFolder);
            } catch (Exception e) when (e is IOException or InvalidDataException or JsonException or FormatException) {
                Warning = $"The Dodo render mode is unavailable. {e.Message}";
            }
        }
        if (bearDataPath != null) {
            try {
                bearData = BearData.Load(bearDataPath);
            } catch (Exception e) when (e is IOException or InvalidDataException or JsonException) {
                // Everything but binaural still works, so say why binaural will not instead of refusing to start
                Warning = $"The BEAR data file could not be read, binaural is unavailable. {e.Message}";
            }
        }
        Device = OutputDevice.Current();
        server.Failed += e => Warn(e.Message);
        try {
            mpv = new MpvPlayer(mpvExecutable, server.Endpoint, "--keep-open=yes");
        } catch {
            server.Dispose();
            throw;
        }
        mpv.PropertyChanged += OnMpvProperty;
        mpv.Warned += Warn;
        mpv.Exited += () => Warn("The audio engine (mpv) has exited.");
        foreach (string property in observed) {
            mpv.Observe(property);
        }
        deviceWatch = OutputDevice.Watch(OnDeviceChanged);
    }

    /// <summary>
    /// Find the impulse responses for the binaural render: the ADMBW64_BEAR_DATA environment variable, a "bear" folder
    /// next to the app, or the output of scripts/fetch-bear-data.sh in a source checkout. The full set is preferred.
    /// </summary>
    public static string? FindBearData() {
        string? configured = Environment.GetEnvironmentVariable("ADMBW64_BEAR_DATA");
        if (!string.IsNullOrEmpty(configured)) {
            return File.Exists(configured) ? configured : null;
        }

        for (DirectoryInfo? folder = new(AppContext.BaseDirectory); folder != null; folder = folder.Parent) {
            foreach (string name in bearDataNames) {
                string[] candidates = [Path.Combine(folder.FullName, "bear", name), Path.Combine(folder.FullName, "build", "bear", name)];
                if (candidates.FirstOrDefault(File.Exists) is string found) {
                    return found;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Find the filters of the Dodo render mode, which are never part of this project: the folder of the
    /// ADMBW64_DODO_DATA environment variable, or local/filters in a source checkout, when it holds dodo.json.
    /// </summary>
    public static string? FindDodoData() => FindFilters("ADMBW64_DODO_DATA", DodoData.FileName);

    /// <summary>
    /// Find the filters of the Apap render mode, which are never part of this project: the folder of the
    /// ADMBW64_APAP_DATA environment variable, or local/filters in a source checkout, when it holds apap.json.
    /// </summary>
    public static string? FindApapData() => FindFilters("ADMBW64_APAP_DATA", ApapData.FileName);

    static string? FindFilters(string variable, string file) {
        string? configured = Environment.GetEnvironmentVariable(variable);
        if (!string.IsNullOrEmpty(configured)) {
            return File.Exists(Path.Combine(configured, file)) ? configured : null;
        }
        for (DirectoryInfo? folder = new(AppContext.BaseDirectory); folder != null; folder = folder.Parent) {
            string local = Path.Combine(folder.FullName, "local", "filters");
            if (File.Exists(Path.Combine(local, file))) {
                return local;
            }
        }
        return null;
    }

    /// <summary>
    /// Start playing a file. Throws when it cannot be read.
    /// </summary>
    public void Open(string path) {
        lock (locker) {
            mpv.Command("stop");
            server.Renderer = null;
            renderer?.Dispose();
            renderer = null;
            FilePath = null;
            Warning = null;
            original = null; // It belonged to the previous file
            OriginalPath = null;
            playOriginal = false;

            try {
                renderer = new AdmRenderer(path, TargetLayout, bearData, dodoData, apapData) {
                    HeadPose = headPose,
                    Mode = renderMode
                };
            } finally {
                Changed?.Invoke();
            }
            Warning = renderer.Notice;
            server.Renderer = renderer;
            FilePath = path;
            HasObjects = renderer.HasObjects;
            SampleRate = renderer.SampleRate;
            Duration = renderer.Length / (double)renderer.SampleRate;
            Position = 0;
            mpv.Command("loadfile", path);
            mpv.SetProperty("pause", false);
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// Decode the mix the opened file was made from, so <see cref="PlayOriginal"/> can switch to it.
    /// Takes about a second per few minutes of audio. Throws when mpv cannot decode the file.
    /// </summary>
    public void LoadOriginal(string path) {
        string? file = FilePath;
        if (file == null) {
            return;
        }
        OriginalTrack decoded = OriginalTrack.Decode(mpvExecutable, path, SampleRate);
        lock (locker) {
            if (FilePath != file) {
                return; // Another file was opened while decoding
            }
            original = decoded;
            OriginalPath = path;
            if (playOriginal && renderer != null) {
                renderer.Original = decoded;
            }
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// Pause or resume. Resuming at the end of the file starts it over.
    /// </summary>
    public void TogglePause() {
        if (FilePath == null) {
            return;
        }
        if (ended) {
            mpv.Command("seek", 0, "absolute");
            mpv.SetProperty("pause", false);
        } else {
            mpv.SetProperty("pause", !Paused);
        }
    }

    /// <summary>
    /// Jump to a position in seconds.
    /// </summary>
    public void Seek(double seconds) {
        if (FilePath != null) {
            mpv.Command("seek", seconds, "absolute+exact");
        }
    }

    /// <summary>
    /// Set the playback volume, 0 to 100.
    /// </summary>
    public void SetVolume(double percent) => mpv.SetProperty("volume", Math.Clamp(percent, 0, 100));

    public void Dispose() {
        disposed = true;
        headTracker?.Dispose();
        deviceWatch?.Dispose();
        mpv.Dispose();
        server.Dispose();
        lock (locker) {
            renderer?.Dispose();
            renderer = null;
        }
    }

    void OnDeviceChanged() {
        Device = OutputDevice.Current();
        ApplyLayout();
    }

    /// <summary>
    /// Make the renderer follow the target layout. The decoder notices on its next request and reconnects.
    /// </summary>
    void ApplyLayout() {
        lock (locker) {
            if (renderer != null && renderer.Layout != TargetLayout) {
                renderer.Apply(TargetLayout);
                Warning = renderer.Notice ?? Warning;
            }
        }
        Changed?.Invoke();
    }

    void OnHeadPose(HeadPose pose) {
        lock (locker) {
            headPose = pose;
            if (renderer != null) {
                renderer.HeadPose = pose;
            }
        }
    }

    void OnMpvProperty(string name, JsonElement value) {
        switch (name) {
            case "time-pos" when value.ValueKind == JsonValueKind.Number:
                Position = value.GetDouble();
                positionTime = Stopwatch.GetTimestamp();
                break;
            case "pause" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                Paused = value.GetBoolean();
                break;
            case "eof-reached":
                ended = value.ValueKind == JsonValueKind.True;
                break;
            case "audio-out-params":
                DeviceChannels = value.ValueKind == JsonValueKind.Object && value.TryGetProperty("channel-count", out JsonElement channels) ?
                    channels.GetInt32() : null;
                break;
            default:
                return;
        }
        Changed?.Invoke();
    }

    void Warn(string message) {
        if (disposed) {
            return; // mpv exiting is expected now
        }
        Warning = message;
        Changed?.Invoke();
    }

    static readonly string[] observed = ["time-pos", "pause", "eof-reached", "audio-out-params"];

    static readonly string[] bearDataNames = ["default.tf", "default_small.tf"];
}
