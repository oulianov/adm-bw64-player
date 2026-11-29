// Port of libear src/common/point_source_panner.hpp and src/common/point_source_panner.cpp.
namespace AdmBw64Player.Ear;

/// <summary>
/// A part of the sphere around the listener, like a triangle of loudspeakers, that can pan positions inside it.
/// </summary>
abstract class RegionHandler(int[] outputChannels, Vec3[] positions) {
    /// <summary>
    /// The channel each gain returned by <see cref="Handle"/> is for.
    /// </summary>
    public int[] OutputChannels { get; } = outputChannels;

    protected Vec3[] Positions { get; } = positions;

    /// <summary>
    /// Gains of the region's loudspeakers for a position, or null when the position is outside the region.
    /// </summary>
    public abstract double[]? Handle(Vec3 position);

    /// <summary>
    /// The gains of <see cref="Handle"/> placed in a vector of all channels.
    /// </summary>
    public double[]? HandleRemap(Vec3 position, int numberOfChannels) {
        if (Handle(position) is not double[] gains) {
            return null;
        }
        double[] result = new double[numberOfChannels];
        for (int i = 0; i < gains.Length; i++) {
            result[OutputChannels[i]] = gains[i];
        }
        return result;
    }

    /// <summary>
    /// Scale gains to a power of 1.
    /// </summary>
    public static void Normalize(double[] gains) {
        double sum = 0;
        foreach (double gain in gains) {
            sum += gain * gain;
        }
        double norm = Math.Sqrt(sum);
        for (int i = 0; i < gains.Length; i++) {
            gains[i] /= norm;
        }
    }
}

/// <summary>
/// Three loudspeakers panned between with VBAP. The gains are positive, have a norm of 1,
/// and the loudspeaker positions weighted by them point at the panned position.
/// </summary>
sealed class Triplet : RegionHandler {
    // Columns of the inverse of the matrix that has the loudspeaker positions as rows
    readonly Vec3 basis0, basis1, basis2;

    public Triplet(int[] outputChannels, Vec3[] positions) : base(outputChannels, positions) {
        double determinant = Vec3.Dot(positions[0], Vec3.Cross(positions[1], positions[2]));
        basis0 = Vec3.Cross(positions[1], positions[2]) / determinant;
        basis1 = Vec3.Cross(positions[2], positions[0]) / determinant;
        basis2 = Vec3.Cross(positions[0], positions[1]) / determinant;
    }

    public override double[]? Handle(Vec3 position) {
        double[] gains = [Vec3.Dot(position, basis0), Vec3.Dot(position, basis1), Vec3.Dot(position, basis2)];
        const double epsilon = -1e-11;
        if (gains[0] < epsilon || gains[1] < epsilon || gains[2] < epsilon) {
            return null;
        }
        Normalize(gains);
        for (int i = 0; i < 3; i++) {
            gains[i] = Math.Clamp(gains[i], 0, 1);
        }
        return gains;
    }
}

/// <summary>
/// A ring of loudspeakers around a virtual loudspeaker at their centre. Positions are panned in the triangles
/// between the virtual loudspeaker and each edge of the ring, then the virtual loudspeaker's gain is
/// shared between the real ones.
/// </summary>
sealed class VirtualNgon : RegionHandler {
    // How much of the virtual loudspeaker's gain goes to each real one
    readonly double[] downmix;
    readonly Triplet[] regions;

    public VirtualNgon(int[] outputChannels, Vec3[] positions, Vec3 centrePosition, double[] centreDownmix) :
        base(outputChannels, positions) {
        downmix = centreDownmix;
        int n = outputChannels.Length;
        int[] order = GainsGeometry.NgonVertexOrder(positions);
        regions = new Triplet[n];
        for (int i = 0; i < n; i++) {
            int a = order[i], b = order[(i + 1) % n];
            regions[i] = new([a, b, n], [positions[a], positions[b], centrePosition]);
        }
    }

    public override double[]? Handle(Vec3 position) {
        int n = downmix.Length;
        foreach (Triplet region in regions) {
            if (region.HandleRemap(position, n + 1) is double[] withCentre) {
                double[] gains = new double[n];
                for (int i = 0; i < n; i++) {
                    gains[i] = withCentre[i] + downmix[i] * withCentre[n];
                }
                Normalize(gains);
                return gains;
            }
        }
        return null;
    }
}

