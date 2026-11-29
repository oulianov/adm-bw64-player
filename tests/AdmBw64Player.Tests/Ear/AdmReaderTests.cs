using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;

using AdmBw64Player.Ear;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AdmBw64Player.Tests;

/// <summary>
/// Checks the ADM reader against the reference renderer: the adm_*.json fixtures hold what its parser and item
/// selection make of the adm_*.xml documents. What the reference does not do is checked against values written by hand.
/// </summary>
[TestClass]
public class AdmReaderTests {
    const int sampleRate = 48000;
    const double tolerance = 1e-9;

    [DataTestMethod]
    [DataRow("scene", DisplayName = "A programme with beds, objects, nested objects, a silent track and HOA")]
    [DataRow("programmes", DisplayName = "The programme with the lowest ID, without complementary objects")]
    [DataRow("no_programme", DisplayName = "All objects when there is no programme")]
    [DataRow("chna_formats", DisplayName = "Tracks of the chna chunk when there are no objects")]
    [DataRow("chna_common", DisplayName = "Common definitions referenced by the chna chunk alone")]
    [DataRow("timing", DisplayName = "Block times with rounding errors, fixed as the reference fixes them")]
    public void SelectsTheSameItemsAsTheReference(string name) {
        (string? axml, byte[] chna, JsonElement expected) = Fixture(name);
        int channels = expected.GetProperty("channels").GetInt32();

        AdmScene scene = AdmReader.Parse(axml, chna, channels, sampleRate);

        Assert.AreEqual(channels, scene.Channels);
        Assert.AreEqual(sampleRate, scene.SampleRate);
        AssertItems(expected, scene);
    }

    [TestMethod]
    public void NestedObjectStartsAtItsOwnStartAndLastsWithoutAnEnd() {
        (string? axml, byte[] chna, JsonElement expected) = Fixture("scene");
        AdmScene scene = AdmReader.Parse(axml, chna, expected.GetProperty("channels").GetInt32(), sampleRate);

        // "Guitar Echo" is nested two levels deep, starts at 5 s and has neither a duration nor timed blocks
        ObjectsItem echo = scene.Items.OfType<ObjectsItem>().Single(item => item.Channel == 13);

        Assert.IsNull(ObjectsTimeline.At(echo.Blocks, 4.9).To, "The object should be silent before its start.");
        Assert.AreSame(echo.Blocks[0], ObjectsTimeline.At(echo.Blocks, 5.1).To);
        Assert.AreSame(echo.Blocks[0], ObjectsTimeline.At(echo.Blocks, 100000).To);
    }

    [TestMethod]
    public void DolbyBed712BecomesTheCommonDefinitions712Pack() {
        (string? axml, byte[] chna, _) = Fixture("dolby_712");

        AdmScene scene = AdmReader.Parse(axml, chna, 12, sampleRate);

        Assert.AreEqual(12, scene.Items.Count);
        AssertBed(scene, "AP_00010016", ("M+030", 30, 0), ("M-030", -30, 0), ("M+000", 0, 0), ("LFE", 0, -30), ("M+090", 90, 0),
            ("M-090", -90, 0), ("M+135", 135, 0), ("M-135", -135, 0), ("U+090", 90, 30), ("U-090", -90, 30));
        CollectionAssert.AreEqual(new[] {
            "RoomCentricLeft", "RoomCentricRight", "RoomCentricCenter", "RoomCentricLFE", "RoomCentricLeftSideSurround",
            "RoomCentricRightSideSurround", "RoomCentricLeftRearSurround", "RoomCentricRightRearSurround",
            "RoomCentricLeftTopSurround", "RoomCentricRightTopSurround", "Lead Vocal", "Synth Pad",
        }, scene.ChannelNames.ToArray());

        // The objects keep their Cartesian positions and Dolby's private elements are skipped
        ObjectsItem vocal = (ObjectsItem)scene.Items[10], pad = (ObjectsItem)scene.Items[11];
        Assert.AreEqual(10, vocal.Channel);
        Assert.AreEqual(11, pad.Channel);
        ObjectsBlock block = pad.Blocks.Single();
        Assert.IsTrue(block.Metadata.Cartesian);
        Assert.AreEqual(new CartesianPosition(0.25, -0.4, 1), block.Metadata.CartesianPosition);
        Assert.AreEqual(0.0, block.Start);
        Assert.AreEqual(90.0, block.Duration);
        Assert.AreEqual(0.0, block.InterpolationLength);
    }

