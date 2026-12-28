using System.Text.Json.Serialization;

namespace AdmBw64Player.Apap;

// The contents of apap.json, see FilterFiles. Angles are in degrees, azimuths positive to the right as the unit
// counts them; channel labels are Core Audio's. Impulse responses are in WAVE files next to it: two channels (left
// and right ear), the responses of a set one after the other, each Length frames long.

sealed class ApapFile {
    public const string CurrentFormat = "admbw64-player/apap/1";

    public required string Format { get; init; }
    public required int SampleRate { get; init; }
    public required ApapHeadFiltersFile HeadFilters { get; init; }
    public required ApapEarlyFile EarlyResponses { get; init; }
    public required ApapResponseFile LateReverb { get; init; }
    // Whether the preset has a room, and its direct-to-room ratio in dB
    public required bool Room { get; init; }
    public required double DirectToRoom { get; init; }
    public required double LfeLowPass { get; init; }
    // The bed's virtual loudspeakers the preset places
    public required ApapSpeakerFile[] Speakers { get; init; }
    // What applies to a sound at the head when the preset says (otherwise the unit's mean, see ApapLayout.Head)
    public ApapSpeakerFile? AtHead { get; init; }
    public required ApapDecorrelationFile ReverbSendDecorrelation { get; init; }
}

class ApapResponseFile {
    // Written before the properties of the kinds of response
    [JsonPropertyOrder(-1)]
    public required string File { get; init; }
    [JsonPropertyOrder(-1)]
    public required int Length { get; init; }
}

sealed class ApapHeadFiltersFile : ApapResponseFile {
    // Samples of lead-in of every filter, and the RMS power the set was stored with
    public required int ModelingDelay { get; init; }
    public required double DiffuseFieldPowerRms { get; init; }
    // [azimuth, elevation] of each filter of the file, in its order
    public required float[][] Directions { get; init; }
    // Three directions per triangle of the grid
    public required int[][] Triangles { get; init; }
}

sealed class ApapEarlyFile : ApapResponseFile {
    // Azimuth of each response of the file, in its order
    public required float[] Azimuths { get; init; }
}

sealed class ApapSpeakerFile {
    public required int Label { get; init; }
    public required double Azimuth { get; init; }
    public required double Elevation { get; init; }
    public required double Gain { get; init; }
    // Added to the preset's direct-to-room ratio, in dB
    public required double DirectToRoomAdjustment { get; init; }
    // In metres; 0 for what is at the head
    public required double Distance { get; init; }
}

sealed class ApapDecorrelationFile {
    public required double Coefficient { get; init; }
    // Per channel label, the delays in samples of the all-pass filters its reverb send goes through
    public required Dictionary<int, int[]> Delays { get; init; }
}
