// Ports listener_impl.hpp/.cpp of visr_bear (bear::Listener), with the quaternion operations it takes from Eigen.
namespace AdmBw64Player.Ear;

/// <summary>
/// Where the listener's head is and how it is turned, with the same convention as bear::Listener.
/// The orientation quaternion (W, X, Y, Z) is in ADM axes (X right, Y front, Z up) and takes directions of the
/// room to directions relative to the head. A head turned by an angle a to the left is therefore a rotation of -a
/// around Z: W = cos(a / 2), Z = -sin(a / 2). Facing the front is (1, 0, 0, 0).
/// </summary>
/// <param name="Position">Position of the head relative to the centre of the room, in metres. Only used for
/// sounds with an absolute distance, which the metadata this renderer is given does not have.</param>
public readonly record struct HeadPose(Vec3 Position, double W, double X, double Y, double Z);

/// <summary>
/// A rotation as a unit quaternion.
/// </summary>
readonly record struct Rotation(double W, double X, double Y, double Z) {
    public static readonly Rotation Identity = new(1, 0, 0, 0);

    public Rotation Inverse => new(W, -X, -Y, -Z);

    /// <summary>
    /// The orientation of a head, made a unit quaternion. Nothing (all zero) counts as facing the front.
    /// </summary>
    public static Rotation Of(HeadPose pose) {
        double norm = Math.Sqrt(pose.W * pose.W + pose.X * pose.X + pose.Y * pose.Y + pose.Z * pose.Z);
        return norm > 0 && double.IsFinite(norm) ? new(pose.W / norm, pose.X / norm, pose.Y / norm, pose.Z / norm) : Identity;
    }

    /// <summary>
    /// A turn to the left by an angle in radians, seen from above.
    /// </summary>
    public static Rotation AroundZ(double angle) => new(Math.Cos(angle / 2), 0, 0, Math.Sin(angle / 2));

    /// <summary>
    /// The rotation that applies <paramref name="b"/> first, then <paramref name="a"/>.
    /// </summary>
    public static Rotation operator *(Rotation a, Rotation b) => new(
        a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z,
        a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
        a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
        a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W);

    public Vec3 Rotate(Vec3 v) {
        Vec3 axis = new(X, Y, Z), t = 2 * Vec3.Cross(axis, v);
        return v + W * t + Vec3.Cross(axis, t);
    }

    /// <summary>
    /// Whether two rotations are the same as far as cached gains are concerned (listeners_approx_equal).
    /// </summary>
    public bool Near(Rotation other) => Math.Abs(W - other.W) <= 1e-6 && Math.Abs(X - other.X) <= 1e-6 &&
        Math.Abs(Y - other.Y) <= 1e-6 && Math.Abs(Z - other.Z) <= 1e-6;
}