    [TestMethod]
    public void DolbyBed71BecomesTheCommonDefinitions71Pack() {
        (string? axml, byte[] chna, _) = Fixture("dolby_71");

        AdmScene scene = AdmReader.Parse(axml, chna, 8, sampleRate);

        Assert.AreEqual(8, scene.Items.Count);
        AssertBed(scene, "AP_0001000f", ("M+030", 30, 0), ("M-030", -30, 0), ("M+000", 0, 0), ("LFE", 0, -30), ("M+090", 90, 0),
            ("M-090", -90, 0), ("M+135", 135, 0), ("M-135", -135, 0));
    }

    [DataTestMethod]
    [DataRow("SideSurround", "ss", DisplayName = "Surrounds named as the EAR Production Suite expects")]
    [DataRow("Surround", "s", DisplayName = "Surrounds named Ls and Rs")]
    public void DolbyBed51BecomesTheCommonDefinitions51Pack(string surroundName, string surroundLabel) {
        (string? axml, byte[] chna, _) = Fixture("dolby_51");
        axml = axml!.Replace("SideSurround", surroundName).Replace("RC_Lss", "RC_L" + surroundLabel).Replace("RC_Rss", "RC_R" + surroundLabel);

        AdmScene scene = AdmReader.Parse(axml, chna, 6, sampleRate);

        Assert.AreEqual(6, scene.Items.Count);
        AssertBed(scene, "AP_00010003", ("M+030", 30, 0), ("M-030", -30, 0), ("M+000", 0, 0), ("LFE", 0, -30), ("M+110", 110, 0),
            ("M-110", -110, 0));
    }

    [TestMethod]
    public void BedWithAnUnknownChannelKeepsItsOwnPositions() {
        (string? axml, byte[] chna, _) = Fixture("dolby_51");
        axml = axml!.Replace("RoomCentricLeftSideSurround", "Balcony").Replace("RC_Lss", "BAL");

        AdmScene scene = AdmReader.Parse(axml, chna, 6, sampleRate);

        DirectSpeakersTypeMetadata balcony = ((DirectSpeakersItem)scene.Items[4]).Metadata;
        Assert.IsNull(balcony.Polar);
        Assert.AreEqual(new CartesianSpeakerPosition(-1, 0, 0), balcony.Cartesian);
        CollectionAssert.AreEqual(new[] { "BAL" }, balcony.SpeakerLabels.ToArray());
        Assert.AreEqual("AP_00011001", balcony.AudioPackFormatId);
        Assert.IsNull(((DirectSpeakersItem)scene.Items[3]).Metadata.LowPass, "Dolby's LFE has no frequency element of its own.");
    }

    [DataTestMethod]
    [DataRow(1, 0u, "M+000", "AP_00010001")]
    [DataRow(2, 0u, "M+030 M-030", "AP_00010002")]
    [DataRow(6, 0u, "M+030 M-030 M+000 LFE1 M+110 M-110", "AP_00010003")]
    [DataRow(8, 0u, "M+030 M-030 M+000 LFE1 M+135 M-135 M+090 M-090", "AP_0001000f")]
    [DataRow(10, 0u, "M+030 M-030 M+000 LFE1 M+110 M-110 U+030 U-030 U+110 U-110", "AP_00010005")]
    [DataRow(12, 0u, "M+030 M-030 M+000 LFE1 M+135 M-135 M+090 M-090 U+045 U-045 U+135 U-135", "AP_00010017")]
    [DataRow(6, 0x60Fu, "M+030 M-030 M+000 LFE1 M+110 M-110", "AP_00010003", DisplayName = "5.1 with side surrounds")]
    [DataRow(8, 0x503Fu, "M+030 M-030 M+000 LFE1 M+110 M-110 U+030 U-030", "AP_00010004", DisplayName = "5.1.2")]
    [DataRow(4, 0x33u, "M+030 M-030 M+110 M-110", null, DisplayName = "Quadraphonic, which has no pack")]
    [DataRow(3, 0xBu, "M+030 M-030 LFE1", null, DisplayName = "2.1 from its mask")]
    public void PlainWaveBecomesLoudspeakerChannels(int channels, uint mask, string labels, string? pack) {
        AdmScene scene = AdmReader.Parse(null, null, channels, 44100, mask);

        Assert.AreEqual(44100, scene.SampleRate);
        DirectSpeakersItem[] items = [.. scene.Items.Cast<DirectSpeakersItem>()];
        CollectionAssert.AreEqual(Enumerable.Range(0, channels).ToArray(), items.Select(item => item.Channel).ToArray());
        Assert.AreEqual(labels, string.Join(' ', items.Select(item => item.Metadata.SpeakerLabels.Single())));
        foreach (DirectSpeakersItem item in items) {
            string label = item.Metadata.SpeakerLabels[0];
            Assert.AreEqual(pack, item.Metadata.AudioPackFormatId);
            Assert.AreEqual(label == "LFE1" ? 120.0 : (double?)null, item.Metadata.LowPass, label);
            if (label != "LFE1") {
                // BS.2051 labels spell out the nominal position: layer, then signed azimuth
                Assert.AreEqual(double.Parse(label[1..], CultureInfo.InvariantCulture), item.Metadata.Polar!.Azimuth, label);
                Assert.AreEqual(label[0] == 'U' ? 30.0 : 0.0, item.Metadata.Polar.Elevation, label);
            }
        }
    }

