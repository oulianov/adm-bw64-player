using Cavern.Channels;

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
    public void A51DeviceGetsItsSurroundsRenderedAtTheSides() {
        OutputLayout? layout = CoreAudio.LayoutFromLabels([left, right, center, lfe, leftSurround, rightSurround]);

        Assert.AreEqual(OutputLayout.Surround51, layout);
        CollectionAssert.AreEqual(ChannelPrototype.ref510, layout.Value.ToCavernChannels());
    }

    [TestMethod]
    public void A71DeviceWithRearSurroundLabelsGetsSidesAndRears() {
        OutputLayout? layout = CoreAudio.LayoutFromLabels(
            [left, right, center, lfe, leftSurround, rightSurround, rearSurroundLeft, rearSurroundRight]);

        Assert.AreEqual(OutputLayout.Surround71, layout);
        CollectionAssert.AreEqual(ChannelPrototype.ref710, layout.Value.ToCavernChannels());
    }

    [TestMethod]
    public void HeightSpeakersFollowCavernsLayoutsForTheirCount() {
        CollectionAssert.AreEqual(ChannelPrototype.ref512, OutputLayout.Surround512.ToCavernChannels());
        CollectionAssert.AreEqual(ChannelPrototype.ref714, OutputLayout.Surround714.ToCavernChannels());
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
