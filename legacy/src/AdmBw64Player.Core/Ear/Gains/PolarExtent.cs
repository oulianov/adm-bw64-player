// Port of libear src/object_based/polar_extent.hpp, polar_extent.cpp, polar_extent_core.hpp and polar_extent_scalar.cpp.
namespace AdmBw64Player.Ear;

/// <summary>
/// Pans sounds that have a size (width, height and depth) by panning a spread of points on the sphere,
/// each weighted by how far inside the sound's shape it is. Sounds without a size are panned as points.
/// Unlike libear, which sums the points in single precision, everything is in double precision.
/// </summary>
sealed class PolarExtent {
    // Degrees over which the weight of points falls from 1 to 0 at the edge of the shape
    const double fadeWidth = 10;

    // Rows of points from the bottom to the top of the sphere, 5 degrees apart
    const int rows = 37;

    readonly PointSourcePanner panner;
    readonly Vec3[] points;

    // Gains of point p for loudspeaker s at [p * speakers + s]
    readonly double[] pointGains;
    readonly int speakers;
    readonly double[] spread, nearGains, farGains;

    // The weighting function set up for one shape: the basis that turns points to face the shape
    // (flipped so the shape is wider than tall), then the limits that map distances from its centre to weights
    Vec3 basisX, basisY, basisZ;
    bool isCircular;
    double circleTestX, circleTestY, rightCircleCentreX, rightCircleCentreY;
    double cosStartAngle, cosEndAngle, sinStartAngle, sinEndAngle, slope, intercept;

    public PolarExtent(PointSourcePanner pointSourcePanner) {
        panner = pointSourcePanner;
        speakers = panner.NumberOfOutputs;
        spread = new double[speakers];
        nearGains = new double[speakers];
        farGains = new double[speakers];

        // Points spread evenly over the sphere: each row has a number of points in proportion to its length
        List<Vec3> positions = [];
        for (int row = 0; row < rows; row++) {
            double elevation = -90 + row * (180.0 / (rows - 1));
            double radius = Math.Cos(elevation / GainsGeometry.Degrees);
            int count = Math.Max(1, (int)Math.Round(radius * 2 * (rows - 1), MidpointRounding.AwayFromZero));
            for (int i = 0; i < count; i++) {
                positions.Add(Geometry.Cart(i * (360.0 / count), elevation));
            }
        }
        points = [.. positions];

        pointGains = new double[points.Length * speakers];
        for (int p = 0; p < points.Length; p++) {
            double[] gains = panner.Handle(points[p]) ??
                throw new InvalidOperationException("No panning region handles a point of the extent panner.");
            gains.CopyTo(pointGains, p * speakers);
        }
    }

    /// <summary>
    /// Calculate the gains of a sound at a position (not normalised: its distance matters) with a size.
    /// </summary>
    /// <param name="gains">One gain per output of the point source panner, overwritten.</param>
    public void Handle(Vec3 position, double width, double height, double depth, Span<double> gains) {
        double distance = position.Norm;
        if (depth == 0) {
            CalcPvSpread(position, ExtentMod(width, distance), ExtentMod(height, distance), gains);
            return;
        }

        // A sound with depth is the mean of the sound at its near end and at its far end
        double near = Math.Max(0, distance - depth / 2), far = Math.Max(0, distance + depth / 2);
        CalcPvSpread(position, ExtentMod(width, near), ExtentMod(height, near), nearGains);
        CalcPvSpread(position, ExtentMod(width, far), ExtentMod(height, far), farGains);
        for (int i = 0; i < speakers; i++) {
            gains[i] = Math.Sqrt((nearGains[i] * nearGains[i] + farGains[i] * farGains[i]) / 2);
        }
    }

    /// <summary>
    /// The size in degrees a sound takes up when it is at a distance: all around the listener at the centre,
    /// the size it was given at distance 1, and smaller further away.
    /// </summary>
    static double ExtentMod(double extent, double distance) {
        const double minSize = 0.2;
        double size = GainsGeometry.Interp(extent, [0, 360], [minSize, 1]);
        double extentAtOne = 4 * Math.Atan2(size, 1) * GainsGeometry.Degrees;
        return GainsGeometry.Interp(4 * Math.Atan2(size, distance) * GainsGeometry.Degrees, [0, extentAtOne, 360],
            [0, extent, 360]);
    }

