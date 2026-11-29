// Port of libear src/direct_speakers/gain_calculator_direct_speakers.hpp and gain_calculator_direct_speakers.cpp.
using System.Text.RegularExpressions;

namespace AdmBw64Player.Ear;

/// <summary>
/// Calculates the gains that send a DirectSpeakers (bed) channel to the loudspeakers of a layout.
/// </summary>
/// <param name="layout">The layout to render to, which may have LFE channels.</param>
public sealed class GainCalculatorDirectSpeakers(EarLayout layout) {
    readonly PointSourcePanner pointSourcePanner = PointSourcePanner.Configure(layout.WithoutLfe);
    readonly Vec3[] positions = [.. layout.Channels.Select(channel => channel.Position.ToCartesian())];

    static readonly Dictionary<string, string> substitutions = new() {
        ["LFE"] = "LFE1", ["LFEL"] = "LFE1", ["LFER"] = "LFE2",
    };

    static readonly Regex speakerUrn = new("^urn:itu:bs:2051:[0-9]+:speaker:(.*)$", RegexOptions.CultureInvariant);

    /// <summary>
    /// The BS.2051 name in a speaker label, which may be a URN or another name of an LFE channel.
    /// </summary>
    static string NominalSpeakerLabel(string label) {
        if (substitutions.TryGetValue(label, out string? substitution)) {
            return substitution;
        }
        Match match = speakerUrn.Match(label);
        return match.Success ? match.Groups[1].Value : label;
    }

    static bool IsLfeChannel(DirectSpeakersTypeMetadata metadata) =>
        metadata.LowPass <= 200 && metadata.HighPass == null ||
        metadata.SpeakerLabels.Any(label => NominalSpeakerLabel(label) is "LFE1" or "LFE2");

    /// <summary>
    /// The channel of the right kind that is within the bounds of the position and closest to it,
    /// or -1 when there is none or the two closest are as close as each other.
    /// </summary>
    int FindChannelWithinBounds(PolarSpeakerPosition position, bool isLfe, double tolerance) {
        Vec3 target = Geometry.Cart(position.Azimuth, position.Elevation, position.Distance);
        double azimuthMin = position.AzimuthMin ?? position.Azimuth, azimuthMax = position.AzimuthMax ?? position.Azimuth,
            elevationMin = position.ElevationMin ?? position.Elevation,
            elevationMax = position.ElevationMax ?? position.Elevation,
            distanceMin = position.DistanceMin ?? position.Distance, distanceMax = position.DistanceMax ?? position.Distance;

        int closest = -1;
        double closestDistance = double.PositiveInfinity, nextDistance = double.PositiveInfinity;
        for (int i = 0; i < layout.Channels.Count; i++) {
            EarChannel channel = layout.Channels[i];
            PolarPosition nominal = channel.NominalPosition;
            if (channel.IsLfe != isLfe ||
                !(GainsGeometry.InsideAngleRange(nominal.Azimuth, azimuthMin, azimuthMax, tolerance) ||
                    Math.Abs(nominal.Elevation) >= 90 - tolerance) ||
                !(nominal.Elevation > elevationMin - tolerance && nominal.Elevation < elevationMax + tolerance) ||
                !(nominal.Distance > distanceMin - tolerance && nominal.Distance < distanceMax + tolerance)) {
                continue;
            }
            double distance = (positions[i] - target).Norm;
            if (distance < closestDistance) {
                nextDistance = closestDistance;
                closestDistance = distance;
                closest = i;
            } else if (distance < nextDistance) {
                nextDistance = distance;
            }
        }
        return Math.Abs(closestDistance - nextDistance) > tolerance ? closest : -1;
    }

    /// <summary>
    /// Calculate the gains of a bed channel.
    /// </summary>
    /// <param name="metadata">The channel's metadata.</param>
    /// <param name="gains">One gain per channel of the layout, overwritten.</param>
    public void Calculate(DirectSpeakersTypeMetadata metadata, Span<double> gains) {
        if (metadata.AudioPackFormatId != null && metadata.SpeakerLabels.Count == 0) {
            throw new ArgumentException("A common definitions audioPackFormatID needs the speakerLabels " +
                "of the common definitions.", nameof(metadata));
        }
        if (gains.Length != layout.Channels.Count) {
            throw new ArgumentException("There must be one gain per channel of the layout.", nameof(gains));
        }

        const double tolerance = 1e-5;
        bool isLfe = IsLfeChannel(metadata);
        gains.Clear();

        // A channel of a common definitions pack follows the first downmix rule that applies
        if (metadata.AudioPackFormatId != null &&
            MappingRules.ItuPacks.TryGetValue(metadata.AudioPackFormatId, out string? inputLayout)) {
            string label = NominalSpeakerLabel(metadata.SpeakerLabels[0]);
            foreach (MappingRule rule in MappingRules.Rules) {
                if (rule.SpeakerLabel == label &&
                    (rule.InputLayouts.Length == 0 || rule.InputLayouts.Contains(inputLayout)) &&
                    (rule.OutputLayouts.Length == 0 || rule.OutputLayouts.Contains(layout.Name)) &&
                    rule.Gains.All(gain => layout.IndexOf(gain.Channel) >= 0)) {
                    foreach ((string channel, double gain) in rule.Gains) {
                        gains[layout.IndexOf(channel)] = gain;
                    }
                    return;
                }
            }
        }

        // Otherwise it goes to the loudspeaker of the same kind named by one of its labels, earlier labels first
        foreach (string speakerLabel in metadata.SpeakerLabels) {
            int index = layout.IndexOf(NominalSpeakerLabel(speakerLabel));
            if (index >= 0 && layout.Channels[index].IsLfe == isLfe) {
                gains[index] = 1;
                return;
            }
        }

        // The Cartesian form is converted the way objects are, which libear leaves to its caller
        PolarSpeakerPosition position;
        if (metadata.Cartesian is CartesianSpeakerPosition cartesian) {
            PolarPosition converted = Conversion.PointCartToPolar(new(cartesian.X, cartesian.Y, cartesian.Z));
            position = new(converted.Azimuth, converted.Elevation, converted.Distance);
        } else {
            position = metadata.Polar ?? new();
        }

        // Otherwise to the closest loudspeaker of the same kind within the bounds of its position
        int withinBounds = FindChannelWithinBounds(position, isLfe, tolerance);
        if (withinBounds >= 0) {
            gains[withinBounds] = 1;
            return;
        }

        // Otherwise LFE goes to the first LFE loudspeaker, and anything else is panned
        if (isLfe) {
            int index = layout.IndexOf("LFE1");
            if (index >= 0) {
                gains[index] = 1;
            }
            return;
        }
        double[] panned = pointSourcePanner.Handle(Geometry.Cart(position.Azimuth, position.Elevation, position.Distance)) ??
            throw new InvalidOperationException("No panning region handles the position of the channel.");
        for (int i = 0, next = 0; i < gains.Length; i++) {
            if (!layout.Channels[i].IsLfe) {
                gains[i] = panned[next++];
            }
        }
    }
}
