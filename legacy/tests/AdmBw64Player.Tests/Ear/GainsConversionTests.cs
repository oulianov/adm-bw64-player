using System.Text.Json;
using AdmBw64Player.Ear;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AdmBw64Player.Tests;

[TestClass]
public class GainsConversionTests {
    static readonly JsonElement fixture = GainsFixture.Load("conversion");

    static double[][] Rows(string name) => [.. fixture.GetProperty(name).EnumerateArray().Select(GainsFixture.Doubles)];

    [TestMethod]
    public void CartesianPointsConvertLikeTheReference() {
        foreach (double[] row in Rows("cartToPolar")) {
            PolarPosition polar = Conversion.PointCartToPolar(new(row[0], row[1], row[2]));
            GainsFixture.AssertGains(row.AsSpan(3), [polar.Azimuth, polar.Elevation, polar.Distance],
                $"{row[0]}, {row[1]}, {row[2]}");
        }
    }

    [TestMethod]
    public void PolarPointsConvertLikeTheReference() {
        foreach (double[] row in Rows("polarToCart")) {
            CartesianPosition cartesian = Conversion.PointPolarToCart(new(row[0], row[1], row[2]));
            GainsFixture.AssertGains(row.AsSpan(3), [cartesian.X, cartesian.Y, cartesian.Z], $"{row[0]}, {row[1]}, {row[2]}");
        }
    }

    [TestMethod]
    public void CartesianBlocksConvertToPolarLikeTheReference() {
        foreach (double[] row in Rows("extentCartToPolar")) {
            ObjectsTypeMetadata cartesian = new() {
                Cartesian = true, CartesianPosition = new(row[0], row[1], row[2]), Width = row[3], Height = row[4],
                Depth = row[5], Gain = 0.5, Diffuse = 0.25,
            };
            ObjectsTypeMetadata polar = Conversion.ToPolar(cartesian);
            Assert.IsFalse(polar.Cartesian);
            GainsFixture.AssertGains(row.AsSpan(6), [polar.Position.Azimuth, polar.Position.Elevation,
                polar.Position.Distance, polar.Width, polar.Height, polar.Depth], string.Join(' ', row[..6]));

            // Only the position and extent change
            Assert.AreEqual(cartesian with { Cartesian = false, Position = polar.Position, Width = polar.Width,
                Height = polar.Height, Depth = polar.Depth }, polar);
        }
    }

    [TestMethod]
    public void PolarBlocksConvertToCartesianLikeTheReference() {
        foreach (double[] row in Rows("extentPolarToCart")) {
            ObjectsTypeMetadata polar = new() {
                Position = new(row[0], row[1], row[2]), Width = row[3], Height = row[4], Depth = row[5],
            };
            ObjectsTypeMetadata cartesian = Conversion.ToCartesian(polar);
            Assert.IsTrue(cartesian.Cartesian);
            GainsFixture.AssertGains(row.AsSpan(6), [cartesian.CartesianPosition.X, cartesian.CartesianPosition.Y,
                cartesian.CartesianPosition.Z, cartesian.Width, cartesian.Height, cartesian.Depth], string.Join(' ', row[..6]));
        }
    }

    [TestMethod]
    public void BlocksAlreadyInTheWantedFormAreReturnedUnchanged() {
        ObjectsTypeMetadata polar = new() { Position = new(40, 10, 0.5), Width = 30, Depth = 0.2 };
        Assert.AreSame(polar, Conversion.ToPolar(polar));
        ObjectsTypeMetadata cartesian = new() { Cartesian = true, CartesianPosition = new(0.4, 0.1, 0.5), Width = 0.3 };
        Assert.AreSame(cartesian, Conversion.ToCartesian(cartesian));
    }
}
