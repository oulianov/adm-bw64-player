using System.Text.Json;
using AdmBw64Player.Ear;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AdmBw64Player.Tests;

[TestClass]
public class GainsPointSourceTests {
    static readonly JsonElement fixture = GainsFixture.Load("point_source");

    [TestMethod]
    public void FixtureCoversEveryLayout() {
        string[] covered = [.. fixture.GetProperty("layouts").EnumerateObject().Select(layout => layout.Name)];
        string[] expected = [.. Bs2051.Names, GainsFixture.Bear];
        CollectionAssert.AreEquivalent(expected, covered);
    }

    [TestMethod]
    public void GainsOverTheSphereMatchTheReference() {
        double[][] positions = [.. fixture.GetProperty("positions").EnumerateArray().Select(GainsFixture.Doubles)];
        foreach (JsonProperty layout in fixture.GetProperty("layouts").EnumerateObject()) {
            PointSourcePanner panner = PointSourcePanner.Configure(GainsFixture.Layout(layout.Name).WithoutLfe);
            double[] digests = GainsFixture.Doubles(layout.Value.GetProperty("digests"));
            Assert.AreEqual(positions.Length, digests.Length);
            for (int i = 0; i < positions.Length; i++) {
                double[]? gains = panner.Handle(Geometry.Cart(positions[i][0], positions[i][1]));
                Assert.IsNotNull(gains, $"{layout.Name} at {positions[i][0]}, {positions[i][1]}");
                Assert.AreEqual(panner.NumberOfOutputs, gains.Length);
                Assert.AreEqual(digests[i], GainsFixture.Digest(gains), GainsFixture.Tolerance,
                    $"{layout.Name} at {positions[i][0]}, {positions[i][1]}");
            }
        }
    }

    [TestMethod]
    public void GainsAtLoudspeakersAndBetweenThemMatchTheReference() {
        foreach (JsonProperty layout in fixture.GetProperty("layouts").EnumerateObject()) {
            PointSourcePanner panner = PointSourcePanner.Configure(GainsFixture.Layout(layout.Name).WithoutLfe);
            foreach (JsonElement position in layout.Value.GetProperty("full").EnumerateArray()) {
                double azimuth = position[0].GetDouble(), elevation = position[1].GetDouble();
                GainsFixture.AssertSparse(position[2], panner.Handle(Geometry.Cart(azimuth, elevation)),
                    $"{layout.Name} at {azimuth}, {elevation}");
            }
        }
    }

    [TestMethod]
    public void DistanceDoesNotChangeTheGains() {
        PointSourcePanner panner = PointSourcePanner.Configure(Bs2051.Get("4+5+0").WithoutLfe);
        JsonElement position = fixture.GetProperty("layouts").GetProperty("4+5+0").GetProperty("full")[10];
        Vec3 direction = Geometry.Cart(position[0].GetDouble(), position[1].GetDouble());
        GainsFixture.AssertSparse(position[2], panner.Handle(direction * 0.25), "near");
        GainsFixture.AssertSparse(position[2], panner.Handle(direction * 7), "far");
    }

    /// <summary>
    /// The BS.2051 layouts use facets worked out in advance; a layout under another name gets them from
    /// the convex hull search. Both must lead to the same panning.
    /// </summary>
    [TestMethod]
    public void KnownFacetsPanLikeTheConvexHull() {
        double[][] positions = [.. fixture.GetProperty("positions").EnumerateArray().Select(GainsFixture.Doubles)];
        foreach (string name in Bs2051.Names.Where(name => name != "0+2+0")) {
            EarLayout layout = Bs2051.Get(name).WithoutLfe;
            PointSourcePanner known = PointSourcePanner.Configure(layout);
            PointSourcePanner searched = PointSourcePanner.Configure(new("searched", layout.Channels));
            foreach (double[] position in positions) {
                Vec3 direction = Geometry.Cart(position[0], position[1]);
                GainsFixture.AssertGains(known.Handle(direction), searched.Handle(direction),
                    $"{name} at {position[0]}, {position[1]}");
            }
        }
    }

    [TestMethod]
    public void LayoutsWithLfeAreRefused() =>
        Assert.ThrowsException<ArgumentException>(() => PointSourcePanner.Configure(Bs2051.Get("0+5+0")));
}
