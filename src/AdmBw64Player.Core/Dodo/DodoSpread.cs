namespace AdmBw64Player.Dodo;

/// <summary>
/// What an object with a size is turned into before it is rendered: a part that stays at the object's own place, and
/// a part handed to loudspeakers at fixed places around the room, to more of them the larger the object is.
/// Positions are in the room's own coordinates: x from 0 at the left to 1, y from 0 at the front to 1, z from 0 at
/// the floor to 1.
/// </summary>
sealed class DodoSpread {
    // Positions and sizes are rounded to this many steps per unit, and nothing is ever quite at 1
    const int steps = 32768;

    readonly DodoData data;
    readonly (float X, float Y, float Z)[] speakers;
    // Per level (floor, ceiling), the rows of loudspeakers from front to back, each from left to right
    readonly int[][][] levels;
    // Whether each loudspeaker hangs from the ceiling, and whether it is one of those of the front wall at the floor
    readonly bool[] high, front;
    // Most loudspeakers get a decorrelated version of the object besides the object itself, which is lowered for it:
    // per loudspeaker, which output of the decorrelator and with which sign
    readonly (int Output, float Sign)[] decorrelation;
    // What a decorrelated version is given: with the lowered direct sound, the power stays the same
    const float decorrelatedGain = 0.38729835f;
    // The tables along x and y hold, for each position and size, one value per loudspeaker
    readonly int places, sizes;
    readonly int heights;

    readonly float feedGain, emphasis, emphasisFloor, smallestGain;
    readonly double threshold, smallestSize, steadyExponent, steadyUpTo, exponentAtZero, exponentSlope, steepness, reach,
        ceilingGain, insideUnder, insideFactor, scale, smallestNorm, largestSize;
    readonly double logA, logB, logC, expA, expB, expC;

    readonly double[] gains, across, along, onWalls, inside;
    readonly double[] up = new double[2], rowGains;

    /// <summary>
    /// The names of the constants of the spread, in the order of <see cref="DodoData.SpreadConstants"/>.
    /// </summary>
    internal static readonly string[] ConstantNames = [
        "threshold", "feedGain", "emphasis", "emphasisFloor", "smallestGain", "smallestSize", "steadyExponent", "steadyUpTo",
        "exponentAtZero", "exponentSlope", "steepness", "reach", "ceilingGain", "insideUnder", "insideFactor", "scale", "smallestNorm",
        "largestSize", "sizeSteps", "logA", "logB", "logC", "expA", "expB", "expC",
    ];

    /// <summary>
    /// Number of loudspeakers an object can be handed to.
    /// </summary>
    public int Speakers => speakers.Length;

    public DodoSpread(DodoData data) {
        this.data = data;
        speakers = data.SpreadSpeakers;
        decorrelation = data.SpreadDecorrelation;
        float[] constants = data.SpreadConstants;
        threshold = constants[0];
        feedGain = constants[1];
        emphasis = constants[2];
        emphasisFloor = constants[3];
        smallestGain = constants[4];
        smallestSize = constants[5];
        steadyExponent = constants[6];
        steadyUpTo = constants[7];
        exponentAtZero = constants[8];
        exponentSlope = constants[9];
        steepness = constants[10];
        reach = constants[11];
        ceilingGain = constants[12];
        insideUnder = constants[13];
        insideFactor = constants[14];
        scale = constants[15];
        smallestNorm = constants[16];
        largestSize = constants[17];
        sizes = (int)constants[18];
        (logA, logB, logC) = (constants[19], constants[20], constants[21]);
        (expA, expB, expC) = (constants[22], constants[23], constants[24]);

        int count = speakers.Length;
        if (sizes < 2 || data.SpreadX.Length % (sizes * count) != 0 || data.SpreadY.Length != data.SpreadX.Length ||
            data.SpreadZ.Length % (sizes * 2) != 0 || data.SpreadWalls.Length != 5 * count || data.SizeMap.Length < 4) {
            throw new InvalidDataException("The Dodo tables for objects with a size do not fit each other.");
        }
        places = data.SpreadX.Length / (sizes * count);
        heights = data.SpreadZ.Length / (sizes * 2);
        high = [.. speakers.Select(speaker => speaker.Z > 0)];
        front = [.. speakers.Select(speaker => speaker.Z == 0 && speaker.Y == 0)];
        levels = [.. Enumerable.Range(0, count).GroupBy(k => high[k]).OrderBy(level => level.Key).Select(level =>
            level.GroupBy(k => speakers[k].Y).OrderBy(row => row.Key).Select(row => row.OrderBy(k => speakers[k].X).ToArray()).ToArray())];
        if (levels.Length != 2) {
            throw new InvalidDataException("The Dodo loudspeakers for objects with a size are not on a floor and a ceiling.");
        }
        gains = new double[count];
        across = new double[count];
        along = new double[count];
        inside = new double[count];
        onWalls = new double[count];
        rowGains = new double[levels.Max(level => level.Length)];
    }

