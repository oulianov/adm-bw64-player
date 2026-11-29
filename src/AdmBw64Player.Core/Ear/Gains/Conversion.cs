// Port of libear src/conversion.cpp and include/ear/conversion.hpp.
namespace AdmBw64Player.Ear;

/// <summary>
/// Conversions between the Cartesian and polar forms of Objects metadata, from Recommendation ITU-R BS.2127 section 10.
/// These are not the plain geometric conversions: the corners of the Cartesian room are the 5.0 loudspeakers.
/// </summary>
public static class Conversion {
    /// <summary>
    /// A slice of the horizontal plane between two neighbouring corners of the mapping:
    /// polar azimuths between its ends correspond to points between its Cartesian ends.
    /// </summary>
    sealed record Sector(double PolarStartAzimuth, double PolarEndAzimuth, double CartStartAzimuth, double CartEndAzimuth,
        Vec3 CartStart, Vec3 CartEnd);

    static readonly Sector[] sectors = MakeSectors();

    // Elevation of the top of the room's walls in polar coordinates, and as seen from the centre of the room
    const double elevationTop = 30, elevationTopTilde = 45;

    static Sector[] MakeSectors() {
        (double Azimuth, Vec3 Position)[] points = [
            (0, new(0, 1, 0)), (-30, new(1, 1, 0)), (-110, new(1, -1, 0)), (110, new(-1, -1, 0)), (30, new(-1, 1, 0)),
        ];
        Sector[] result = new Sector[points.Length];
        for (int i = 0; i < points.Length; i++) {
            (double startAzimuth, Vec3 start) = points[i];
            (double endAzimuth, Vec3 end) = points[(i + 1) % points.Length];
            result[i] = new(startAzimuth, endAzimuth, Geometry.Azimuth(start), Geometry.Azimuth(end), start, end);
        }
        return result;
    }

    static double Radians(double degrees) => degrees / GainsGeometry.Degrees;

    static double MapAzimuthToLinear(double leftAzimuth, double rightAzimuth, double azimuth) {
        double mid = (leftAzimuth + rightAzimuth) / 2;
        double range = rightAzimuth - mid;
        double gainRight = 0.5 + 0.5 * Math.Tan(Radians(azimuth - mid)) / Math.Tan(Radians(range));
        return Math.Atan2(gainRight, 1 - gainRight) * (2 / Math.PI);
    }

    static double MapLinearToAzimuth(double leftAzimuth, double rightAzimuth, double x) {
        double mid = (leftAzimuth + rightAzimuth) / 2;
        double range = rightAzimuth - mid;
        double left = Math.Cos(x * (Math.PI / 2)), right = Math.Sin(x * (Math.PI / 2));
        double gainRight = right / (left + right);
        return mid + Math.Atan(2 * (gainRight - 0.5) * Math.Tan(Radians(range))) * GainsGeometry.Degrees;
    }

    /// <summary>
    /// Convert a polar position to the Cartesian position that means the same place.
    /// </summary>
    public static CartesianPosition PointPolarToCart(PolarPosition position) {
        double radius, z;
        if (Math.Abs(position.Elevation) > elevationTop) {
            double elevationTilde = elevationTopTilde + (90 - elevationTopTilde) *
                (Math.Abs(position.Elevation) - elevationTop) / (90 - elevationTop);
            z = position.Distance * Math.Sign(position.Elevation);
            radius = position.Distance * Math.Tan(Radians(90 - elevationTilde));
        } else {
            double elevationTilde = elevationTopTilde * position.Elevation / elevationTop;
            z = Math.Tan(Radians(elevationTilde)) * position.Distance;
            radius = position.Distance;
        }

        Sector sector = sectors.First(sector =>
            GainsGeometry.InsideAngleRange(position.Azimuth, sector.PolarEndAzimuth, sector.PolarStartAzimuth));
        double relativeAzimuth = GainsGeometry.RelativeAngle(sector.PolarEndAzimuth, position.Azimuth);
        double relativeLeftAzimuth = GainsGeometry.RelativeAngle(sector.PolarEndAzimuth, sector.PolarStartAzimuth);
        double p = MapAzimuthToLinear(relativeLeftAzimuth, sector.PolarEndAzimuth, relativeAzimuth);

        Vec3 horizontal = radius * (sector.CartStart + (sector.CartEnd - sector.CartStart) * p);
        return new(horizontal.X, horizontal.Y, z);
    }

    /// <summary>
    /// Convert a Cartesian position to the polar position that means the same place.
    /// </summary>
    public static PolarPosition PointCartToPolar(CartesianPosition position) {
        const double epsilon = 1e-10;
        if (Math.Abs(position.X) < epsilon && Math.Abs(position.Y) < epsilon) {
            return Math.Abs(position.Z) < epsilon ? new(0, 0, 0) : new(0, Math.Sign(position.Z) * 90, Math.Abs(position.Z));
        }

        double azimuth = Geometry.Azimuth(new(position.X, position.Y, 0));
        Sector sector = sectors.First(sector =>
            GainsGeometry.InsideAngleRange(azimuth, sector.CartEndAzimuth, sector.CartStartAzimuth));

        // How much of the sector's start and end corners add up to the horizontal position
        double determinant = sector.CartStart.X * sector.CartEnd.Y - sector.CartStart.Y * sector.CartEnd.X;
        double gainStart = (position.X * sector.CartEnd.Y - position.Y * sector.CartEnd.X) / determinant;
        double gainEnd = (position.Y * sector.CartStart.X - position.X * sector.CartStart.Y) / determinant;
        double radius = gainStart + gainEnd;

        double relativeLeftAzimuth = GainsGeometry.RelativeAngle(sector.PolarEndAzimuth, sector.PolarStartAzimuth);
        double polarAzimuth = GainsGeometry.RelativeAngle(-180,
            MapLinearToAzimuth(relativeLeftAzimuth, sector.PolarEndAzimuth, gainEnd / radius));

        double elevationTilde = Math.Atan(position.Z / radius) * GainsGeometry.Degrees;
        if (Math.Abs(elevationTilde) > elevationTopTilde) {
            double elevation = elevationTop + (90 - elevationTop) * (Math.Abs(elevationTilde) - elevationTopTilde) /
                (90 - elevationTopTilde);
            return new(polarAzimuth, Math.Sign(elevationTilde) * elevation, Math.Abs(position.Z));
        }
        return new(polarAzimuth, elevationTop * elevationTilde / elevationTopTilde, radius);
    }

