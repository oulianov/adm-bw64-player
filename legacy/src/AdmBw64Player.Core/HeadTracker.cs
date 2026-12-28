// Ports orientation_osc.cpp and listener_orientation.cpp of the EAR Production Suite's binaural monitoring plugin.
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

using AdmBw64Player.Ear;

namespace AdmBw64Player;

/// <summary>
/// Receives head orientation from a head tracker over OSC (UDP), understanding the same messages as the
/// EAR Production Suite's binaural monitoring plugin: SPARTA/COMPASS, Ambix, IEM, Mach1, 3D Tune-In, Unity and others.
/// </summary>
public sealed class HeadTracker : IDisposable {
    /// <summary>
    /// The port the EAR Production Suite listens on by default.
    /// </summary>
    public const int DefaultPort = 8000;

    readonly UdpClient socket;
    readonly Action<HeadPose> onPose;
    readonly CancellationTokenSource stopping = new();
    readonly OscOrientation orientation = new();

    /// <summary>
    /// Start listening. Throws <see cref="SocketException"/> when the port is taken.
    /// </summary>
    /// <param name="onPose">Called on a background thread for every orientation received.</param>
    public HeadTracker(int port, Action<HeadPose> onPose) {
        this.onPose = onPose;
        socket = new UdpClient(new IPEndPoint(IPAddress.Any, port));
        _ = Task.Run(Listen);
    }

    public void Dispose() {
        stopping.Cancel();
        socket.Dispose();
    }

    async Task Listen() {
        try {
            while (!stopping.IsCancellationRequested) {
                UdpReceiveResult packet = await socket.ReceiveAsync(stopping.Token);
                if (orientation.Receive(packet.Buffer)) {
                    onPose(orientation.Pose);
                }
            }
        } catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException) {
            // Stopped, or the socket went away with it
        }
    }
}

/// <summary>
/// Turns OSC packets into the listener orientation the BEAR expects. Trackers that send yaw, pitch and roll
/// in separate messages are why this keeps the last angles.
/// </summary>
sealed class OscOrientation {
    enum Order { YawPitchRoll, PitchYawRoll, RollPitchYaw, PitchRollYaw }

    const double degreesPerRadian = 180 / Math.PI;

    double yaw, pitch, roll;

    /// <summary>
    /// The orientation from the last understood message.
    /// </summary>
    public HeadPose Pose { get; private set; } = new(default, 1, 0, 0, 0);

    /// <summary>
    /// Handle one UDP packet: a message, or a bundle of them.
    /// </summary>
    /// <returns>True when <see cref="Pose"/> changed.</returns>
    public bool Receive(ReadOnlySpan<byte> packet) {
        if (!packet.StartsWith("#bundle\0"u8)) {
            return ReceiveMessage(packet);
        }

        bool changed = false;
        packet = packet[16..]; // Past the marker and the time tag
        while (packet.Length >= 4) {
            int size = BinaryPrimitives.ReadInt32BigEndian(packet);
            if (size < 0 || size > packet.Length - 4) {
                break;
            }
            changed |= Receive(packet.Slice(4, size));
            packet = packet[(4 + size)..];
        }
        return changed;
    }