/// <summary>
/// Four loudspeakers forming a quadrilateral, panned between by finding where the position is
/// along both pairs of opposite edges.
/// </summary>
sealed class QuadRegion : RegionHandler {
    readonly int[] order;
    readonly Vec3[] polyBasisX, polyBasisY;

    public QuadRegion(int[] outputChannels, Vec3[] positions) : base(outputChannels, positions) {
        order = GainsGeometry.NgonVertexOrder(positions);
        Vec3 a = positions[order[0]], b = positions[order[1]], c = positions[order[2]], d = positions[order[3]];
        polyBasisX = PolyBasis(a, b, c, d);
        polyBasisY = PolyBasis(b, c, d, a);
    }

    // The quadratic whose root is how far the position is from edge a-d to edge b-c; one vector per coefficient
    static Vec3[] PolyBasis(Vec3 a, Vec3 b, Vec3 c, Vec3 d) => [
        Vec3.Cross(b - a, c - d),
        Vec3.Cross(a, c - d) + Vec3.Cross(b - a, d),
        Vec3.Cross(a, d),
    ];

    public override double[]? Handle(Vec3 position) {
        if (Pan(position, polyBasisX) is not double x || Pan(position, polyBasisY) is not double y) {
            return null;
        }

        double[] gains = new double[4];
        gains[order[0]] = (1 - x) * (1 - y);
        gains[order[1]] = x * (1 - y);
        gains[order[2]] = x * y;
        gains[order[3]] = (1 - x) * y;

        // The other side of the sphere also has a solution, which points away from the position
        Vec3 panned = default;
        for (int i = 0; i < 4; i++) {
            panned += gains[i] * Positions[i];
        }
        if (Vec3.Dot(panned, position) <= 0) {
            return null;
        }
        Normalize(gains);
        return gains;
    }

    static double? Pan(Vec3 position, Vec3[] polyBasis) {
        const double epsilon = 1e-10;
        double a = Vec3.Dot(polyBasis[0], position), b = Vec3.Dot(polyBasis[1], position),
            c = Vec3.Dot(polyBasis[2], position);

        // The first real root of a x² + b x + c that is between 0 and 1
        static double? InRange(double root) => -epsilon < root && root < 1 + epsilon ? Math.Clamp(root, 0, 1) : null;
        if (Math.Abs(c) < epsilon) {
            return 0;
        }
        if (Math.Abs(a) < epsilon) {
            return InRange(-c / b);
        }
        double discriminant = b * b - 4 * a * c;
        if (discriminant > epsilon) {
            return InRange((-b + Math.Sqrt(discriminant)) / (2 * a)) ?? InRange((-b - Math.Sqrt(discriminant)) / (2 * a));
        }
        if (discriminant > -epsilon) {
            return InRange(-b / (2 * a));
        }
        return null;
    }
}

/// <summary>
/// Pans for two loudspeakers by panning for 5.0 and downmixing, as BS.2127 asks for stereo.
/// </summary>
sealed class StereoPannerDownmix(int[] outputChannels, Vec3[] positions) : RegionHandler(outputChannels, positions) {
    readonly PointSourcePanner panner = PointSourcePanner.ConfigureFull(Bs2051.Get("0+5+0").WithoutLfe);

    public override double[]? Handle(Vec3 position) {
        // Front left, front right, centre, left surround, right surround
        if (panner.Handle(position) is not double[] surround) {
            return null;
        }
        double[] gains = [
            surround[0] + Math.Sqrt(3) / 3 * surround[2] + Math.Sqrt(0.5) * surround[3],
            surround[1] + Math.Sqrt(3) / 3 * surround[2] + Math.Sqrt(0.5) * surround[4],
        ];
        Normalize(gains);

        // The level falls from 0 dB for sounds at the front to -3 dB for sounds at the back
        double front = Math.Max(surround[0], Math.Max(surround[1], surround[2]));
        double back = Math.Max(surround[3], surround[4]);
        double level = Math.Pow(0.5, 0.5 * back / (front + back));
        gains[0] *= level;
        gains[1] *= level;
        return gains;
    }
}