    [DataTestMethod]
    [DataRow(9, 0u, DisplayName = "No usual layout for the channel count")]
    [DataRow(6, 0x3u, DisplayName = "Mask for fewer channels than the file has")]
    [DataRow(2, 0x80000001u, DisplayName = "Mask with a loudspeaker that is not known")]
    public void PlainWaveWithAnUnknownLayoutIsNotSupported(int channels, uint mask) =>
        Assert.ThrowsException<NotSupportedException>(() => AdmReader.Parse(null, null, channels, sampleRate, mask));

    [TestMethod]
    public void BothTimeFormatsGiveTheSameTimes() {
        // 61.5 s, 1.5 s, 0.25 s and 0.125 s, first as decimals and then as sample counts at 48 kHz
        string decimalTimes = ObjectDocument(" start=\"00:01:01.50000\"", "",
            " rtime=\"00:00:01.50000\" duration=\"00:00:00.25000\"", "<jumpPosition interpolationLength=\"0.125\">1</jumpPosition>");
        string sampleTimes = ObjectDocument(" start=\"00:01:01.24000S48000\"", "",
            " rtime=\"00:00:01.24000S48000\" duration=\"00:00:00.12000S48000\"", "<jumpPosition interpolationLength=\"0.125\">1</jumpPosition>");

        foreach (string document in new[] { decimalTimes, sampleTimes }) {
            ObjectsBlock block = ((ObjectsItem)AdmReader.Parse(document, ObjectChna, 1, sampleRate).Items.Single()).Blocks.Single();
            Assert.AreEqual(63.0, block.Start!.Value, tolerance);
            Assert.AreEqual(0.25, block.Duration!.Value, tolerance);
            Assert.AreEqual(0.125, block.InterpolationLength!.Value, tolerance);
        }
    }

    [TestMethod]
    public void GainsInDecibelsAndOfTheObjectAreFoldedIntoTheBlocks() {
        // -6 dB on the block, 0.5 on the object and -20 dB on the object that contains it
        string document = ObjectDocument("", "<gain>0.5</gain>", "", "<gain gainUnit=\"dB\">-6.0</gain>")
            .Replace("</audioFormatExtended>", "<audioObject audioObjectID=\"AO_1000\" audioObjectName=\"Group\">" +
                "<audioObjectIDRef>AO_1001</audioObjectIDRef><gain gainUnit=\"dB\">-20</gain></audioObject></audioFormatExtended>");

        ObjectsItem item = (ObjectsItem)AdmReader.Parse(document, ObjectChna, 1, sampleRate).Items.Single();

        Assert.AreEqual(Math.Pow(10, -6.0 / 20) * 0.5 * 0.1, item.Blocks.Single().Metadata.Gain, tolerance);
    }

    [TestMethod]
    public void MutedObjectIsSilent() {
        string objects = ObjectDocument("", "<mute>1</mute>", "", "<gain>0.8</gain>");
        Assert.AreEqual(0.0, ((ObjectsItem)AdmReader.Parse(objects, ObjectChna, 1, sampleRate).Items.Single()).Blocks.Single().Metadata.Gain);

        // A muted bed has no gain to set to zero, so its channels are left out
        string bed = Document("<audioObject audioObjectID=\"AO_1001\" audioObjectName=\"Bed\"><audioPackFormatIDRef>AP_00010002" +
            "</audioPackFormatIDRef><audioTrackUIDRef>ATU_00000001</audioTrackUIDRef><audioTrackUIDRef>ATU_00000002</audioTrackUIDRef>" +
            "<mute>1</mute></audioObject>");
        byte[] chna = Chna((1, "ATU_00000001", "AT_00010001_01", "AP_00010002"), (2, "ATU_00000002", "AT_00010002_01", "AP_00010002"));
        Assert.AreEqual(0, AdmReader.Parse(bed, chna, 2, sampleRate).Items.Count);
        Assert.AreEqual(2, AdmReader.Parse(bed.Replace("<mute>1</mute>", "<mute>0</mute>"), chna, 2, sampleRate).Items.Count);
    }

