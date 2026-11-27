using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;

namespace AdmBw64Player;

/// <summary>
/// Plays ADM BW64 files: Cavern renders them for whatever the system currently outputs to,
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

    OutputLayout TargetLayout => layoutOverride ?? Device?.Layout ?? OutputLayout.Stereo;

    readonly RenderPipeServer server = new();
    readonly string mpvExecutable;
    readonly MpvPlayer mpv;
    readonly IDisposable? deviceWatch;
    readonly object locker = new();
    AdmRenderer? renderer;
    OriginalTrack? original;
    long positionTime;
    bool ended, disposed;

    /// <param name="mpvExecutable">Path of the mpv-cavern binary, see <see cref="MpvPlayer.FindExecutable"/></param>
    public Player(string mpvExecutable) {
        this.mpvExecutable = mpvExecutable;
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
    /// Start playing a file. Throws when Cavern cannot read it.
    /// </summary>
    public void Open(string path) {
        lock (locker) {
            // Cavern's layout is process-wide, the previous renderer has to go before the next one is set up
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
                renderer = new AdmRenderer(path, TargetLayout);
            } finally {
                Changed?.Invoke();
            }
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
            }
        }
        Changed?.Invoke();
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
}