    /// <summary>
    /// Where a loudspeaker is.
    /// </summary>
    public (float X, float Y, float Z) Position(int speaker) => speakers[speaker];

    /// <summary>
    /// The output of the decorrelator a loudspeaker gets, or -1 for none.
    /// </summary>
    public int DecorrelatorOutput(int speaker) => decorrelation[speaker].Output;

    /// <summary>
    /// Split an object of a size above 0.
    /// </summary>
    /// <param name="feeds">Receives the gain of the object's sound in each loudspeaker.</param>
    /// <param name="decorrelated">Receives the gain, with its sign, of the decorrelator's output that each
    /// loudspeaker gets (see <see cref="DecorrelatorOutput"/>).</param>
    /// <returns>The gain of what stays at the object's own place.</returns>
    public float Split(float x, float y, float z, float size, float[] feeds, float[] decorrelated) {
        size = Math.Min(size, 1);
        // Small objects move over to the loudspeakers gradually
        float keep = 0, handed = 1;
        if (size < threshold) {
            (float sine, float cosine) = MathF.SinCos(size * MathF.PI / (float)(threshold + threshold));
            (keep, handed) = (cosine * cosine, sine * sine);
        }
        Pan(x, y, z, size);

        // Larger objects lose some level, and lose it away from the front
        float frontPower = 0, otherPower = 0;
        for (int k = 0; k < feeds.Length; k++) {
            feeds[k] = (float)gains[k] * handed;
            if (front[k]) {
                frontPower += feeds[k] * feeds[k];
            } else {
                otherPower += feeds[k] * feeds[k];
            }
        }
        float frontGain = 1, otherGain = 1;
        if (frontPower + otherPower > emphasisFloor) {
            float loss = MathF.Pow(10, size * -emphasis / 20);
            frontGain = MathF.Sqrt(loss * loss * (frontPower + otherPower) / (frontPower + loss * loss * otherPower));
            otherGain = loss * frontGain;
        }
        for (int k = 0; k < feeds.Length; k++) {
            float gain = feeds[k] * (front[k] ? frontGain : otherGain);
            (int output, float sign) = decorrelation[k];
            if (gain < smallestGain) {
                (feeds[k], decorrelated[k]) = (0, 0);
            } else if (output >= 0) {
                (feeds[k], decorrelated[k]) = (gain * feedGain, gain * decorrelatedGain * sign);
            } else {
                (feeds[k], decorrelated[k]) = (gain, 0);
            }
        }
        return keep;
    }

    /// <summary>
    /// The gains of an object in the loudspeakers alone, with a total power of one.
    /// </summary>
    void Pan(float x, float y, float z, float size) {
        double placeX = Rounded(x) / (double)steps, placeY = Rounded(y) / (double)steps, placeZ = Rounded(Math.Max(z, 0)) / (double)steps;
        double asked = Rounded(size) / (double)steps, spread = 0;
        if (asked > 0) {
            // The size that counts grows slower than the size asked for
            float[] map = data.SizeMap;
            int k = 0;
            while (k + 4 < map.Length && map[k + 2] < asked) {
                k += 2;
            }
            spread = map[k + 1] + (asked - map[k]) / (map[k + 2] - map[k]) * (map[k + 3] - map[k + 1]);
        }
        if (spread < smallestSize) {
            Point(placeX, placeY, placeZ);
        } else {
            Sized(placeX, placeY, placeZ, spread);
        }
    }