    void CalcPvSpread(Vec3 position, double width, double height, Span<double> gains) {
        // The shape is never smaller than the fade at its edge; smaller sounds are a mix of
        // the point source and the smallest shape
        double amountSpread = GainsGeometry.Interp(Math.Max(width, height), [0, fadeWidth], [0, 1]);
        double amountPoint = 1 - amountSpread;

        gains.Clear();
        if (amountPoint > 1e-10) {
            double[] point = panner.Handle(position) ??
                throw new InvalidOperationException("No panning region handles the position of the object.");
            for (int i = 0; i < speakers; i++) {
                gains[i] += amountPoint * point[i] * point[i];
            }
        }
        if (amountSpread > 1e-10) {
            SetupWeightingFunction(position, Math.Max(width, fadeWidth / 2), Math.Max(height, fadeWidth / 2));
            SumWeightedPoints();
            double sum = 0;
            foreach (double gain in spread) {
                sum += gain * gain;
            }
            for (int i = 0; i < speakers; i++) {
                gains[i] += amountSpread * spread[i] * spread[i] / sum;
            }
        }
        for (int i = 0; i < speakers; i++) {
            gains[i] = Math.Sqrt(gains[i]);
        }
    }

    void SetupWeightingFunction(Vec3 position, double width, double height) {
        width = width / GainsGeometry.Degrees / 2;
        height = height / GainsGeometry.Degrees / 2;

        // Axes that turn the points to face the position; a position at the centre faces the front,
        // and positions at the poles, where every azimuth is the same place, get azimuth 0
        double norm = position.Norm;
        Vec3 direction = norm < 1e-10 ? new(0, 1, 0) : position / norm;
        double azimuth = Geometry.Azimuth(direction), elevation = Geometry.Elevation(direction);
        if (Math.Abs(elevation) > 90 - 1e-5) {
            azimuth = 0;
        }
        Vec3[] axes = GainsGeometry.LocalCoordinateSystem(azimuth, elevation);

        // From here on the shape is wider than it is tall: a tall shape is turned onto its side
        if (height > width) {
            (width, height) = (height, width);
            axes = [axes[2], axes[1], -axes[0]];
        }
        (basisX, basisY, basisZ) = (axes[0], axes[1], axes[2]);

        // Widths from 90 to 180 degrees are stretched so that the ends of the shape meet at the back,
        // fully for shapes less than 45 degrees tall and not at all for shapes more than 90 degrees tall
        double widthFull = Math.PI + height;
        double widthMod = GainsGeometry.Interp(width, [0, Math.PI / 2, Math.PI], [0, Math.PI / 2, widthFull]);
        width = GainsGeometry.Interp(height, [0, Math.PI / 4, Math.PI / 2, Math.PI], [widthMod, widthMod, width, width]);

        // The shape is a straight band with half a circle on each end, or just a circle
        isCircular = width - height < 1e-6;
        double circlePosition = width - height;
        rightCircleCentreX = Math.Sin(circlePosition);
        rightCircleCentreY = Math.Cos(circlePosition);
        circleTestX = -Math.Cos(circlePosition);
        circleTestY = Math.Sin(circlePosition);

        // Weights fall from 1 at the edge of the shape to 0 a fade width outside it
        double startAngle = height, endAngle = height + fadeWidth / GainsGeometry.Degrees;
        cosStartAngle = startAngle < Math.PI ? Math.Cos(startAngle) : -1;
        cosEndAngle = endAngle < Math.PI ? Math.Cos(endAngle) : -(1 + 1e-6);
        sinStartAngle = startAngle < Math.PI / 2 ? Math.Sin(startAngle) : 1;
        sinEndAngle = endAngle < Math.PI / 2 ? Math.Sin(endAngle) : 1 + 1e-6;
        slope = 1 / (startAngle - endAngle);
        intercept = -slope * endAngle;
    }

    // Weight of a point from the cosine of its angle from the centre of a circle.
    // The cosine is kept in range, as rounding can take it just outside, which libear does not guard against.
    double WeightFromCos(double cos) => cos >= cosStartAngle ? 1 : cos <= cosEndAngle ? 0 :
        slope * Math.Acos(Math.Clamp(cos, -1, 1)) + intercept;

    // Weight of a point from the sine of its angle from the middle line of the band
    double WeightFromSin(double sin) => sin <= sinStartAngle ? 1 : sin >= sinEndAngle ? 0 :
        slope * Math.Asin(Math.Min(sin, 1)) + intercept;

    void SumWeightedPoints() {
        Array.Clear(spread);
        for (int p = 0; p < points.Length; p++) {
            Vec3 point = points[p];
            double weight;
            if (isCircular) {
                weight = WeightFromCos(Vec3.Dot(point, basisY));
            } else {
                // Both ends of the shape are the same, so the point is moved to the right half
                double x = Math.Abs(Vec3.Dot(point, basisX)), y = Vec3.Dot(point, basisY), z = Vec3.Dot(point, basisZ);
                bool inStraightPart = x * circleTestX + y * circleTestY >= 0;
                weight = inStraightPart ? WeightFromSin(Math.Abs(z)) :
                    WeightFromCos(x * rightCircleCentreX + y * rightCircleCentreY);
            }
            if (weight != 0) {
                ReadOnlySpan<double> gains = pointGains.AsSpan(p * speakers, speakers);
                for (int s = 0; s < speakers; s++) {
                    spread[s] += weight * gains[s];
                }
            }
        }
    }
}