    [TestMethod]
    public void ChnaMayReferToChannelFormatsDirectly() {
        // BS.2076-2: no stream or track formats, and here not even audioTrackUID elements
        AdmScene objects = AdmReader.Parse(ObjectDocument("", "", "", ""), ObjectChna, 1, sampleRate);
        Assert.AreEqual(new PolarPosition(20, 10, 1), ((ObjectsItem)objects.Items.Single()).Blocks.Single().Metadata.Position);
        CollectionAssert.AreEqual(new[] { "Solo" }, objects.ChannelNames.ToArray());

        AdmScene stereo = AdmReader.Parse(null, Chna((2, "ATU_00000001", "AC_00010001", "AP_00010002"),
            (1, "ATU_00000002", "AC_00010002", "AP_00010002")), 2, sampleRate);
        CollectionAssert.AreEqual(new[] { 1, 0 }, stereo.Items.Cast<DirectSpeakersItem>().Select(item => item.Channel).ToArray());
        CollectionAssert.AreEqual(new[] { "FrontRight", "FrontLeft" }, stereo.ChannelNames.ToArray());
    }

    [TestMethod]
    public void AProgrammeMayListAContentThatWasLeftOut() {
        // Exports of Cavern without bed channels: the programme still lists the content for channels, which is not there
        string document = ObjectDocument("", "", "", "").Replace("<audioObject ",
            "<audioProgramme audioProgrammeID=\"APR_1001\" audioProgrammeName=\"Export\"><audioContentIDRef>ACO_1001</audioContentIDRef>" +
            "<audioContentIDRef>ACO_1002</audioContentIDRef></audioProgramme><audioContent audioContentID=\"ACO_1002\" " +
            "audioContentName=\"Objects\"><audioObjectIDRef>AO_1001</audioObjectIDRef></audioContent><audioObject ");

        AdmScene scene = AdmReader.Parse(document, ObjectChna, 1, sampleRate);

        Assert.AreEqual(0, ((ObjectsItem)scene.Items.Single()).Channel);
    }

    [TestMethod]
    public void SilentHoaTrackIsLeftOutOfTheStream() {
        string document = Document("<audioObject audioObjectID=\"AO_1001\" audioObjectName=\"Field\"><audioPackFormatIDRef>AP_00040001" +
            "</audioPackFormatIDRef><audioTrackUIDRef>ATU_00000001</audioTrackUIDRef><audioTrackUIDRef>ATU_00000000</audioTrackUIDRef>" +
            "<audioTrackUIDRef>ATU_00000002</audioTrackUIDRef><audioTrackUIDRef>ATU_00000003</audioTrackUIDRef></audioObject>");
        byte[] chna = Chna((1, "ATU_00000001", "AT_00040001_01", "AP_00040001"), (2, "ATU_00000002", "AT_00040003_01", "AP_00040001"),
            (3, "ATU_00000003", "AT_00040004_01", "AP_00040001"));

        HoaItem item = (HoaItem)AdmReader.Parse(document, chna, 3, sampleRate).Items.Single();

        // The Y channel (order 1, degree -1) has no track
        CollectionAssert.AreEqual(new[] { 0, 1, 2 }, item.Channels.ToArray());
        CollectionAssert.AreEqual(new[] { 0, 1, 1 }, item.Metadata.Orders.ToArray());
        CollectionAssert.AreEqual(new[] { 0, 0, 1 }, item.Metadata.Degrees.ToArray());
    }

    [DataTestMethod]
    [DataRow("<width>20.0</width>", "<width>wide</width>", "AB_00031001_00000001", DisplayName = "A value that is not a number")]
    [DataRow("coordinate=\"elevation\"", "coordinate=\"height\"", "AB_00031001_00000001", DisplayName = "An unknown coordinate")]
    [DataRow("rtime=\"00:00:00.00000\"", "rtime=\"soon\"", "AB_00031001_00000001", DisplayName = "A time that cannot be parsed")]
    [DataRow("<audioPackFormatIDRef>AP_00031001</audioPackFormatIDRef>", "<audioPackFormatIDRef>AP_00039999</audioPackFormatIDRef>",
        "AP_00039999", DisplayName = "A reference to a pack that does not exist")]
    [DataRow("typeDefinition=\"Objects\"><audioChannelFormatIDRef>", "typeDefinition=\"HOA\"><audioChannelFormatIDRef>", "AP_00031001",
        DisplayName = "A type label that contradicts the type definition")]
    [DataRow("<audioChannelFormatIDRef>AC_00031001</audioChannelFormatIDRef>", "", "AO_1001", DisplayName = "A track that fits no pack of its object")]
    [DataRow("</audioFormatExtended>", "<audioFormatExtended>", "axml", DisplayName = "XML that is not well formed")]
    public void ErrorsInTheDocumentNameTheElement(string original, string replacement, string named) {
        string valid = ObjectDocument("", "", " rtime=\"00:00:00.00000\" duration=\"00:00:01.00000\"", "<width>20.0</width>");
        AdmReader.Parse(valid, ObjectChna, 1, sampleRate);
        Assert.IsTrue(valid.Contains(original), "The document should contain what the test breaks.");

        InvalidDataException error = Assert.ThrowsException<InvalidDataException>(() =>
            AdmReader.Parse(valid.Replace(original, replacement), ObjectChna, 1, sampleRate));

        StringAssert.Contains(error.Message, named);
    }

