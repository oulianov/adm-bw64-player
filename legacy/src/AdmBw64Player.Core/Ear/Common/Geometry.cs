namespace AdmBw64Player.Ear;

/// <summary>
/// A vector in the ADM Cartesian system: X to the right, Y to the front, Z up.
/// Double precision, like the reference renderer, so results can be compared with it.
/// </summary>
public readonly record struct Vec3(double X, double Y, double Z) {
    public double Norm => Math.Sqrt(Dot(this, this));

    public Vec3 Normalized => this / Norm;

    public static Vec3 operator +(Vec3 a, Vec3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);

    public static Vec3 operator -(Vec3 a, Vec3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);

    public static Vec3 operator -(Vec3 a) => new(-a.X, -a.Y, -a.Z);

    public static Vec3 operator *(Vec3 a, double b) => new(a.X * b, a.Y * b, a.Z * b);

    public static Vec3 operator *(double a, Vec3 b) => b * a;

    public static Vec3 operator /(Vec3 a, double b) => new(a.X / b, a.Y / b, a.Z / b);

    public static double Dot(Vec3 a, Vec3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

    public static Vec3 Cross(Vec3 a, Vec3 b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
}

/// <summary>
/// An ADM polar position: azimuth in degrees, positive to the left; elevation in degrees, positive up;
/// distance relative to the loudspeaker sphere.
/// </summary>
public readonly record struct PolarPosition(double Azimuth, double Elevation, double Distance = 1) {
    public Vec3 ToCartesian() => Geometry.Cart(Azimuth, Elevation, Distance);

    public static PolarPosition FromCartesian(Vec3 position) =>
        new(Geometry.Azimuth(position), Geometry.Elevation(position), position.Norm);
}

/// <summary>
/// An ADM Cartesian position, the room being the cube from -1 to 1 on each axis.
/// </summary>
public readonly record struct CartesianPosition(double X, double Y, double Z) {
    public Vec3 ToVector() => new(X, Y, Z);
}

/// <summary>
/// Conversions between ADM polar and Cartesian coordinates, as in the reference renderer.
/// </summary>
public static class Geometry {
    const double degrees = 180 / Math.PI;

    /// <summary>
    /// The Cartesian vector for an azimuth and elevation in degrees.
    /// </summary>
    public static Vec3 Cart(double azimuth, double elevation, double distance = 1) {
        double az = azimuth / degrees, el = elevation / degrees;
        return new(Math.Sin(-az) * Math.Cos(el) * distance, Math.Cos(-az) * Math.Cos(el) * distance, Math.Sin(el) * distance);
    }

    /// <summary>
    /// Azimuth of a vector in degrees, positive to the left.
    /// </summary>
    public static double Azimuth(Vec3 position) => -Math.Atan2(position.X, position.Y) * degrees;

    /// <summary>
    /// Elevation of a vector in degrees, positive up.
    /// </summary>
    public static double Elevation(Vec3 position) =>
        Math.Atan2(position.Z, Math.Sqrt(position.X * position.X + position.Y * position.Y)) * degrees;
}
