// Port of libear src/common/geom.hpp, src/common/geom.cpp and interp from src/common/helpers/eigen_helpers.hpp.
namespace AdmBw64Player.Ear;

/// <summary>
/// The geometry the gain calculators need on top of <see cref="Geometry"/>.
/// </summary>
static class GainsGeometry {
    public const double Degrees = 180 / Math.PI;

    /// <summary>
    /// The angle y moved by whole turns until it is in [x, x + 360).
    /// </summary>
    public static double RelativeAngle(double x, double y) {
        while (y - 360 >= x) {
            y -= 360;
        }
        while (y < x) {
            y += 360;
        }
        return y;
    }

    /// <summary>
    /// Whether the angle x is in the range that runs from start to end, end being clockwise from start.
    /// A range of (-180, 180) is every angle, while (-180, -180) is a single one.
    /// </summary>
    public static bool InsideAngleRange(double x, double start, double end, double tolerance = 0) {
        while (end - 360 > start) {
            end -= 360;
        }
        while (end < start) {
            end += 360;
        }
        double startTolerance = start - tolerance;
        while (x - 360 >= startTolerance) {
            x -= 360;
        }
        while (x < startTolerance) {
            x += 360;
        }
        return x <= end + tolerance;
    }

    /// <summary>
    /// The order that takes the corners of a convex, roughly flat polygon around its edge.
    /// </summary>
    public static int[] NgonVertexOrder(Vec3[] vertices) {
        Vec3 centre = default;
        foreach (Vec3 vertex in vertices) {
            centre += vertex;
        }
        centre /= vertices.Length;

        // The corners are sorted by their angle on a plane through the centre, spanned by the first corner
        // and the corner least in line with it. These two are not at right angles, which only skews the plane.
        Vec3 a = vertices[0] - centre, b = default;
        double min = double.MaxValue;
        for (int i = 1; i < vertices.Length; i++) {
            Vec3 vertex = vertices[i] - centre;
            double alignment = Math.Abs(Vec3.Dot(vertex, a));
            if (alignment < min) {
                min = alignment;
                b = vertex;
            }
        }

        double[] angles = new double[vertices.Length];
        int[] order = new int[vertices.Length];
        for (int i = 0; i < vertices.Length; i++) {
            Vec3 vertex = vertices[i] - centre;
            angles[i] = Math.Atan2(Vec3.Dot(vertex, a), Vec3.Dot(vertex, b));
            order[i] = i;
        }
        Array.Sort(angles, order);
        return order;
    }

    /// <summary>
    /// The axes of a coordinate system turned so that its Y axis points at the given direction:
    /// its X, Y and Z axes, in that order.
    /// </summary>
    public static Vec3[] LocalCoordinateSystem(double azimuth, double elevation) => [
        Geometry.Cart(azimuth - 90, 0),
        Geometry.Cart(azimuth, elevation),
        Geometry.Cart(azimuth, elevation + 90),
    ];

    /// <summary>
    /// Linear interpolation through the points (xp, yp), xp rising, holding the end values outside them.
    /// </summary>
    public static double Interp(double x, ReadOnlySpan<double> xp, ReadOnlySpan<double> yp) {
        if (x <= xp[0]) {
            return yp[0];
        }
        for (int i = 0; i < xp.Length - 1; i++) {
            if (xp[i + 1] > x) {
                return yp[i] + (yp[i + 1] - yp[i]) / (xp[i + 1] - xp[i]) * (x - xp[i]);
            }
        }
        return yp[^1];
    }
}