    // The Cartesian size of a polar extent for a source at the front: X, Y and Z sizes
    static Vec3 WidthHeightDepthToSize(double width, double height, double depth) {
        double xFromWidth = width < 180 ? Math.Sin(Radians(width / 2)) : 1;
        double yFromWidth = (1 - Math.Cos(Radians(width / 2))) / 2;
        double zFromHeight = height < 180 ? Math.Sin(Radians(height / 2)) : 1;
        double yFromHeight = (1 - Math.Cos(Radians(height / 2))) / 2;
        return new(xFromWidth, Math.Max(yFromWidth, Math.Max(yFromHeight, depth)), zFromHeight);
    }

    static (double Width, double Height, double Depth) SizeToWidthHeightDepth(double x, double y, double z) {
        double widthFromX = 2 * Math.Asin(x) * GainsGeometry.Degrees;
        double fromY = 2 * Math.Acos(1 - 2 * y) * GainsGeometry.Degrees;
        double width = widthFromX + x * Math.Max(fromY - widthFromX, 0);

        double heightFromZ = 2 * Math.Asin(z) * GainsGeometry.Degrees;
        double height = heightFromZ + z * Math.Max(fromY - heightFromZ, 0);

        // Depth is the part of the Y size that the width and height do not account for
        double depth = Math.Max(0, y - WidthHeightDepthToSize(width, height, 0).Y);
        return (width, height, depth);
    }

    /// <summary>
    /// Convert a Cartesian position and extent (sizes along X, Z and Y) to a polar position and extent in degrees.
    /// </summary>
    public static (PolarPosition Position, double Width, double Height, double Depth) ExtentCartToPolar(
        CartesianPosition position, double width, double height, double depth) {
        PolarPosition polar = PointCartToPolar(position);

        // The size of the extent along each axis of a coordinate system that faces the source
        Vec3[] axes = GainsGeometry.LocalCoordinateSystem(polar.Azimuth, polar.Elevation);
        double[] size = new double[3];
        for (int i = 0; i < 3; i++) {
            size[i] = new Vec3(axes[i].X * width, axes[i].Y * depth, axes[i].Z * height).Norm;
        }
        (double polarWidth, double polarHeight, double polarDepth) = SizeToWidthHeightDepth(size[0], size[1], size[2]);
        return (polar, polarWidth, polarHeight, polarDepth);
    }

    /// <summary>
    /// Convert a polar position and extent in degrees to a Cartesian position and extent (sizes along X, Z and Y).
    /// </summary>
    public static (CartesianPosition Position, double Width, double Height, double Depth) ExtentPolarToCart(
        PolarPosition position, double width, double height, double depth) {
        Vec3 front = WidthHeightDepthToSize(width, height, depth);
        Vec3[] axes = GainsGeometry.LocalCoordinateSystem(position.Azimuth, position.Elevation);
        Vec3 x = axes[0] * front.X, y = axes[1] * front.Y, z = axes[2] * front.Z;
        return (PointPolarToCart(position), new Vec3(x.X, y.X, z.X).Norm, new Vec3(x.Z, y.Z, z.Z).Norm,
            new Vec3(x.Y, y.Y, z.Y).Norm);
    }

    /// <summary>
    /// The polar form of a block of Objects metadata: the position and extent of a Cartesian block are converted,
    /// a polar block is returned unchanged.
    /// </summary>
    public static ObjectsTypeMetadata ToPolar(ObjectsTypeMetadata metadata) {
        if (!metadata.Cartesian) {
            return metadata;
        }
        (PolarPosition position, double width, double height, double depth) =
            ExtentCartToPolar(metadata.CartesianPosition, metadata.Width, metadata.Height, metadata.Depth);
        return metadata with { Cartesian = false, Position = position, Width = width, Height = height, Depth = depth };
    }

    /// <summary>
    /// The Cartesian form of a block of Objects metadata: the position and extent of a polar block are converted,
    /// a Cartesian block is returned unchanged.
    /// </summary>
    public static ObjectsTypeMetadata ToCartesian(ObjectsTypeMetadata metadata) {
        if (metadata.Cartesian) {
            return metadata;
        }
        (CartesianPosition position, double width, double height, double depth) =
            ExtentPolarToCart(metadata.Position, metadata.Width, metadata.Height, metadata.Depth);
        return metadata with { Cartesian = true, CartesianPosition = position, Width = width, Height = height, Depth = depth };
    }
}
