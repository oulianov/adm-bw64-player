using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace AdmBw64Player;

/// <summary>
/// A headless mpv-cavern process: the audio engine that owns the timeline and the output device.
/// It is driven through mpv's JSON IPC, and decodes through <see cref="RenderPipeServer"/>.
/// </summary>
public sealed class MpvPlayer : IDisposable {
    /// <summary>
    /// An observed property changed. Called from a background thread with the property's name and new value.
    /// </summary>
    public event Action<string, JsonElement>? PropertyChanged;

    /// <summary>
    /// Playback of a file stopped, with mpv's reason: "eof", "stop", "error"... Called from a background thread.
    /// </summary>
    public event Action<string>? FileEnded;

    /// <summary>
    /// mpv printed a warning or an error. Called from a background thread.
    /// </summary>
    public event Action<string>? Warned;

    /// <summary>
    /// The mpv process is gone. Called from a background thread.
    /// </summary>
    public event Action? Exited;

    readonly Process process;
    readonly string ipcPath;
    readonly object writeLock = new();
    Stream? ipc;
    int observed;

    /// <summary>
    /// Find the mpv-cavern build: the ADMBW64_MPV environment variable, a binary shipped next to the app,
    /// or the output of legacy/scripts/build-mpv.sh in a source checkout.
    /// </summary>
    public static string? FindExecutable() {
        string fileName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "mpv.exe" : "mpv";
        string? configured = Environment.GetEnvironmentVariable("ADMBW64_MPV");
        if (!string.IsNullOrEmpty(configured)) {
            return File.Exists(configured) ? configured : null;
        }

        string bundled = Path.Combine(AppContext.BaseDirectory, fileName);
        if (File.Exists(bundled)) {
            return bundled;
        }
        for (DirectoryInfo? folder = new(AppContext.BaseDirectory); folder != null; folder = folder.Parent) {
            string built = Path.Combine(folder.FullName, "build", "mpv", fileName);
            if (File.Exists(built)) {
                return built;
            }
        }
        return null;
    }

    /// <param name="executable">Path of the mpv-cavern binary</param>
    /// <param name="cavernPipeEndpoint">The <see cref="RenderPipeServer.Endpoint"/> the decoder connects to</param>
    /// <param name="extraArguments">Options appended to the defaults, overriding them</param>
    public MpvPlayer(string executable, string cavernPipeEndpoint, params string[] extraArguments) {
        string name = $"admbw64-player-mpv-{Environment.ProcessId}-{Guid.NewGuid():N}"[..40];
        ipcPath = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? @"\\.\pipe\" + name : Path.Combine(Path.GetTempPath(), name + ".sock");

        ProcessStartInfo start = new(executable) {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true
        };
        start.Environment["CAVERNPIPE_PATH"] = cavernPipeEndpoint;
        string[] arguments = [
            "--no-config",
            "--idle=yes",
            "--no-video",
            "--audio-display=no",
            "--force-window=no",
            "--input-terminal=no",
            "--msg-level=all=warn",
            "--ad=cavernpipe", // Every audio track goes through the CavernPipe decoder
            "--audio-channels=auto", // The render already matches the device, never let mpv fall back to stereo
            "--hr-seek=yes",
            "--input-ipc-server=" + ipcPath,
            // The engine is not an app of its own: no Dock icon, no menu bar
            .. RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? ["--macos-app-activation-policy=prohibited"] : Array.Empty<string>(),
            .. extraArguments
        ];
        foreach (string argument in arguments) {
            start.ArgumentList.Add(argument);
        }

        process = new Process {
            StartInfo = start,
            EnableRaisingEvents = true
        };
        process.OutputDataReceived += (_, e) => Warn(e.Data);
        process.ErrorDataReceived += (_, e) => Warn(e.Data);
        process.Exited += (_, _) => Exited?.Invoke();
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try {
            ipc = Connect();
        } catch {
            Dispose();
            throw;
        }
        new Thread(ReadEvents) {
            IsBackground = true,
            Name = "mpv IPC"
        }.Start(ipc);
    }