    bool ReceiveMessage(ReadOnlySpan<byte> message) {
        if (!TryReadString(ref message, out string address) || !TryReadString(ref message, out string types) ||
            types.Length == 0 || types[0] != ',') {
            return false;
        }

        Span<double> values = stackalloc double[types.Length - 1];
        for (int i = 0; i < values.Length; i++) {
            if (message.Length < 4) {
                return false;
            }
            switch (types[i + 1]) {
                case 'f':
                    values[i] = BinaryPrimitives.ReadSingleBigEndian(message);
                    break;
                case 'i':
                    values[i] = BinaryPrimitives.ReadInt32BigEndian(message);
                    break;
                default:
                    return false;
            }
            message = message[4..];
        }

        // Signs and axis order differ from one sender to the next; these are the suite's own mappings
        switch (address, values.Length) {
            case ("/yaw", 1):
                yaw = -values[0];
                return SetEuler(Order.YawPitchRoll);
            case ("/pitch", 1):
                pitch = -values[0];
                return SetEuler(Order.YawPitchRoll);
            case ("/roll", 1):
                roll = values[0];
                return SetEuler(Order.YawPitchRoll);
            case ("/hedrot/yaw", 1):
                yaw = values[0];
                return SetEuler(Order.YawPitchRoll);
            case ("/hedrot/pitch", 1):
                pitch = values[0];
                return SetEuler(Order.YawPitchRoll);
            case ("/hedrot/roll", 1):
                roll = values[0];
                return SetEuler(Order.YawPitchRoll);
            case ("/rotation", 3):
                (pitch, yaw, roll) = (-values[0], -values[1], -values[2]);
                return SetEuler(Order.PitchYawRoll);
            case ("/rendering/htrpy", 3):
                (roll, pitch, yaw) = (values[0], values[1], values[2]);
                return SetEuler(Order.RollPitchYaw);
            case ("/ypr", 3):
                (yaw, pitch, roll) = (-values[0], -values[1], values[2]);
                return SetEuler(Order.YawPitchRoll);
            case ("/orientation", 3):
                (yaw, pitch, roll) = (values[0], values[1], values[2]);
                return SetEuler(Order.YawPitchRoll);
            case ("/3DTI-OSC/receiver/pry", 3):
                (pitch, roll, yaw) = (values[0] * degreesPerRadian, values[1] * degreesPerRadian, values[2] * degreesPerRadian);
                return SetEuler(Order.PitchRollYaw);
            case ("/quaternion", 4) or ("/SceneRotator/quaternions", 4):
                return SetQuaternion(values[0], -values[1], values[2], values[3]);
            case ("/quaternions", 4):
                return SetQuaternion(values[0], -values[3], -values[1], values[2]);
            case ("/head_pose", 7):
                (pitch, yaw, roll) = (-values[4], -values[5], -values[6]);
                return SetEuler(Order.PitchYawRoll);
            default:
                return false;
        }
    }

    /// <summary>
    /// Angles in degrees to a quaternion, for the rotation order the sender uses.
    /// </summary>
    bool SetEuler(Order order) {
        double c1 = Math.Cos(roll / degreesPerRadian / 2), s1 = Math.Sin(roll / degreesPerRadian / 2),
            c2 = Math.Cos(pitch / degreesPerRadian / 2), s2 = Math.Sin(pitch / degreesPerRadian / 2),
            c3 = Math.Cos(yaw / degreesPerRadian / 2), s3 = Math.Sin(yaw / degreesPerRadian / 2);
        return order switch {
            Order.RollPitchYaw => SetQuaternion(c1 * c2 * c3 - s1 * s2 * s3,
                s1 * c2 * c3 + c1 * s2 * s3, c1 * s2 * c3 - s1 * c2 * s3, c1 * c2 * s3 + s1 * s2 * c3),
            Order.PitchRollYaw => SetQuaternion(c1 * c2 * c3 + s1 * s2 * s3,
                s1 * c2 * c3 + c1 * s2 * s3, c1 * s2 * c3 - s1 * c2 * s3, c1 * c2 * s3 - s1 * s2 * c3),
            Order.PitchYawRoll => SetQuaternion(c1 * c2 * c3 - s1 * s2 * s3,
                s1 * c2 * c3 + c1 * s2 * s3, c1 * s2 * c3 + s1 * c2 * s3, c1 * c2 * s3 - s1 * s2 * c3),
            _ => SetQuaternion(c1 * c2 * c3 + s1 * s2 * s3,
                s1 * c2 * c3 - c1 * s2 * s3, c1 * s2 * c3 + s1 * c2 * s3, c1 * c2 * s3 - s1 * s2 * c3)
        };
    }

    /// <summary>
    /// Keep a tracker quaternion as a pose. The BEAR's axes differ from the trackers': X and Y are swapped and inverted.
    /// </summary>
    bool SetQuaternion(double w, double x, double y, double z) {
        Pose = new(default, w, -y, -x, z);
        return true;
    }

    /// <summary>
    /// Read an OSC string: text ending in a zero byte, padded to a multiple of four bytes.
    /// </summary>
    static bool TryReadString(ref ReadOnlySpan<byte> data, out string value) {
        int end = data.IndexOf((byte)0);
        if (end < 0) {
            value = "";
            return false;
        }
        value = Encoding.ASCII.GetString(data[..end]);
        data = data[Math.Min(data.Length, (end + 4) & ~3)..];
        return true;
    }
}