/// <summary>
/// Calculates the gains that place a sound at one point of the sphere around the listener,
/// for the loudspeakers of a layout.
/// </summary>
public sealed class PointSourcePanner {
    readonly RegionHandler[] regions;

    // The layout channel that each channel of the regions is mixed into (the regions also pan over
    // the extra loudspeakers added to fill the layout), or null when the regions pan over the layout itself
    readonly int[]? downmix;

    PointSourcePanner(RegionHandler[] regionHandlers, int[]? channelDownmix, int numberOfOutputs) {
        regions = regionHandlers;
        downmix = channelDownmix;
        NumberOfOutputs = numberOfOutputs;
        if (downmix != null && downmix.Length <= regions.Max(region => region.OutputChannels.Max())) {
            throw new InvalidOperationException("The panning regions use more channels than there are to downmix.");
        }
    }

    /// <summary>
    /// Number of gains <see cref="Handle"/> returns, one per channel of the layout.
    /// </summary>
    public int NumberOfOutputs { get; }

    /// <summary>
    /// Make a panner for a layout that has no LFE channels.
    /// </summary>
    public static PointSourcePanner Configure(EarLayout layout) {
        if (layout.Channels.Any(channel => channel.IsLfe)) {
            throw new ArgumentException("The layout of a point source panner must not have LFE channels.", nameof(layout));
        }
        CheckScreenSpeakers(layout);
        return layout.Name == "0+2+0" ? ConfigureStereo(layout) : ConfigureFull(layout);
    }

    /// <summary>
    /// Gains for a sound in the direction of <paramref name="position"/>, one per channel of the layout,
    /// or null when no region handles the position.
    /// </summary>
    public double[]? Handle(Vec3 position) {
        foreach (RegionHandler region in regions) {
            if (region.HandleRemap(position, downmix?.Length ?? NumberOfOutputs) is not double[] gains) {
                continue;
            }
            if (downmix == null) {
                return gains;
            }

            // Mix the extra loudspeakers into the real ones and bring the power back to 1
            double[] mixed = new double[NumberOfOutputs];
            for (int i = 0; i < gains.Length; i++) {
                mixed[downmix[i]] += gains[i];
            }
            RegionHandler.Normalize(mixed);
            return mixed;
        }
        return null;
    }

    static void CheckScreenSpeakers(EarLayout layout) {
        foreach (EarChannel channel in layout.Channels) {
            if (channel.Name is "M+SC" or "M-SC") {
                double azimuth = Math.Abs(channel.Position.Azimuth);
                if (!(5 <= azimuth && azimuth < 25 || 35 <= azimuth && azimuth < 60)) {
                    throw new ArgumentException("M+SC or M-SC has an azimuth outside the allowed ranges of " +
                        "5 to 25 and 35 to 60 degrees.", nameof(layout));
                }
                if (azimuth > 25) {
                    throw new NotSupportedException("M+SC and M-SC wider than 25 degrees are not supported.");
                }
            }
        }
    }

    static PointSourcePanner ConfigureStereo(EarLayout layout) {
        int left = layout.IndexOf("M+030"), right = layout.IndexOf("M-030");
        StereoPannerDownmix region = new([left, right],
            [layout.Channels[left].Position.ToCartesian(), layout.Channels[right].Position.ToCartesian()]);
        return new([region], null, Math.Max(left, right) + 1);
    }