    /// <summary>
    /// Run an mpv input command, such as <c>Command("loadfile", path)</c> or <c>Command("seek", 30, "absolute")</c>.
    /// </summary>
    public void Command(params object[] command) => Send(new { command });

    public void SetProperty(string name, object value) => Command("set_property", name, value);

    /// <summary>
    /// Get <see cref="PropertyChanged"/> calls for a property, starting with its current value.
    /// </summary>
    public void Observe(string property) => Command("observe_property", Interlocked.Increment(ref observed), property);

    public void Dispose() {
        Stream? connection = Interlocked.Exchange(ref ipc, null);
        try {
            if (connection != null && !process.HasExited) {
                Write(connection, new { command = new[] { "quit" } });
                if (!process.WaitForExit(2000)) {
                    process.Kill();
                }
            } else if (!process.HasExited) {
                process.Kill();
            }
        } catch (Exception e) when (e is IOException or InvalidOperationException) {
            // Already gone
        }
        connection?.Dispose();
        process.Dispose();
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) {
            File.Delete(ipcPath);
        }
    }

    /// <summary>
    /// mpv creates its IPC endpoint shortly after launch, so connecting is retried until it exists.
    /// </summary>
    Stream Connect() {
        Stopwatch waited = Stopwatch.StartNew();
        while (true) {
            if (process.HasExited) {
                throw new IOException($"mpv exited with code {process.ExitCode} before it could be controlled.");
            }
            try {
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) {
                    NamedPipeClientStream pipe = new(".", Path.GetFileName(ipcPath), PipeDirection.InOut);
                    pipe.Connect(connectAttempt);
                    return pipe;
                }
                Socket socket = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try {
                    socket.Connect(new UnixDomainSocketEndPoint(ipcPath));
                    return new NetworkStream(socket, true);
                } catch {
                    socket.Dispose();
                    throw;
                }
            } catch (Exception e) when (e is SocketException or TimeoutException or IOException) {
                if (waited.Elapsed > connectTimeout) {
                    throw new IOException("mpv did not open its control connection.", e);
                }
                Thread.Sleep(connectAttempt);
            }
        }
    }

    void Send(object message) {
        Stream? connection = ipc;
        if (connection == null) {
            return;
        }
        try {
            Write(connection, message);
        } catch (Exception e) when (e is IOException or ObjectDisposedException) {
            // mpv is gone, which Exited reports
        }
    }

    void Write(Stream connection, object message) {
        byte[] line = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message) + "\n");
        lock (writeLock) {
            connection.Write(line);
            connection.Flush();
        }
    }

    void ReadEvents(object? connection) {
        try {
            using StreamReader reader = new((Stream)connection!, Encoding.UTF8);
            while (reader.ReadLine() is string line) {
                using JsonDocument message = JsonDocument.Parse(line);
                JsonElement root = message.RootElement;
                if (!root.TryGetProperty("event", out JsonElement type)) {
                    continue; // A command reply
                }
                switch (type.GetString()) {
                    case "property-change":
                        // Unavailable properties come without data
                        JsonElement value = root.TryGetProperty("data", out JsonElement data) ? data.Clone() : default;
                        PropertyChanged?.Invoke(root.GetProperty("name").GetString()!, value);
                        break;
                    case "end-file":
                        FileEnded?.Invoke(root.TryGetProperty("reason", out JsonElement reason) ? reason.GetString() ?? "" : "");
                        break;
                }
            }
        } catch (Exception e) when (e is IOException or ObjectDisposedException or JsonException) {
            // The connection closed with mpv
        }
    }

    void Warn(string? line) {
        if (!string.IsNullOrWhiteSpace(line)) {
            Warned?.Invoke(line);
        }
    }

    const int connectAttempt = 50;
    static readonly TimeSpan connectTimeout = TimeSpan.FromSeconds(10);
}
