using AdmBw64Player.Ear;

namespace AdmBw64Player.Apap;

/// <summary>
/// The loudspeakers the unit thinks in. A preset moves each of them to a virtual loudspeaker of its own, and every
/// sound that is not one of them is moved along: a direction between three standard loudspeakers goes to the same
/// place between their three virtual ones, and takes its gain and direct-to-room adjustment from them the same way.
/// Measured on the unit with one source on a 5 degree grid of directions under two presets.
/// </summary>
sealed class ApapLayout {
    // Channel labels of Core Audio (CoreAudioBaseTypes.h)
    public const int Left = 1, Right = 2, Center = 3, Lfe = 4, LeftSurround = 5, RightSurround = 6, RearSurroundLeft = 33,
        RearSurroundRight = 34, VerticalHeightLeft = 13, VerticalHeightRight = 15, LeftTopRear = 52, RightTopRear = 54, CenterBottom = 59;

    /// <summary>
    /// The label presets give what is at the listener's head ("head" as a four-character code).
    /// </summary>
    public const int HeadLabel = 0x68656164;

    // Where the unit takes each loudspeaker to be before a preset moves it: azimuth to the right and elevation, in
    // degrees (measured: the directions that land exactly on a preset's virtual loudspeakers). The order matters where
    // four of them lie in one plane: such a face is split from its first corner in this list to the corner across,
    // which gives the split measured on the unit (top right front to top left rear, left rear to top right rear).
    static readonly (int Label, double Azimuth, double Elevation)[] standard = [
        (Center, 0, 0), (Left, -30, 0), (Right, 30, 0), (LeftSurround, -110, 0), (RightSurround, 110, 0),
        (RearSurroundLeft, -150, 0), (RearSurroundRight, 150, 0), (VerticalHeightRight, 45, 45), (VerticalHeightLeft, -45, 45),
        (LeftTopRear, -135, 45), (RightTopRear, 135, 45), (CenterBottom, 0, -90),
    ];

    /// <summary>
    /// What the unit applies to a sound at the listener's head when the preset does not say: the mean over its
    /// loudspeakers and one more at full level (measured under three presets: the mean is over 13, with 11 of the bed).
    /// </summary>
    public ChannelOverride Head => new(default, (gains.Sum() + 1) / (gains.Length + 1), directToRoom.Sum() / (directToRoom.Length + 1), 0);

    /// <summary>
    /// Where the unit takes the top side loudspeakers of a 7.1.2 bed to be, which presets do not move (measured).
    /// </summary>
    public const double TopSideAzimuth = 90, TopSideElevation = 45;

    readonly Vec3[] moved;
    readonly double[] gains, directToRoom;
    // Three loudspeakers per triangle, and the inverse of the matrix of their standard directions
    readonly int[] triangles;
    readonly double[] inverses;

    public ApapLayout(IReadOnlyDictionary<int, ChannelOverride> overrides) {
        Vec3[] positions = [.. standard.Select(speaker => Direction(speaker.Azimuth, speaker.Elevation))];
        moved = new Vec3[positions.Length];
        gains = new double[positions.Length];
        directToRoom = new double[positions.Length];
        for (int i = 0; i < positions.Length; i++) {
            // A loudspeaker the preset does not mention stays where it is, at full level
            bool found = overrides.TryGetValue(standard[i].Label, out ChannelOverride channel);
            moved[i] = found ? channel.Direction : positions[i];
            gains[i] = found ? channel.Gain : 1;
            directToRoom[i] = found ? channel.DirectToRoom : 0;
        }

        List<int> corners = [];
        foreach (int[] facet in ConvexHull.Facets(positions)) {
            // The corners in order around the face, starting from the first of the list
            Vec3 centre = default;
            foreach (int corner in facet) {
                centre += positions[corner];
            }
            centre = centre.Normalized;
            Vec3 along = (positions[facet[0]] - centre * Vec3.Dot(positions[facet[0]], centre)).Normalized, across = Vec3.Cross(centre, along);
            int[] around = [.. facet.OrderBy(corner => {
                double angle = Math.Atan2(Vec3.Dot(positions[corner], across), Vec3.Dot(positions[corner], along));
                return angle < -1e-9 ? angle + 2 * Math.PI : angle;
            })];
            for (int i = 1; i + 1 < around.Length; i++) {
                corners.AddRange([around[0], around[i], around[i + 1]]);
            }
        }
        triangles = [.. corners];
        inverses = new double[triangles.Length * 3];
        for (int t = 0; t < triangles.Length / 3; t++) {
            Invert(positions[triangles[t * 3]], positions[triangles[t * 3 + 1]], positions[triangles[t * 3 + 2]], inverses.AsSpan(t * 9, 9));
        }
    }

