using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net.Sockets;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AdmBw64Player.Tests;

/// <summary>
/// Talks to the server the way mpv-cavern's decoder does.
/// </summary>
[TestClass]
public class RenderPipeServerTests {
    static AdmFixture fixture = null!;

    [ClassInitialize]
    public static void CreateFixture(TestContext _) => fixture = new AdmFixture();

    [ClassCleanup]
    public static void DeleteFixture() => fixture.Dispose();

    [TestMethod]
    public void RendersTheRequestedSampleRangeInTheAnnouncedLayout() {
        using AdmRenderer renderer = new(fixture.Path, OutputLayout.Surround51);
        using RenderPipeServer server = new() { Renderer = renderer };
        using Stream client = Connect(server);

        (int channels, ulong mask) = Handshake(client, AdmFixture.SampleRate, 1);
        Assert.AreEqual(OutputLayout.Surround51, new OutputLayout(mask, false));
        Assert.AreEqual(6, channels);

        float[] start = Request(client, 4096, 1000, channels), end = Request(client, AdmFixture.Length - 8192, 1500, channels);

        Assert.AreEqual(1000 * channels, start.Length);
        Assert.AreEqual(1500 * channels, end.Length);
        Assert.IsTrue(Energy(start, 0, channels) > 10 * Energy(start, 1, channels), "The object starts at the front left.");
        Assert.IsTrue(Energy(end, 1, channels) > 10 * Energy(end, 0, channels), "The object ends at the front right.");
    }

    [TestMethod]
    public void HangsUpOnALayoutChangeSoTheDecoderLearnsTheNewOne() {
        using AdmRenderer renderer = new(fixture.Path, OutputLayout.Stereo);
        using RenderPipeServer server = new() { Renderer = renderer };
        using (Stream client = Connect(server)) {
            (int channels, _) = Handshake(client, AdmFixture.SampleRate, 1);
            Request(client, 0, 1024, channels);

            renderer.Apply(OutputLayout.Surround714);

            Send(client, 1024, 1024);
            Assert.AreEqual(0, client.Read(new byte[4]), "The stale connection should be closed without a reply.");
        }

        using Stream reconnected = Connect(server);
        (int newChannels, ulong newMask) = Handshake(reconnected, AdmFixture.SampleRate, 1);
        Assert.AreEqual(OutputLayout.Surround714, new OutputLayout(newMask, false));
        Assert.AreEqual(12 * 1024, Request(reconnected, 1024, 1024, newChannels).Length);
    }

    [TestMethod]
    public void RefusesAStreamThatIsNotTheOpenFile() {
        using AdmRenderer renderer = new(fixture.Path, OutputLayout.Stereo);
        using RenderPipeServer server = new() { Renderer = renderer };

        using (Stream client = Connect(server)) {
            Assert.AreEqual(0, Handshake(client, 44100, 1).channels);
        }
        using (Stream client = Connect(server)) {
            Assert.AreEqual(0, Handshake(client, AdmFixture.SampleRate, 14).channels);
        }
    }

    static Stream Connect(RenderPipeServer server) {
        if (OperatingSystem.IsWindows()) {
            NamedPipeClientStream pipe = new(".", Path.GetFileName(server.Endpoint), PipeDirection.InOut);
            pipe.Connect(5000);
            return pipe;
        }
        Socket socket = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified) { ReceiveTimeout = 5000 };
        socket.Connect(new UnixDomainSocketEndPoint(server.Endpoint));
        return new NetworkStream(socket, true);
    }

    static (int channels, ulong mask) Handshake(Stream client, int sampleRate, int sourceChannels) {
        byte[] hello = new byte[16];
        hello[0] = 32;
        BinaryPrimitives.WriteInt32LittleEndian(hello.AsSpan(4), -1);
        BinaryPrimitives.WriteInt32LittleEndian(hello.AsSpan(8), sampleRate);
        BinaryPrimitives.WriteUInt16LittleEndian(hello.AsSpan(12), (ushort)sourceChannels);
        BinaryPrimitives.WriteUInt16LittleEndian(hello.AsSpan(14), 24);
        client.Write(hello);

        byte[] reply = new byte[12];
        client.ReadExactly(reply);
        return (BinaryPrimitives.ReadUInt16LittleEndian(reply), BinaryPrimitives.ReadUInt64LittleEndian(reply.AsSpan(4)));
    }

    static void Send(Stream client, long start, uint frames) {
        byte[] request = new byte[12];
        BinaryPrimitives.WriteInt64LittleEndian(request, start);
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(8), frames);
        client.Write(request);
    }

    static float[] Request(Stream client, long start, uint frames, int channels) {
        Send(client, start, frames);
        byte[] length = new byte[4];
        client.ReadExactly(length);
        byte[] payload = new byte[BinaryPrimitives.ReadInt32LittleEndian(length)];
        client.ReadExactly(payload);
        Assert.AreEqual(0, payload.Length % (channels * sizeof(float)));

        float[] samples = new float[payload.Length / sizeof(float)];
        Buffer.BlockCopy(payload, 0, samples, 0, payload.Length);
        return samples;
    }

    static float Energy(float[] interleaved, int channel, int channels) {
        float sum = 0;
        for (int i = channel; i < interleaved.Length; i += channels) {
            sum += interleaved[i] * interleaved[i];
        }
        return sum;
    }
}
