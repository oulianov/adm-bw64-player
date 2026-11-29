// Port of libear src/hoa/gain_calculator_hoa.hpp, gain_calculator_hoa.cpp, hoa.hpp and hoa.cpp.
using System.Globalization;

namespace AdmBw64Player.Ear;

/// <summary>
/// Calculates the matrix that decodes HOA (ambisonics) channels to the loudspeakers of a layout with the
/// AllRAD method: the sound field is decoded to many points all around, each of which is then panned.
/// </summary>
public sealed class GainCalculatorHoa {
    readonly bool[] isLfe;
    readonly int speakers;

    // Azimuth and elevation of each point around the listener, in radians
    readonly double[] azimuths, elevations;

    // Gain of point p for loudspeaker s at [s * points + p]
    readonly double[] pointGains;

    /// <summary>
    /// Make a calculator for a layout, which may have LFE channels; their gains are always 0.
    /// </summary>
    public GainCalculatorHoa(EarLayout layout) {
        isLfe = [.. layout.Channels.Select(channel => channel.IsLfe)];
        PointSourcePanner panner = PointSourcePanner.Configure(layout.WithoutLfe);
        speakers = panner.NumberOfOutputs;

        Vec3[] points = LoadPoints();
        azimuths = new double[points.Length];
        elevations = new double[points.Length];
        pointGains = new double[speakers * points.Length];
        for (int p = 0; p < points.Length; p++) {
            azimuths[p] = -Math.Atan2(points[p].X, points[p].Y);
            elevations[p] = Math.Atan2(points[p].Z, Math.Sqrt(points[p].X * points[p].X + points[p].Y * points[p].Y));
            double[] gains = panner.Handle(points[p]) ??
                throw new InvalidOperationException("No panning region handles a point of the HOA decoder.");
            for (int s = 0; s < speakers; s++) {
                pointGains[s * points.Length + p] = gains[s];
            }
        }
    }

    /// <summary>
    /// The 5200 points spread evenly over the sphere that sound fields are sampled at.
    /// </summary>
    static Vec3[] LoadPoints() {
        System.Reflection.Assembly assembly = typeof(GainCalculatorHoa).Assembly;
        string name = assembly.GetManifestResourceNames().Single(name => name.EndsWith("Design_5200_100_random.dat"));
        using StreamReader reader = new(assembly.GetManifestResourceStream(name)!);
        string[] values = reader.ReadToEnd().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        Vec3[] points = new Vec3[5200];
        for (int i = 0; i < points.Length; i++) {
            double phi = double.Parse(values[2 * i], CultureInfo.InvariantCulture),
                theta = double.Parse(values[2 * i + 1], CultureInfo.InvariantCulture);
            points[i] = new(Math.Sin(theta) * Math.Cos(phi), Math.Sin(theta) * Math.Sin(phi), Math.Cos(theta));
        }
        return points;
    }

    static double Factorial(int n) {
        double result = 1;
        for (int i = 2; i <= n; i++) {
            result *= i;
        }
        return result;
    }

    // The HOA normalisations of BS.2076, for order n and the magnitude of degree m
    static double NormN3D(int n, int m) => Math.Sqrt((2.0 * n + 1) * Factorial(n - m) / Factorial(n + m));

    static double NormSN3D(int n, int m) => Math.Sqrt(Factorial(n - m) / Factorial(n + m));

    static double NormFuMa(int n, int m) => NormSN3D(n, m) * ((n, m) switch {
        (0, 0) => 1 / Math.Sqrt(2),
        (1, 0) or (1, 1) or (2, 0) or (3, 0) => 1,
        (2, 1) or (2, 2) => 2 / Math.Sqrt(3),
        (3, 1) => Math.Sqrt(45.0 / 32),
        (3, 2) => 3 / Math.Sqrt(5),
        (3, 3) => Math.Sqrt(8.0 / 5),
        _ => throw new ArgumentException("The FuMa normalization is only defined up to order 3.")
    });

