using System.Text.Json;
using AdmBw64Player.Ear;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AdmBw64Player.Tests;

[TestClass]
public class GainsHoaTests {
    static readonly JsonElement fixture = GainsFixture.Load("hoa");

    /// <summary>
    /// Orders 1 to 3 in SN3D, N3D and FuMa on stereo, 5.1 and 5.1.4, and a few other layouts and channel orders.
    /// </summary>
    [TestMethod]
    public void DecodeMatricesMatchTheReference() {
        Dictionary<string, GainCalculatorHoa> calculators = [];
        foreach (JsonElement expected in fixture.GetProperty("cases").EnumerateArray()) {
            string layout = expected.GetProperty("layout").GetString()!;
            if (!calculators.TryGetValue(layout, out GainCalculatorHoa? calculator)) {
                calculators[layout] = calculator = new(Bs2051.Get(layout));
            }
            HoaTypeMetadata metadata = new() {
                Orders = [.. expected.GetProperty("orders").EnumerateArray().Select(order => order.GetInt32())],
                Degrees = [.. expected.GetProperty("degrees").EnumerateArray().Select(degree => degree.GetInt32())],
                Normalization = expected.GetProperty("normalization").GetString()!,
            };
            double[,] matrix = calculator.Calculate(metadata);

            string what = $"{layout}, {metadata.Normalization}, orders {string.Join(' ', metadata.Orders)}";
            JsonElement rows = expected.GetProperty("matrix");
            Assert.AreEqual(rows.GetArrayLength(), matrix.GetLength(0), what);
            Assert.AreEqual(metadata.Orders.Count, matrix.GetLength(1), what);
            for (int row = 0; row < matrix.GetLength(0); row++) {
                double[] actual = [.. Enumerable.Range(0, matrix.GetLength(1)).Select(column => matrix[row, column])];
                GainsFixture.AssertGains(GainsFixture.Doubles(rows[row]), actual, $"{what}, loudspeaker {row}");
            }
        }
    }

    [TestMethod]
    public void BadMetadataIsRefused() {
        GainCalculatorHoa calculator = new(Bs2051.Get("0+5+0"));
        Assert.ThrowsException<ArgumentException>(() => calculator.Calculate(new() { Orders = [0, 1], Degrees = [0] }));
        Assert.ThrowsException<ArgumentException>(() => calculator.Calculate(new() { Orders = [1], Degrees = [2] }));
        Assert.ThrowsException<ArgumentException>(() =>
            calculator.Calculate(new() { Orders = [0], Degrees = [0], Normalization = "other" }));
        Assert.ThrowsException<ArgumentException>(() =>
            calculator.Calculate(new() { Orders = [4], Degrees = [0], Normalization = "FuMa" }));
    }
}