    [TestMethod]
    public void TrackBeyondTheChannelsOfTheFileIsAnError() {
        InvalidDataException error = Assert.ThrowsException<InvalidDataException>(() => AdmReader.Parse(ObjectDocument("", "", "", ""),
            Chna((3, "ATU_00000001", "AC_00031001", "AP_00031001")), 2, sampleRate));

        StringAssert.Contains(error.Message, "ATU_00000001");
    }

    [TestMethod]
    public void ReadsPlainWaveFiles() {
        string path = Path.Combine(Path.GetTempPath(), $"adm-reader-{Guid.NewGuid():N}.wav");
        try {
            // PCM without a channel mask
            File.WriteAllBytes(path, Riff("RIFF", Chunk("fmt ", Format(2, 44100, null)), Chunk("data", new byte[400])));
            AdmScene stereo = AdmReader.Read(path);
            Assert.AreEqual(2, stereo.Channels);
            Assert.AreEqual(44100, stereo.SampleRate);
            Assert.AreEqual("M+030 M-030", string.Join(' ', stereo.Items.Cast<DirectSpeakersItem>().Select(item => item.Metadata.SpeakerLabels[0])));

            // WAVE_FORMAT_EXTENSIBLE with back centre instead of a surround pair, after a chunk of odd size
            File.WriteAllBytes(path, Riff("RIFF", Chunk("junk", new byte[7]), Chunk("fmt ", Format(4, 48000, 0x107)), Chunk("data", new byte[400])));
            AdmScene surround = AdmReader.Read(path);
            Assert.AreEqual(4, surround.Channels);
            Assert.AreEqual("M+030 M-030 M+000 M+180", string.Join(' ', surround.Items.Cast<DirectSpeakersItem>().Select(item => item.Metadata.SpeakerLabels[0])));

            File.WriteAllBytes(path, Encoding.ASCII.GetBytes("OggS, not a WAVE file at all"));
            Assert.ThrowsException<InvalidDataException>(() => AdmReader.Read(path));
        } finally {
            File.Delete(path);
        }
    }

    [DataTestMethod]
    [DataRow("RIFF", DisplayName = "WAVE with ADM chunks")]
    [DataRow("BW64", DisplayName = "BW64 with the data and axml sizes in the ds64 chunk")]
    [DataRow("RF64", DisplayName = "RF64 with the data and axml sizes in the ds64 chunk")]
    public void ReadsAdmFiles(string form) {
        (string? axml, byte[] chna, JsonElement expected) = Fixture("programmes");
        byte[] document = Encoding.UTF8.GetBytes(axml!.TrimEnd() + "\n\n"), audio = new byte[4 * 3 * 50];
        document = document[..(document.Length - 1 + document.Length % 2)]; // An odd size, so the chunk is padded
        byte[] file;
        if (form == "RIFF") {
            file = Riff(form, Chunk("fmt ", Format(4, sampleRate, null)), Chunk("chna", chna), Chunk("data", audio), Chunk("axml", document));
        } else {
            // 32-bit sizes of -1 send the reader to the ds64 chunk: its data size and its table of other chunks
            byte[] ds64 = new byte[28 + 12];
            BinaryPrimitives.WriteInt64LittleEndian(ds64.AsSpan(8), audio.Length);
            BinaryPrimitives.WriteInt32LittleEndian(ds64.AsSpan(24), 1);
            Encoding.ASCII.GetBytes("axml", ds64.AsSpan(28));
            BinaryPrimitives.WriteInt64LittleEndian(ds64.AsSpan(32), document.Length);
            file = Riff(form, Chunk("ds64", ds64), Chunk("fmt ", Format(4, sampleRate, null)), Chunk("data", audio, uint.MaxValue),
                Chunk("axml", document, uint.MaxValue), Chunk("chna", chna));
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(4), uint.MaxValue);
        }

