using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace AdmBw64Player;

/// <summary>
/// The Cavern side of the CavernPipe render extension spoken by mpv-cavern's decoder for PCM sources.
/// mpv names the sample ranges it demuxed, and gets them back rendered to the current output layout.
/// </summary>
/// <remarks>See ad_cavernpipe.c in mpv-cavern for the wire format.</remarks>
public sealed class RenderPipeServer : IDisposable {
    /// <summary>
    /// What mpv-cavern has to find in its CAVERNPIPE_PATH environment variable to connect here.
    /// </summary>
    public string Endpoint { get; }

    /// <summary>
    /// Renderer of the file mpv is about to play. Set it before mpv opens the file.
    /// </summary>
    public AdmRenderer? Renderer {
        get => renderer;
        set => renderer = value;
    }
    volatile AdmRenderer? renderer;

    /// <summary>
    /// A connection ended in something other than the client hanging up.
    /// </summary>
    public event Action<Exception>? Failed;

    readonly string pipeName;
    readonly CancellationTokenSource stopping = new();
    readonly Task loop;

    public RenderPipeServer() {
        string name = $"admbw64-player-{Environment.ProcessId}-{Guid.NewGuid():N}";
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) {
            pipeName = name;
            Endpoint = @"\\.\pipe\" + name;
        } else {
            // .NET exposes a named pipe with a rooted name as a Unix domain socket at that path
            pipeName = Path.Combine(Path.GetTempPath(), name[..36] + ".sock");
            Endpoint = pipeName;
        }
        // Created here so the endpoint exists as soon as the server does
        NamedPipeServerStream first = CreatePipe();
        loop = Task.Run(() => Listen(first));
    }

    public void Dispose() {
        stopping.Cancel();
        loop.Wait();
        stopping.Dispose();
    }

    NamedPipeServerStream CreatePipe() => new(pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
        PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

    /// <summary>
    /// Serve one client after the other. The next pipe instance is created before the current client is served,
    /// so a decoder that reconnects never finds the endpoint missing.
    /// </summary>
    async Task Listen(NamedPipeServerStream next) {
        try {
            while (true) {
                await next.WaitForConnectionAsync(stopping.Token);
                await using NamedPipeServerStream client = next;
                next = CreatePipe();
                try {
                    await Serve(client, stopping.Token);
                } catch (Exception e) when (e is EndOfStreamException or IOException) {
                    // The decoder hung up: end of file, another file, or mpv quit
                } catch (Exception e) when (e is not OperationCanceledException) {
                    Failed?.Invoke(e);
                }
            }
        } catch (OperationCanceledException) {
            // Disposed
        } finally {
            next.Dispose();
        }
    }

    async Task Serve(Stream client, CancellationToken token) {
        byte[] hello = new byte[helloLength];
        await client.ReadExactlyAsync(hello.AsMemory(0, legacyHelloLength), token);
        if (hello[0] != floatBits || BinaryPrimitives.ReadInt32LittleEndian(hello.AsSpan(4)) != renderProtocol) {
            return; // A bitstream client, which sends nothing more and expects no reply
        }
        await client.ReadExactlyAsync(hello.AsMemory(legacyHelloLength), token);

        AdmRenderer? source = renderer;
        bool accepted = source != null &&
            BinaryPrimitives.ReadInt32LittleEndian(hello.AsSpan(8)) == source.SampleRate &&
            BinaryPrimitives.ReadUInt16LittleEndian(hello.AsSpan(12)) == source.SourceChannels;

        // A layout change mid-connection would alter the frame size, so the layout is pinned by the handshake
        OutputLayout layout = accepted ? source!.Layout : default;
        byte[] reply = new byte[helloReplyLength];
        BinaryPrimitives.WriteUInt16LittleEndian(reply, (ushort)layout.ChannelCount);
        BinaryPrimitives.WriteUInt64LittleEndian(reply.AsSpan(4), layout.ChannelMask);
        await client.WriteAsync(reply, token);
        if (!accepted) {
            return;
        }

        byte[] request = new byte[requestLength];
        float[] rendered = [];
        byte[] response = [];
        while (true) {
            await client.ReadExactlyAsync(request, token);
            long start = BinaryPrimitives.ReadInt64LittleEndian(request);
            uint frames = BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(8));
            if (frames > maxRequestFrames) {
                throw new InvalidDataException($"The decoder asked for {frames} frames at once.");
            }

            // Hanging up makes the decoder reconnect and learn about the new file or layout
            if (renderer != source || source!.Render(start, (int)frames, ref rendered) != layout) {
                return;
            }

            int bytes = (int)frames * layout.ChannelCount * sizeof(float);
            if (response.Length < sizeof(int) + bytes) {
                response = new byte[sizeof(int) + bytes];
            }
            BinaryPrimitives.WriteInt32LittleEndian(response, bytes);
            if (BitConverter.IsLittleEndian) {
                Buffer.BlockCopy(rendered, 0, response, sizeof(int), bytes);
            } else {
                for (int i = 0; i < bytes / sizeof(float); i++) {
                    BinaryPrimitives.WriteSingleLittleEndian(response.AsSpan(sizeof(int) + i * sizeof(float)), rendered[i]);
                }
            }
            await client.WriteAsync(response.AsMemory(0, sizeof(int) + bytes), token);
        }
    }

    /// <summary>
    /// Legacy 8-byte CavernPipe handshake followed by the source's sample rate, channel count and bit depth.
    /// </summary>
    const int helloLength = 16, legacyHelloLength = 8;

    /// <summary>
    /// Output channel count, a reserved field, and the 64-bit channel mask.
    /// </summary>
    const int helloReplyLength = 12;

    /// <summary>
    /// First sample (64 bits) and frame count (32 bits).
    /// </summary>
    const int requestLength = 12;

    /// <summary>
    /// The only PCM format of the protocol: 32-bit float.
    /// </summary>
    const byte floatBits = 32;

    /// <summary>
    /// Value in the legacy update rate field that marks the render extension, version 1.
    /// </summary>
    const int renderProtocol = -1;

    /// <summary>
    /// mpv-cavern asks for about a thousand frames at a time, this only bounds the buffers.
    /// </summary>
    const uint maxRequestFrames = 1 << 20;
}
