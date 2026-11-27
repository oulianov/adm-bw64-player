using System.Diagnostics;

using Cavern.Format;

namespace AdmBw64Player;

/// <summary>
/// The mix an ADM file was made from, held in memory as stereo at the ADM's sample rate,
/// so both can be played on the same timeline and compared.
/// </summary>
public sealed class OriginalTrack {
    public const int Channels = 2;

    /// <summary>
    /// Length in samples per channel.
    /// </summary>
    public long Length => samples.Length / Channels;

    readonly float[] samples;

    /// <param name="interleavedStereo">Left and right samples, alternating</param>
    public OriginalTrack(float[] interleavedStereo) => samples = interleavedStereo;

    /// <summary>
    /// Decode any audio file mpv can play, resampled to <paramref name="sampleRate"/> and mixed to stereo.
    /// </summary>
    /// <param name="mpvExecutable">The same mpv binary that plays the audio, used here as a plain decoder</param>
    /// <param name="path">The file to decode</param>
    /// <param name="sampleRate">Sample rate of the ADM file the track is compared with</param>
    public static OriginalTrack Decode(string mpvExecutable, string path, int sampleRate) {
        string decoded = Path.Combine(Path.GetTempPath(), $"admbw64-player-original-{Guid.NewGuid():N}.wav");
        try {
            ProcessStartInfo start = new(mpvExecutable) {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                CreateNoWindow = true
            };
            string[] arguments = [
                "--no-config",
                "--no-video",
                "--input-terminal=no",
                "--msg-level=all=error",
                "--ao=pcm", // Writes the decoded audio to a file as fast as it decodes
                "--ao-pcm-file=" + decoded,
                "--audio-format=float",
                "--audio-samplerate=" + sampleRate,
                "--audio-channels=stereo",
                "--",
                path
            ];
            foreach (string argument in arguments) {
                start.ArgumentList.Add(argument);
            }

            using Process mpv = Process.Start(start)!;
            Task<string> errors = mpv.StandardError.ReadToEndAsync(), output = mpv.StandardOutput.ReadToEndAsync();
            mpv.WaitForExit();
            if (mpv.ExitCode != 0 || !File.Exists(decoded)) {
                string reason = (errors.Result + output.Result).Trim();
                throw new IOException(reason.Length != 0 ? reason : $"mpv could not decode it (exit code {mpv.ExitCode}).");
            }

            using AudioReader reader = AudioReader.Open(decoded);
            reader.ReadHeader();
            if (reader.ChannelCount != Channels) {
                throw new IOException($"mpv decoded {reader.ChannelCount} channels where stereo was expected.");
            }
            float[] samples = new float[reader.Length * Channels];
            reader.ReadBlock(samples, 0, samples.LongLength);
            return new OriginalTrack(samples);
        } finally {
            File.Delete(decoded);
        }
    }

    /// <summary>
    /// Get the part of the track that falls into a sample range, as interleaved stereo.
    /// </summary>
    /// <param name="start">First sample of the range</param>
    /// <param name="frames">Length of the range in frames</param>
    /// <param name="offset">How many frames into the range the returned audio starts</param>
    public ReadOnlySpan<float> Slice(long start, int frames, out int offset) {
        long from = Math.Clamp(start, 0, Length), to = Math.Clamp(start + frames, 0, Length);
        offset = (int)(from - start);
        return samples.AsSpan((int)(from * Channels), (int)((to - from) * Channels));
    }
}