    /// <summary>
    /// Where a direction is rendered from, with the gain and the direct-to-room adjustment in dB that apply there.
    /// </summary>
    /// <param name="direction">A unit vector, X right, Y front, Z up.</param>
    public void Move(Vec3 direction, out Vec3 movedDirection, out double gain, out double directToRoomAdjustment) {
        int best = 0;
        double bestLowest = double.NegativeInfinity;
        Span<double> weights = stackalloc double[3], bestWeights = stackalloc double[3];
        for (int t = 0; t < triangles.Length / 3; t++) {
            ReadOnlySpan<double> m = inverses.AsSpan(t * 9, 9);
            weights[0] = m[0] * direction.X + m[1] * direction.Y + m[2] * direction.Z;
            weights[1] = m[3] * direction.X + m[4] * direction.Y + m[5] * direction.Z;
            weights[2] = m[6] * direction.X + m[7] * direction.Y + m[8] * direction.Z;
            double lowest = Math.Min(weights[0], Math.Min(weights[1], weights[2]));
            if (lowest > bestLowest) {
                bestLowest = lowest;
                best = t;
                weights.CopyTo(bestWeights);
            }
        }

        double sum = 0;
        for (int i = 0; i < 3; i++) {
            bestWeights[i] = Math.Max(0, bestWeights[i]);
            sum += bestWeights[i];
        }
        Vec3 target = default;
        gain = 0;
        directToRoomAdjustment = 0;
        for (int i = 0; i < 3; i++) {
            int speaker = triangles[best * 3 + i];
            double weight = bestWeights[i] / sum;
            target += moved[speaker] * weight;
            gain += gains[speaker] * weight;
            directToRoomAdjustment += directToRoom[speaker] * weight;
        }
        double norm = target.Norm;
        movedDirection = norm > 1e-9 ? target / norm : direction;
    }

    /// <summary>
    /// The channel label of a bed channel by its BS.2051 loudspeaker label, like "M+030" or
    /// "urn:itu:bs:2051:0:speaker:M+030"; 0 for a loudspeaker the presets have no virtual loudspeaker for.
    /// </summary>
    public static int Label(string speakerLabel) => speakerLabel[(speakerLabel.LastIndexOf(':') + 1)..].ToUpperInvariant() switch {
        "M+030" => Left,
        "M-030" => Right,
        "M+000" => Center,
        // The side loudspeakers of a 7.1 bed and the surrounds of a 5.1 bed are the same two channels to the unit
        "M+090" or "M+110" => LeftSurround,
        "M-090" or "M-110" => RightSurround,
        "M+135" => RearSurroundLeft,
        "M-135" => RearSurroundRight,
        "U+030" or "U+045" => VerticalHeightLeft,
        "U-030" or "U-045" => VerticalHeightRight,
        "U+110" or "U+135" => LeftTopRear,
        "U-110" or "U-135" => RightTopRear,
        _ => 0
    };

    /// <summary>
    /// The unit vector (X right, Y front, Z up) for an azimuth to the right and an elevation, in degrees.
    /// </summary>
    public static Vec3 Direction(double azimuth, double elevation) {
        double az = azimuth * Math.PI / 180, el = elevation * Math.PI / 180;
        return new(Math.Sin(az) * Math.Cos(el), Math.Cos(az) * Math.Cos(el), Math.Sin(el));
    }

    /// <summary>
    /// The inverse of the matrix whose columns are three vectors, row by row: each row times a vector says how much
    /// of one of the three makes it up. False when the three lie in one plane through the origin.
    /// </summary>
    public static bool Invert(Vec3 a, Vec3 b, Vec3 c, Span<double> rows) {
        Vec3 bc = Vec3.Cross(b, c), ca = Vec3.Cross(c, a), ab = Vec3.Cross(a, b);
        double determinant = Vec3.Dot(a, bc);
        if (Math.Abs(determinant) < 1e-12) {
            return false;
        }
        (rows[0], rows[1], rows[2]) = (bc.X / determinant, bc.Y / determinant, bc.Z / determinant);
        (rows[3], rows[4], rows[5]) = (ca.X / determinant, ca.Y / determinant, ca.Z / determinant);
        (rows[6], rows[7], rows[8]) = (ab.X / determinant, ab.Y / determinant, ab.Z / determinant);
        return true;
    }
}