        string path = Path.Combine(Path.GetTempPath(), $"adm-reader-{Guid.NewGuid():N}.wav");
        try {
            File.WriteAllBytes(path, file);
            AdmScene scene = AdmReader.Read(path);

            Assert.AreEqual(4, scene.Channels);
            Assert.AreEqual(sampleRate, scene.SampleRate);
            AssertItems(expected, scene);
        } finally {
            File.Delete(path);
        }
    }

    /// <summary>
    /// A fixture's XML document (none for a file without axml chunk), its chna chunk and what the reference makes of them.
    /// </summary>
    static (string? Axml, byte[] Chna, JsonElement Expected) Fixture(string name) {
        static string? Resource(string suffix) {
            System.Reflection.Assembly assembly = typeof(AdmReaderTests).Assembly;
            string? resource = assembly.GetManifestResourceNames().SingleOrDefault(candidate => candidate.EndsWith(suffix));
            if (resource == null) {
                return null;
            }
            using StreamReader reader = new(assembly.GetManifestResourceStream(resource)!);
            return reader.ReadToEnd();
        }

        JsonElement expected = JsonDocument.Parse(Resource($"adm_{name}.json")!).RootElement;
        return (Resource($"adm_{name}.xml"), Chna([.. expected.GetProperty("chna").EnumerateArray().Select(row =>
            (row[0].GetInt32(), row[1].GetString()!, row[2].GetString()!, row[3].GetString()))]), expected);
    }

    /// <summary>
    /// The contents of a chna chunk as BS.2088 lays them out: counts, then 40 bytes per track UID.
    /// </summary>
    static byte[] Chna(params (int Track, string Uid, string Format, string? Pack)[] rows) {
        byte[] chna = new byte[4 + rows.Length * 40];
        BinaryPrimitives.WriteUInt16LittleEndian(chna, (ushort)rows.Select(row => row.Track).Distinct().Count());
        BinaryPrimitives.WriteUInt16LittleEndian(chna.AsSpan(2), (ushort)rows.Length);
        for (int i = 0; i < rows.Length; i++) {
            Span<byte> row = chna.AsSpan(4 + i * 40, 40);
            BinaryPrimitives.WriteUInt16LittleEndian(row, (ushort)rows[i].Track);
            Encoding.ASCII.GetBytes(rows[i].Uid, row.Slice(2, 12));
            Encoding.ASCII.GetBytes(rows[i].Format, row.Slice(14, 14));
            Encoding.ASCII.GetBytes(rows[i].Pack ?? "", row.Slice(28, 11));
        }
        return chna;
    }

    static string Document(string body) => "<?xml version=\"1.0\" encoding=\"UTF-8\"?><ebuCoreMain xmlns=\"urn:ebu:metadata-schema:ebuCore_2016\">" +
        $"<coreMetadata><format><audioFormatExtended>{body}</audioFormatExtended></format></coreMetadata></ebuCoreMain>";

    /// <summary>
    /// A document with one object on one Objects channel with one block, whose track is described by <see cref="ObjectChna"/>.
    /// </summary>
    static string ObjectDocument(string objectAttributes, string objectElements, string blockAttributes, string blockElements) => Document(
        $"<audioObject audioObjectID=\"AO_1001\" audioObjectName=\"Solo\"{objectAttributes}><audioPackFormatIDRef>AP_00031001</audioPackFormatIDRef>" +
        $"<audioTrackUIDRef>ATU_00000001</audioTrackUIDRef>{objectElements}</audioObject>" +
        "<audioPackFormat audioPackFormatID=\"AP_00031001\" audioPackFormatName=\"Solo\" typeLabel=\"0003\" typeDefinition=\"Objects\">" +
        "<audioChannelFormatIDRef>AC_00031001</audioChannelFormatIDRef></audioPackFormat>" +
        "<audioChannelFormat audioChannelFormatID=\"AC_00031001\" audioChannelFormatName=\"Solo\" typeLabel=\"0003\" typeDefinition=\"Objects\">" +
        $"<audioBlockFormat audioBlockFormatID=\"AB_00031001_00000001\"{blockAttributes}><position coordinate=\"azimuth\">20.0</position>" +
        $"<position coordinate=\"elevation\">10.0</position>{blockElements}</audioBlockFormat></audioChannelFormat>");

    static byte[] ObjectChna => Chna((1, "ATU_00000001", "AC_00031001", "AP_00031001"));

    static byte[] Riff(string form, params byte[][] chunks) {
        byte[] body = [.. chunks.SelectMany(chunk => chunk)];
        byte[] file = [.. Encoding.ASCII.GetBytes(form), .. new byte[4], .. "WAVE"u8, .. body];
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(4), (uint)(body.Length + 4));
        return file;
    }

    /// <summary>
    /// A chunk with its header and padding. <paramref name="writtenSize"/> replaces the real size in the header.
    /// </summary>
    static byte[] Chunk(string id, byte[] content, uint? writtenSize = null) {
        byte[] chunk = new byte[8 + content.Length + content.Length % 2];
        Encoding.ASCII.GetBytes(id, chunk);
        BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(4), writtenSize ?? (uint)content.Length);
        content.CopyTo(chunk, 8);
        return chunk;
    }

    /// <summary>
    /// The contents of a fmt chunk for 24-bit PCM: plain, or WAVE_FORMAT_EXTENSIBLE when there is a channel mask.
    /// </summary>
    static byte[] Format(int channels, int rate, uint? channelMask) {
        byte[] format = new byte[channelMask == null ? 16 : 40];
        BinaryPrimitives.WriteUInt16LittleEndian(format, (ushort)(channelMask == null ? 1 : 0xFFFE));
        BinaryPrimitives.WriteUInt16LittleEndian(format.AsSpan(2), (ushort)channels);
        BinaryPrimitives.WriteInt32LittleEndian(format.AsSpan(4), rate);
        BinaryPrimitives.WriteInt32LittleEndian(format.AsSpan(8), rate * channels * 3);
        BinaryPrimitives.WriteUInt16LittleEndian(format.AsSpan(12), (ushort)(channels * 3));
        BinaryPrimitives.WriteUInt16LittleEndian(format.AsSpan(14), 24);
        if (channelMask is uint mask) {
            BinaryPrimitives.WriteUInt16LittleEndian(format.AsSpan(16), 22);
            BinaryPrimitives.WriteUInt16LittleEndian(format.AsSpan(18), 24);
            BinaryPrimitives.WriteUInt32LittleEndian(format.AsSpan(20), mask);
            new Guid("00000001-0000-0010-8000-00aa00389b71").TryWriteBytes(format.AsSpan(24));
        }
        return format;
    }

    /// <summary>
    /// The first channels of the scene are a bed mapped to this pack of the common definitions, with these
    /// loudspeaker labels and polar positions, and the LFE marked by its low-pass frequency.
    /// </summary>
    static void AssertBed(AdmScene scene, string pack, params (string Label, double Azimuth, double Elevation)[] speakers) {
        for (int i = 0; i < speakers.Length; i++) {
            DirectSpeakersItem item = (DirectSpeakersItem)scene.Items[i];
            string label = speakers[i].Label;
            Assert.AreEqual(i, item.Channel);
            CollectionAssert.AreEqual(new[] { "urn:itu:bs:2051:0:speaker:" + label }, item.Metadata.SpeakerLabels.ToArray());
            Assert.AreEqual(new PolarSpeakerPosition(speakers[i].Azimuth, speakers[i].Elevation, 1), item.Metadata.Polar, label);
            Assert.IsNull(item.Metadata.Cartesian, label);
            Assert.AreEqual(label == "LFE" ? 120.0 : (double?)null, item.Metadata.LowPass, label);
            Assert.IsNull(item.Metadata.HighPass, label);
            Assert.AreEqual(pack, item.Metadata.AudioPackFormatId, label);
        }
    }

    /// <summary>
    /// Compare a scene with the items and channel names the reference produced, field by field.
    /// </summary>
    static void AssertItems(JsonElement expected, AdmScene scene) {
        JsonElement[] items = [.. expected.GetProperty("items").EnumerateArray()];
        Assert.AreEqual(items.Length, scene.Items.Count, "Number of items");
        for (int i = 0; i < items.Length; i++) {
            JsonElement item = items[i];
            string where = $"item {i}";
            switch (item.GetProperty("type").GetString()) {
                case "objects":
                    ObjectsItem objects = (ObjectsItem)scene.Items[i];
                    Assert.AreEqual(item.GetProperty("channel").GetInt32(), objects.Channel, where);
                    JsonElement[] blocks = [.. item.GetProperty("blocks").EnumerateArray()];
                    Assert.AreEqual(blocks.Length, objects.Blocks.Count, where);
                    for (int b = 0; b < blocks.Length; b++) {
                        AssertBlock(blocks[b], objects.Blocks[b], $"{where}, block {b}");
                    }
                    break;
                case "speakers":
                    DirectSpeakersItem speaker = (DirectSpeakersItem)scene.Items[i];
                    DirectSpeakersTypeMetadata metadata = speaker.Metadata;
                    Assert.AreEqual(item.GetProperty("channel").GetInt32(), speaker.Channel, where);
                    CollectionAssert.AreEqual(Strings(item.GetProperty("labels")), metadata.SpeakerLabels.ToArray(), where);
                    Assert.AreEqual(Number(item.GetProperty("lowPass")), metadata.LowPass, where);
                    Assert.AreEqual(Number(item.GetProperty("highPass")), metadata.HighPass, where);
                    Assert.AreEqual(item.GetProperty("pack").GetString(), metadata.AudioPackFormatId, where);
                    // Each coordinate is its value with its lower and upper bounds
                    double?[][]? polar = Bounds(item.GetProperty("polar")), cartesian = Bounds(item.GetProperty("cartesian"));
                    Assert.AreEqual(polar == null ? null : new PolarSpeakerPosition(polar[0][0]!.Value, polar[1][0]!.Value, polar[2][0]!.Value) {
                        AzimuthMin = polar[0][1], AzimuthMax = polar[0][2],
                        ElevationMin = polar[1][1], ElevationMax = polar[1][2],
                        DistanceMin = polar[2][1], DistanceMax = polar[2][2],
                        ScreenEdgeLockHorizontal = item.GetProperty("edgeLock")[0].GetString(),
                        ScreenEdgeLockVertical = item.GetProperty("edgeLock")[1].GetString(),
                    }, metadata.Polar, where);
                    Assert.AreEqual(cartesian == null ? null : new CartesianSpeakerPosition(cartesian[0][0]!.Value, cartesian[1][0]!.Value, cartesian[2][0]!.Value) {
                        XMin = cartesian[0][1], XMax = cartesian[0][2],
                        YMin = cartesian[1][1], YMax = cartesian[1][2],
                        ZMin = cartesian[2][1], ZMax = cartesian[2][2],
                        ScreenEdgeLockHorizontal = item.GetProperty("edgeLock")[0].GetString(),
                        ScreenEdgeLockVertical = item.GetProperty("edgeLock")[1].GetString(),
                    }, metadata.Cartesian, where);
                    break;
                case "hoa":
                    HoaItem hoa = (HoaItem)scene.Items[i];
                    CollectionAssert.AreEqual(Integers(item.GetProperty("channels")), hoa.Channels.ToArray(), where);
                    CollectionAssert.AreEqual(Integers(item.GetProperty("orders")), hoa.Metadata.Orders.ToArray(), where);
                    CollectionAssert.AreEqual(Integers(item.GetProperty("degrees")), hoa.Metadata.Degrees.ToArray(), where);
                    Assert.AreEqual(item.GetProperty("normalization").GetString(), hoa.Metadata.Normalization, where);
                    Assert.AreEqual(item.GetProperty("nfcRefDist").GetDouble(), hoa.Metadata.NfcRefDist, where);
                    Assert.AreEqual(item.GetProperty("screenRef").GetBoolean(), hoa.Metadata.ScreenRef, where);
                    break;
            }
        }

        string?[] names = Strings(expected.GetProperty("names"));
        CollectionAssert.AreEqual(names.Select((name, index) => name ?? $"Channel {index + 1}").ToArray(), scene.ChannelNames.ToArray());
    }

    static void AssertBlock(JsonElement expected, ObjectsBlock block, string where) {
        // The reference counts every block from a start time to an end time that may be infinite;
        // ours has no times at all when it lasts for the whole file
        double? end = block.Duration is double duration && !double.IsInfinity(duration) ? block.Start + duration : null;
        Assert.AreEqual(expected.GetProperty("start").GetDouble(), block.Start ?? 0, tolerance, where);
        AssertNumber(Number(expected.GetProperty("end")), end, where);
        AssertNumber(Number(expected.GetProperty("interpolationLength")), block.InterpolationLength, where);

        ObjectsTypeMetadata metadata = block.Metadata;
        double[] position = [.. expected.GetProperty("position").EnumerateArray().Select(value => value.GetDouble())];
        Assert.AreEqual(expected.GetProperty("cartesian").GetBoolean(), metadata.Cartesian, where);
        if (metadata.Cartesian) {
            Assert.AreEqual(new CartesianPosition(position[0], position[1], position[2]), metadata.CartesianPosition, where);
        } else {
            Assert.AreEqual(new PolarPosition(position[0], position[1], position[2]), metadata.Position, where);
        }
        Assert.AreEqual(expected.GetProperty("width").GetDouble(), metadata.Width, where);
        Assert.AreEqual(expected.GetProperty("height").GetDouble(), metadata.Height, where);
        Assert.AreEqual(expected.GetProperty("depth").GetDouble(), metadata.Depth, where);
        Assert.AreEqual(expected.GetProperty("gain").GetDouble(), metadata.Gain, where);
        Assert.AreEqual(expected.GetProperty("diffuse").GetDouble(), metadata.Diffuse, where);
    }

    static void AssertNumber(double? expected, double? actual, string where) {
        Assert.AreEqual(expected.HasValue, actual.HasValue, where);
        if (expected is double value) {
            Assert.AreEqual(value, actual!.Value, tolerance, where);
        }
    }

    static double? Number(JsonElement value) => value.ValueKind == JsonValueKind.Null ? null : value.GetDouble();

    static string?[] Strings(JsonElement array) => [.. array.EnumerateArray().Select(value => value.GetString())];

    static int[] Integers(JsonElement array) => [.. array.EnumerateArray().Select(value => value.GetInt32())];

    static double?[][]? Bounds(JsonElement coordinates) => coordinates.ValueKind == JsonValueKind.Null ? null :
        [.. coordinates.EnumerateArray().Select(coordinate => coordinate.EnumerateArray().Select(Number).ToArray())];
}
