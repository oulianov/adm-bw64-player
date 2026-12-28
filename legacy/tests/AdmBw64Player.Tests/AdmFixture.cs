using System.Numerics;

using Cavern;
using Cavern.Format;
using Cavern.Format.Environment;

namespace AdmBw64Player.Tests;

/// <summary>
/// A small ADM BWF written by Cavern itself: one object carrying a tone that travels
/// from the front left corner to the front right corner over the length of the file.
/// Optionally with a second object, a higher tone that stays at the front right corner.
/// </summary>
sealed class AdmFixture : IDisposable {
    public const int SampleRate = 48000;

    /// <summary>
    /// Length in samples per channel.
    /// </summary>
    public const int Length = 2 * SampleRate;

    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"admbw64-player-test-{Guid.NewGuid():N}.wav");

    public AdmFixture(bool secondObject = false) {
        float[] tone = new float[SampleRate], highTone = new float[SampleRate];
        for (int i = 0; i < tone.Length; i++) {
            tone[i] = .5f * MathF.Sin(2 * MathF.PI * 440 * i / SampleRate);
            highTone[i] = .5f * MathF.Sin(2 * MathF.PI * 880 * i / SampleRate);
        }

        Listener listener = new(false) {
            SampleRate = SampleRate,
            UpdateRate = updateRate
        };
        Source source = new() {
            Clip = new Clip(tone, 1, SampleRate),
            Loop = true,
            VolumeRolloff = Rolloffs.Disabled
        };
        listener.AttachSource(source);

        Vector3 left = new Vector3(-1, 0, 1) * Listener.EnvironmentSize,
            right = new Vector3(1, 0, 1) * Listener.EnvironmentSize;
        if (secondObject) {
            listener.AttachSource(new Source {
                Clip = new Clip(highTone, 1, SampleRate),
                Loop = true,
                VolumeRolloff = Rolloffs.Disabled,
                Position = right
            });
        }
        using BroadcastWaveFormatWriter writer = new(Path, listener, Length, BitDepth.Int24);
        for (int written = 0; written < Length; written += updateRate) {
            source.Position = Vector3.Lerp(left, right, written / (float)Length);
            writer.WriteNextFrame();
        }
    }

    public void Dispose() => File.Delete(Path);

    const int updateRate = 256;
}
