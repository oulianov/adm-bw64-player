// Port of libear src/object_based/gain_calculator_objects.hpp and gain_calculator_objects.cpp.
namespace AdmBw64Player.Ear;

/// <summary>
/// Calculates the gains that render an Objects channel to the loudspeakers of a layout,
/// split into a direct part and a diffuse part that goes through the decorrelators.
/// </summary>
public sealed class GainCalculatorObjects {
    readonly bool[] isLfe;
    readonly PolarExtent polarExtentPanner;
    readonly double[] panned;

    /// <summary>
    /// Make a calculator for a layout, which may have LFE channels; their gains are always 0.
    /// </summary>
    public GainCalculatorObjects(EarLayout layout) {
        isLfe = [.. layout.Channels.Select(channel => channel.IsLfe)];
        PointSourcePanner pointSourcePanner = PointSourcePanner.Configure(layout.WithoutLfe);
        polarExtentPanner = new(pointSourcePanner);
        panned = new double[pointSourcePanner.NumberOfOutputs];
    }

    /// <summary>
    /// Calculate the gains of one block of an object.
    /// </summary>
    /// <param name="metadata">The block's metadata.</param>
    /// <param name="direct">One gain per channel of the layout, overwritten.</param>
    /// <param name="diffuse">One gain per channel of the layout, overwritten.</param>
    public void Calculate(ObjectsTypeMetadata metadata, Span<double> direct, Span<double> diffuse) {
        if (direct.Length != isLfe.Length || diffuse.Length != isLfe.Length) {
            throw new ArgumentException("There must be one direct and one diffuse gain per channel of the layout.");
        }

        // libear leaves Cartesian blocks to its caller, which converts them like this
        metadata = Conversion.ToPolar(metadata);
        polarExtentPanner.Handle(metadata.Position.ToCartesian(), metadata.Width, metadata.Height, metadata.Depth, panned);

        double directGain = metadata.Gain * Math.Sqrt(1 - metadata.Diffuse),
            diffuseGain = metadata.Gain * Math.Sqrt(metadata.Diffuse);
        for (int i = 0, next = 0; i < direct.Length; i++) {
            double gain = isLfe[i] ? 0 : panned[next++];
            direct[i] = gain * directGain;
            diffuse[i] = gain * diffuseGain;
        }
    }
}
