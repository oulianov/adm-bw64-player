using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AdmBw64Player.Tests;

/// <summary>
/// How a device description from the system turns into what gets rendered.
/// </summary>
[TestClass]
public class OutputDeviceTests {
    // Core Audio channel labels
    const uint left = 1, right = 2, center = 3, lfe = 4, leftSurround = 5, rightSurround = 6,
        rearSurroundLeft = 33, rearSurroundRight = 34, unknown = uint.MaxValue;

    static readonly uint builtIn = Code("bltn"), bluetooth = Code("blue"), hdmi = Code("hdmi"),
        internalSpeaker = Code("ispk"), headphoneJack = Code("hdpn");

    [TestMethod]
    public void A51DeviceIsRenderedAsTheStandard51Layout() {
        OutputLayout? layout = CoreAudio.LayoutFromLabels([left, right, center, lfe, leftSurround, rightSurround]);

        Assert.AreEqual(OutputLayout.Surround51, layout);
        (Ear.EarLayout rendered, int[] routing) = layout!.Value.ToEar();
        Assert.AreEqual("0+5+0", rendered.Name);
        CollectionAssert.AreEqual(new[] { 0, 1, 2, 3, 4, 5 }, routing);
    }

    [TestMethod]
    public void A71DeviceWithRearSurroundLabelsGetsSidesAndRears() {
        OutputLayout? layout = CoreAudio.LayoutFromLabels(
            [left, right, center, lfe, leftSurround, rightSurround, rearSurroundLeft, rearSurroundRight]);

        Assert.AreEqual(OutputLayout.Surround71, layout);
        // The stream has the rear pair before the side pair, the layout the other way around
        (Ear.EarLayout rendered, int[] routing) = layout!.Value.ToEar();
        Assert.AreEqual("0+7+0", rendered.Name);
        CollectionAssert.AreEqual(new[] { "M+030", "M-030", "M+000", "LFE1", "M+135", "M-135", "M+090", "M-090" },
            routing.Select(channel => rendered.Channels[channel].Name).ToArray());
    }

    [TestMethod]
    public void EveryPresetIsRenderedAsItsOwnStandardLayout() {
        (OutputLayout Layout, string Name)[] expected = [(OutputLayout.Stereo, "0+2+0"), (OutputLayout.Surround51, "0+5+0"),
            (OutputLayout.Surround71, "0+7+0"), (OutputLayout.Surround512, "2+5+0"), (OutputLayout.Surround514, "4+5+0"),
            (OutputLayout.Surround714, "4+7+0")];
        foreach ((OutputLayout layout, string name) in expected) {
            (Ear.EarLayout rendered, int[] routing) = layout.ToEar();
            Assert.AreEqual(name, rendered.Name);
            CollectionAssert.AreEquivalent(Enumerable.Range(0, rendered.Channels.Count).ToArray(), routing, $"{name}: every channel is played once.");
        }
    }

    [TestMethod]
    public void LoudspeakersALayoutHasNoUseForStaySilent() {
        // Quadraphonic: without a centre it is not 5.1, so only the front pair plays
        (Ear.EarLayout quad, int[] quadRouting) = OutputLayout.Of(Speaker.FrontLeft, Speaker.FrontRight, Speaker.BackLeft, Speaker.BackRight).ToEar();
        Assert.AreEqual("0+2+0", quad.Name);
        CollectionAssert.AreEqual(new[] { 0, 1, -1, -1 }, quadRouting);

        // 5.0 has everything of 5.1 but the subwoofer, whose channel then goes nowhere
        (Ear.EarLayout five, int[] fiveRouting) = OutputLayout.Of(Speaker.FrontLeft, Speaker.FrontRight, Speaker.FrontCenter,
            Speaker.SideLeft, Speaker.SideRight).ToEar();
        Assert.AreEqual("0+5+0", five.Name);
        CollectionAssert.AreEqual(new[] { 0, 1, 2, 4, 5 }, fiveRouting);
    }

    [TestMethod]
    public void UnlabeledOrRepeatedChannelsFallBackToStereo() {
        Assert.IsNull(CoreAudio.LayoutFromLabels([unknown, unknown]));
        Assert.IsNull(CoreAudio.LayoutFromLabels([left, left]));
        Assert.AreEqual(OutputLayout.Stereo, new OutputDevice("Aggregate", false, null).Layout);
    }

    [TestMethod]
    public void HeadphonesGetBinauralAndSpeakersGetTheirLayout() {
        Assert.IsTrue(CoreAudio.IsHeadphones(builtIn, headphoneJack, "External Headphones", 2));
        Assert.IsTrue(CoreAudio.IsHeadphones(bluetooth, 0, "WH-1000XM5", 2));
        Assert.IsFalse(CoreAudio.IsHeadphones(bluetooth, 0, "Kitchen Speaker", 2));
        Assert.IsFalse(CoreAudio.IsHeadphones(builtIn, internalSpeaker, "MacBook Pro Speakers", 2));
        Assert.IsFalse(CoreAudio.IsHeadphones(hdmi, 0, "Soundbar", 6));

        Assert.AreEqual(OutputLayout.BinauralHeadphones, new OutputDevice("WH-1000XM5", true, OutputLayout.Stereo).Layout);
        Assert.AreEqual(OutputLayout.Surround51, new OutputDevice("Soundbar", false, OutputLayout.Surround51).Layout);
    }

    static uint Code(string fourCharacters) =>
        (uint)(fourCharacters[0] << 24 | fourCharacters[1] << 16 | fourCharacters[2] << 8 | fourCharacters[3]);
}