    /// <summary>
    /// The associated Legendre function of order n and degree m, without the Condon-Shortley phase.
    /// </summary>
    static double Legendre(int n, int m, double x) {
        // Start from degree m of order m, then go up in order
        double current = Math.Pow(1 - x * x, m / 2.0);
        for (int i = 1; i <= m; i++) {
            current *= 2 * i - 1;
        }
        double previous = 0;
        for (int order = m + 1; order <= n; order++) {
            (previous, current) = (current, ((2 * order - 1) * x * current - (order + m - 1) * previous) / (order - m));
        }
        return current;
    }

    /// <summary>
    /// The N3D spherical harmonic of order n and degree m in a direction given in radians.
    /// </summary>
    static double SphericalHarmonic(int n, int m, double azimuth, double elevation) {
        double scale = m > 0 ? Math.Sqrt(2) * Math.Cos(m * azimuth) : m < 0 ? -Math.Sqrt(2) * Math.Sin(m * azimuth) : 1;
        return NormN3D(n, Math.Abs(m)) * Legendre(n, Math.Abs(m), Math.Sin(elevation)) * scale;
    }

    /// <summary>
    /// Calculate the decoding matrix of a group of HOA channels.
    /// </summary>
    /// <returns>Gains indexed by layout channel, then by HOA channel.</returns>
    public double[,] Calculate(HoaTypeMetadata metadata) {
        if (metadata.Orders.Count != metadata.Degrees.Count) {
            throw new ArgumentException("Orders and degrees must be the same size.", nameof(metadata));
        }
        for (int i = 0; i < metadata.Orders.Count; i++) {
            if (metadata.Orders[i] < 0) {
                throw new ArgumentException("Orders must not be negative.", nameof(metadata));
            }
            if (Math.Abs(metadata.Degrees[i]) > metadata.Orders[i]) {
                throw new ArgumentException("The magnitude of a degree must not be greater than its order.", nameof(metadata));
            }
        }
        Func<int, int, double> norm = metadata.Normalization switch {
            "N3D" => NormN3D,
            "SN3D" => NormSN3D,
            "FuMa" => NormFuMa,
            _ => throw new ArgumentException($"Unknown normalization type: '{metadata.Normalization}'.", nameof(metadata))
        };

        // The decoder to the points is the transpose of the harmonics at the points; panning each point
        // to the loudspeakers gives the decoder to the loudspeakers
        int points = azimuths.Length, coefficients = metadata.Orders.Count;
        double[] harmonics = new double[coefficients * points];
        for (int c = 0; c < coefficients; c++) {
            for (int p = 0; p < points; p++) {
                harmonics[c * points + p] =
                    SphericalHarmonic(metadata.Orders[c], metadata.Degrees[c], azimuths[p], elevations[p]);
            }
        }
        double[,] decoder = new double[speakers, coefficients];
        for (int s = 0; s < speakers; s++) {
            ReadOnlySpan<double> gains = pointGains.AsSpan(s * points, points);
            for (int c = 0; c < coefficients; c++) {
                ReadOnlySpan<double> harmonic = harmonics.AsSpan(c * points, points);
                double sum = 0;
                for (int p = 0; p < points; p++) {
                    sum += gains[p] * harmonic[p];
                }
                decoder[s, c] = sum / points;
            }
        }

        // Scale it so that sounds from the points come out with a mean power of 1
        double power = 0;
        for (int s = 0; s < speakers; s++) {
            for (int p = 0; p < points; p++) {
                double output = 0;
                for (int c = 0; c < coefficients; c++) {
                    output += decoder[s, c] * harmonics[c * points + p];
                }
                power += output * output;
            }
        }
        double scale = Math.Sqrt(points) / Math.Sqrt(power);

        // The decoder is for N3D input; scale each channel from the normalisation it is in
        double[,] result = new double[isLfe.Length, coefficients];
        for (int c = 0; c < coefficients; c++) {
            int n = metadata.Orders[c], m = Math.Abs(metadata.Degrees[c]);
            double channelScale = scale * NormN3D(n, m) / norm(n, m);
            for (int i = 0, s = 0; i < isLfe.Length; i++) {
                if (!isLfe[i]) {
                    result[i, c] = decoder[s++, c] * channelScale;
                }
            }
        }
        return result;
    }
}