    static int Rounded(float value) => Math.Min((int)(value * steps + .5f), steps - 1);

    /// <summary>
    /// An object without a size: between the two loudspeakers around it in its row, the two rows around it, and
    /// the floor and the ceiling, each time keeping the power.
    /// </summary>
    void Point(double x, double y, double z) {
        Array.Clear(gains);
        double floor = 1, ceiling = 0;
        if ((int)(z * steps) >= steps - 1) {
            (floor, ceiling) = (0, 1);
        } else if (z > 0) {
            (ceiling, floor) = Math.SinCos(z * (Math.PI / 2));
        }
        for (int level = 0; level < levels.Length; level++) {
            int[][] rows = levels[level];
            int last = rows.Length - 1;
            Array.Clear(rowGains);
            if (y <= speakers[rows[0][0]].Y) {
                rowGains[0] = 1;
            } else if (speakers[rows[last][0]].Y < y) {
                rowGains[last] = 1;
            } else {
                int row = 0;
                while (row < last - 1 && speakers[rows[row + 1][0]].Y < y) {
                    row++;
                }
                double from = speakers[rows[row][0]].Y, to = speakers[rows[row + 1][0]].Y;
                (rowGains[row + 1], rowGains[row]) = Math.SinCos((y - from) / (to - from) * (Math.PI / 2));
            }
            for (int row = 0; row < rows.Length; row++) {
                int[] line = rows[row];
                double gain = rowGains[row] * (level == 0 ? floor : ceiling);
                int end = line.Length - 1;
                if (x <= speakers[line[0]].X) {
                    gains[line[0]] = gain;
                } else if (speakers[line[end]].X <= x) {
                    gains[line[end]] = gain;
                } else {
                    int k = 0;
                    while (k < end - 1 && speakers[line[k + 1]].X < x) {
                        k++;
                    }
                    double from = speakers[line[k]].X, to = speakers[line[k + 1]].X;
                    (double right, double left) = Math.SinCos((x - from) / (to - from) * (Math.PI / 2));
                    gains[line[k]] = left * gain;
                    gains[line[k + 1]] = right * gain;
                }
            }
        }
    }

    /// <summary>
    /// An object with a size. Along each axis a table says how the object spreads over the loudspeakers; the product
    /// of the three is the object inside the room. Walls the object reaches hold a share of it by themselves. Both
    /// are mixed and flattened by a root, so that a large object is nearly even over the loudspeakers.
    /// </summary>
    void Sized(double x, double y, double z, double size) {
        double exponent = size <= steadyUpTo ? steadyExponent : exponentAtZero - exponentSlope * size;
        Axis(data.SpreadX, speakers.Length, x, places - 1, size, across);
        Axis(data.SpreadY, speakers.Length, y, places - 1, size, along);
        Axis(data.SpreadZ, 2, z, heights - 1, size, up);

        // On the walls at the left and right, at the front and back, and on the ceiling
        double left = Wall(-x, size), right = Wall(1 - x, size), ahead = Wall(-y, size), behind = Wall(1 - y, size);
        double above = Wall(1 - z, size) * ceilingGain;
        float[] walls = data.SpreadWalls;
        int count = speakers.Length;
        double wallPower = 0, insidePower = 0;
        for (int k = 0; k < count; k++) {
            double height = up[high[k] ? 1 : 0];
            double sides = Power(left * walls[k], exponent) + Power(right * walls[count + k], exponent);
            double ends = Power(ahead * walls[2 * count + k], exponent) + Power(behind * walls[3 * count + k], exponent);
            double top = Power(above * walls[4 * count + k], exponent);
            onWalls[k] = top * across[k] * along[k] + sides * along[k] * height + ends * across[k] * height;
            inside[k] = across[k] * along[k] * height;
            wallPower += onWalls[k] * onWalls[k];
            insidePower += inside[k] * inside[k];
        }
        double wallNorm = 1 / Math.Max(Math.Sqrt(wallPower), smallestNorm), insideNorm = 1 / Math.Max(Math.Sqrt(insidePower), smallestNorm);

        // Close to a wall, or reaching one, the inside counts for less
        double nearest = Math.Min(Math.Min(Math.Min(x, 1 - x), Math.Min(y, 1 - y)), 1 - z);
        double share = 1;
        if (size >= nearest * reach || nearest * reach <= insideUnder) {
            share = nearest * reach / size * (nearest * insideFactor) * (nearest * insideFactor);
        }
        double power = 0;
        for (int k = 0; k < count; k++) {
            double mixed = (onWalls[k] * wallNorm + share * inside[k] * insideNorm) * scale;
            gains[k] = Power(mixed, 1 / exponent);
            power += gains[k] * gains[k];
        }
        double norm = 1 / Math.Max(Math.Sqrt(power), smallestNorm);
        for (int k = 0; k < count; k++) {
            gains[k] *= norm;
        }
    }