    /// <summary>
    /// The loudspeakers added above and below those of the middle layer where the upper or lower layer
    /// has none, so that sounds there are panned to the middle layer and not across the gap.
    /// Each has the index of the middle layer channel its output goes to.
    /// </summary>
    static List<(PolarPosition Real, PolarPosition Nominal, int Target)> ExtraPosVerticalNominal(EarLayout layout) {
        List<(PolarPosition, PolarPosition, int)> extra = [];
        EarChannel[] middle = [.. layout.Channels.Where(channel => channel.NominalPosition.Elevation is >= -10 and <= 10)];

        ReadOnlySpan<(double Nominal, double Lower, double Upper)> layers = [(-30, -70, -10), (30, 10, 70)];
        foreach ((double nominal, double lower, double upper) in layers) {
            EarChannel[] layer = [.. layout.Channels.Where(channel =>
                lower <= channel.NominalPosition.Elevation && channel.NominalPosition.Elevation <= upper)];

            // A middle loudspeaker gets a copy in this layer when it is further round than the layer reaches,
            // with some room so sounds moving sideways do not suddenly move up or down.
            // A layer without loudspeakers gets a copy of every middle loudspeaker.
            double azimuthLimit = 0, realElevation = nominal;
            if (layer.Length != 0) {
                azimuthLimit = layer.Max(channel => Math.Abs(channel.NominalPosition.Azimuth)) + 40;
                realElevation = layer.Average(channel => channel.Position.Elevation);
            }

            const double epsilon = 1e-5;
            foreach (EarChannel channel in middle) {
                if (Math.Abs(channel.Position.Azimuth) >= azimuthLimit - epsilon) {
                    extra.Add((new(channel.Position.Azimuth, realElevation),
                        new(channel.NominalPosition.Azimuth, nominal), layout.IndexOf(channel.Name)));
                }
            }
        }
        return extra;
    }

    internal static PointSourcePanner ConfigureFull(EarLayout layout) {
        int channels = layout.Channels.Count;
        List<(PolarPosition Real, PolarPosition Nominal, int Target)> extra = ExtraPosVerticalNominal(layout);

        // The positions panned over: real loudspeakers, extra loudspeakers, then virtual ones
        List<Vec3> real = [], nominal = [];
        int[] downmix = new int[channels + extra.Count];
        for (int i = 0; i < channels; i++) {
            EarChannel channel = layout.Channels[i];
            real.Add(Geometry.Cart(channel.Position.Azimuth, channel.Position.Elevation));
            nominal.Add(Geometry.Cart(channel.NominalPosition.Azimuth, channel.NominalPosition.Elevation));
            downmix[i] = i;
        }
        for (int i = 0; i < extra.Count; i++) {
            real.Add(Geometry.Cart(extra[i].Real.Azimuth, extra[i].Real.Elevation));
            nominal.Add(Geometry.Cart(extra[i].Nominal.Azimuth, extra[i].Nominal.Elevation));
            downmix[channels + i] = extra[i].Target;
        }

        // Virtual loudspeakers below and above become the centres of rings. None is added above when the layout
        // has a loudspeaker that may be right overhead, as the gains would jump around it.
        List<int> virtualVertices = [real.Count];
        real.Add(new(0, 0, -1));
        nominal.Add(new(0, 0, -1));
        if (layout.IndexOf("T+000") < 0 && layout.IndexOf("UH+180") < 0) {
            virtualVertices.Add(real.Count);
            real.Add(new(0, 0, 1));
            nominal.Add(new(0, 0, 1));
        }

        int[][] facets = Facets.ByLayout.TryGetValue(layout.Name, out int[][]? known) ? known :
            ConvexHull.Facets([.. nominal]);

        List<RegionHandler> regions = [];
        foreach (int virtualVertex in virtualVertices) {
            SortedSet<int> ring = [];
            foreach (int[] facet in facets) {
                if (facet.Contains(virtualVertex)) {
                    ring.UnionWith(facet);
                }
            }
            ring.Remove(virtualVertex);
            if (ring.Overlaps(virtualVertices)) {
                throw new InvalidOperationException("The virtual loudspeakers of the layout touch each other.");
            }

            int[] ringChannels = [.. ring];
            double[] centreDownmix = new double[ringChannels.Length];
            Array.Fill(centreDownmix, 1 / Math.Sqrt(ringChannels.Length));
            regions.Add(new VirtualNgon(ringChannels, [.. ringChannels.Select(vertex => real[vertex])],
                real[virtualVertex], centreDownmix));
        }
        foreach (int[] facet in facets) {
            if (facet.Any(virtualVertices.Contains)) {
                continue;
            }
            Vec3[] positions = [.. facet.Select(vertex => real[vertex])];
            regions.Add(facet.Length switch {
                3 => new Triplet(facet, positions),
                4 => new QuadRegion(facet, positions),
                _ => throw new NotSupportedException("Facets with more than 4 loudspeakers are not supported.")
            });
        }
        return new([.. regions], downmix, channels);
    }
}
