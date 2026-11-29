// Ports sh_rotation.cpp of visr_bear, and the HOA normalisations of its ear_bits/hoa.hpp.
namespace AdmBw64Player.Ear;

/// <summary>
/// Rotation of an ambisonics (HOA) sound field, as a matrix to apply to its channels in ACN order,
/// computed by the recursion of Ivanic and Ruedenberg (Rotation Matrices for Real Spherical Harmonics, 1996).
/// </summary>
sealed class ShRotation {
    /// <summary>
    /// The matrix for the last orientation given to <see cref="Set"/>: [rotated channel, channel].
    /// </summary>
    public double[,] Matrix { get; }

    readonly int order;
    readonly double[,] first = new double[3, 3];
    // The blocks of the previous and of the current order during the recursion
    double[,] lower, current;

    public ShRotation(int order) {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(order);
        this.order = order;
        int channels = (order + 1) * (order + 1);
        Matrix = new double[channels, channels];
        lower = new double[2 * order + 1, 2 * order + 1];
        current = new double[2 * order + 1, 2 * order + 1];
        Set(Rotation.Identity);
    }

    /// <summary>
    /// Compute the matrix that turns the sound field as a listener with this orientation hears it.
    /// </summary>
    public void Set(Rotation q) {
        // The transposed rotation matrix of the quaternion, in ADM axes
        double a00 = 1 - 2 * (q.Y * q.Y + q.Z * q.Z), a10 = 2 * (q.X * q.Y - q.Z * q.W), a20 = 2 * (q.X * q.Z + q.Y * q.W);
        double a01 = 2 * (q.X * q.Y + q.Z * q.W), a11 = 1 - 2 * (q.X * q.X + q.Z * q.Z), a21 = 2 * (q.Y * q.Z - q.X * q.W);
        double a02 = 2 * (q.X * q.Z - q.Y * q.W), a12 = 2 * (q.Y * q.Z + q.X * q.W), a22 = 1 - 2 * (q.X * q.X + q.Y * q.Y);

        // ADM axes are x right, y front, z up; HOA axes are x front, y left, z up, and first-order ACN channels
        // are in the order y, z, x
        first[0, 0] = a00;
        first[0, 1] = -a20;
        first[0, 2] = -a10;
        first[1, 0] = -a02;
        first[1, 1] = a22;
        first[1, 2] = a12;
        first[2, 0] = -a01;
        first[2, 1] = a21;
        first[2, 2] = a11;

        Array.Clear(Matrix);
        Matrix[0, 0] = 1;
        for (int i = 0; i < 3; i++) {
            for (int j = 0; j < 3; j++) {
                Matrix[1 + i, 1 + j] = lower[i, j] = first[i, j];
            }
        }

        for (int l = 2; l <= order; l++) {
            for (int m = -l; m <= l; m++) {
                for (int n = -l; n <= l; n++) {
                    // Table I of the paper
                    double d = m == 0 ? 1 : 0;
                    double denominator = Math.Abs(n) == l ? 2 * l * (2 * l - 1) : l * l - n * n;
                    double u = Math.Sqrt((l * l - m * m) / denominator);
                    double v = Math.Sqrt((1 + d) * (l + Math.Abs(m) - 1.0) * (l + Math.Abs(m)) / denominator) * (1 - 2 * d) * 0.5;
                    double w = Math.Sqrt((l - Math.Abs(m) - 1.0) * (l - Math.Abs(m)) / denominator) * (1 - d) * -0.5;
                    if (u != 0) {
                        u *= P(0, l, m, n);
                    }
                    if (v != 0) {
                        v *= V(l, m, n);
                    }
                    if (w != 0) {
                        w *= W(l, m, n);
                    }
                    current[m + l, n + l] = u + v + w;
                }
            }
            for (int i = 0; i < 2 * l + 1; i++) {
                for (int j = 0; j < 2 * l + 1; j++) {
                    Matrix[l * l + i, l * l + j] = current[i, j];
                }
            }
            (lower, current) = (current, lower);
        }

        // Tiny values are noise of the computation
        for (int i = 0; i < Matrix.GetLength(0); i++) {
            for (int j = 0; j < Matrix.GetLength(1); j++) {
                if (Math.Abs(Matrix[i, j]) < 1e-5) {
                    Matrix[i, j] = 0;
                }
            }
        }
    }

    /// <summary>
    /// What to multiply a HOA channel of this order and degree by to make it SN3D, the normalisation the BEAR decodes.
    /// </summary>
    /// <param name="normalization">"SN3D", "N3D" or "FuMa".</param>
    public static double ToSn3d(string normalization, int order, int degree) {
        int m = Math.Abs(degree);
        switch (normalization) {
            case "SN3D":
                return 1;
            case "N3D":
                return 1 / Math.Sqrt(2 * order + 1);
            case "FuMa":
                double fuMa = (order, m) switch {
                    (0, 0) => 1 / Math.Sqrt(2),
                    (1, 0) or (1, 1) or (2, 0) or (3, 0) => 1,
                    (2, 1) or (2, 2) => 2 / Math.Sqrt(3),
                    (3, 1) => Math.Sqrt(45.0 / 32),
                    (3, 2) => 3 / Math.Sqrt(5),
                    (3, 3) => Math.Sqrt(8.0 / 5),
                    _ => throw new ArgumentException($"FuMa normalization is not defined for order {order}, degree {degree}."),
                };
                return 1 / fuMa;
            default:
                throw new ArgumentException($"Unknown HOA normalization type: '{normalization}'.");
        }
    }

    // The terms P, V and W of table II of the paper (U is P with i = 0)
    double P(int i, int l, int mu, int m) {
        double ri1 = first[i + 1, 2], rim1 = first[i + 1, 0], ri0 = first[i + 1, 1];
        if (m == -l) {
            return ri1 * lower[mu + l - 1, 0] + rim1 * lower[mu + l - 1, 2 * l - 2];
        }
        if (m == l) {
            return ri1 * lower[mu + l - 1, 2 * l - 2] - rim1 * lower[mu + l - 1, 0];
        }
        return ri0 * lower[mu + l - 1, m + l - 1];
    }

    double V(int l, int m, int n) {
        if (m == 0) {
            return P(1, l, 1, n) + P(-1, l, -1, n);
        }
        if (m > 0) {
            double d = m == 1 ? 1 : 0;
            return P(1, l, m - 1, n) * Math.Sqrt(1 + d) - P(-1, l, -m + 1, n) * (1 - d);
        } else {
            double d = m == -1 ? 1 : 0;
            return P(1, l, m + 1, n) * (1 - d) + P(-1, l, -m - 1, n) * Math.Sqrt(1 + d);
        }
    }

    double W(int l, int m, int n) => m > 0 ? P(1, l, m + 1, n) + P(-1, l, -m - 1, n) : P(1, l, m - 1, n) - P(-1, l, -m + 1, n);
}