    // The smallest number a single-precision float holds in full
    const double smallestFloat = 1.1754944e-38;

    /// <summary>
    /// One row of an axis table for a position and a size between those the table has: the four rows around are
    /// weighted by the smaller of their weights along the two, and the weights made to add up to one.
    /// </summary>
    void Axis(float[] table, int columns, double at, int intervals, double size, double[] result) {
        // In single precision, as the remainders just under the last position show in the result
        float place = (float)at, wide = (float)size;
        float step = 1f / intervals, sizeStep = (float)(largestSize / (sizes - 1));
        Cell(place, intervals, step, (int)(place * intervals), out int place0, out int place1, out float placeMix);
        Cell(wide, sizes - 1, sizeStep, (int)(2 * (wide * (float)(1 / (largestSize + largestSize))) * (sizes - 1)), out int size0, out int size1, out float sizeMix);
        float w00 = Math.Min(1 - placeMix, 1 - sizeMix), w10 = Math.Min(placeMix, 1 - sizeMix), w01 = Math.Min(1 - placeMix, sizeMix),
            w11 = Math.Min(placeMix, sizeMix);
        double total = (double)w00 + w10 + w01 + w11;
        int r00 = (place0 * sizes + size0) * columns, r10 = (place1 * sizes + size0) * columns, r01 = (place0 * sizes + size1) * columns,
            r11 = (place1 * sizes + size1) * columns;
        for (int k = 0; k < columns; k++) {
            result[k] = w00 / total * table[r00 + k] + w10 / total * table[r10 + k] + w01 / total * table[r01 + k] + w11 / total * table[r11 + k];
        }
    }

    static void Cell(float value, int intervals, float step, int index, out int low, out int high, out float mix) {
        if (index >= intervals) {
            (low, high, mix) = (intervals, intervals, 0);
        } else {
            (low, high, mix) = (index, index + 1, Math.Max((value - step * index) / step, 0));
        }
    }

    /// <summary>
    /// How much of an object of a size is on a wall at a distance: all of it at the wall, none from four sizes away.
    /// </summary>
    double Wall(double distance, double size) {
        double ratio = distance * reach / size;
        if (Math.Abs(distance * reach) > size) {
            return 0;
        }
        ratio *= ratio;
        return Exp2(ratio * ratio * steepness);
    }

    // Powers are taken through rough approximations of the logarithm and the exponential, which the result follows
    double Power(double value, double exponent) => value < smallestFloat ? 0 : Exp2(exponent * Log2(value));

    double Log2(double value) {
        long bits = BitConverter.DoubleToInt64Bits(value);
        int exponent = (int)(bits >> 52 & 0x7ff) - 1022;
        double mantissa = BitConverter.Int64BitsToDouble(bits & ~(0x7ffL << 52) | 1022L << 52);
        return mantissa * logA + logB + logC * mantissa * mantissa + exponent;
    }

    double Exp2(double value) {
        double whole = Math.Floor(value), rest = value - whole;
        return Math.ScaleB(1 + rest * (expA + rest * (expB + rest * expC)), (int)whole);
    }
}
