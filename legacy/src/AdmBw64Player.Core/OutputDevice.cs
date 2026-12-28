using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace AdmBw64Player;

/// <summary>
/// The system's current audio output, and what should be rendered for it.
/// </summary>
/// <param name="Name">Name shown by the system, like "MacBook Pro Speakers"</param>
/// <param name="Headphones">The sound ends up in someone's ears, so it should be virtualized</param>
/// <param name="Speakers">The loudspeaker layout the device is configured for, when the system knows it</param>
public sealed record OutputDevice(string Name, bool Headphones, OutputLayout? Speakers) {
    /// <summary>
    /// Binaural for headphones, the device's own loudspeaker layout otherwise, and stereo when that is unknown.
    /// </summary>
    public OutputLayout Layout => Headphones ? OutputLayout.BinauralHeadphones : Speakers ?? OutputLayout.Stereo;

    /// <summary>
    /// The default output device, or null where detection is not implemented (anything but macOS) or fails.
    /// </summary>
    public static OutputDevice? Current() => OperatingSystem.IsMacOS() ? CoreAudio.CurrentOutput() : null;

    /// <summary>
    /// Call <paramref name="changed"/> from a system thread when the default output, its speaker configuration,
    /// or what is plugged into it changes. Dispose the result to stop. Null where detection is not implemented.
    /// </summary>
    public static IDisposable? Watch(Action changed) => OperatingSystem.IsMacOS() ? new CoreAudio.Watcher(changed) : null;
}

/// <summary>
/// The parts of the macOS audio HAL needed to describe the default output device.
/// </summary>
static unsafe class CoreAudio {
    /// <summary>
    /// Convert a device's channel labels to a layout the same way mpv's CoreAudio output does, because mpv only
    /// passes a render through untouched when it arrives in the layout mpv itself derived for the device.
    /// </summary>
    /// <returns>Null when mpv would not use the layout either, which makes both sides fall back to stereo.</returns>
    internal static OutputLayout? LayoutFromLabels(IReadOnlyList<uint> labels) {
        // Devices set up as 7.1 report their side pair as plain surrounds and their back pair as rear surrounds
        bool rearSurrounds = new uint[] { 1, 2, 5, 6, 33, 34 }.All(labels.Contains);

        List<Speaker> speakers = [];
        foreach (uint label in labels) {
            Speaker? speaker = label switch {
                1 => Speaker.FrontLeft,
                2 => Speaker.FrontRight,
                3 => Speaker.FrontCenter,
                4 => Speaker.Lfe,
                5 => rearSurrounds ? Speaker.SideLeft : Speaker.BackLeft,
                6 => rearSurrounds ? Speaker.SideRight : Speaker.BackRight,
                7 => Speaker.FrontLeftOfCenter,
                8 => Speaker.FrontRightOfCenter,
                9 => Speaker.BackCenter,
                10 => Speaker.SideLeft,
                11 => Speaker.SideRight,
                12 => Speaker.TopCenter,
                13 => Speaker.TopFrontLeft,
                14 => Speaker.TopFrontCenter,
                15 => Speaker.TopFrontRight,
                16 => Speaker.TopBackLeft,
                17 => Speaker.TopBackCenter,
                18 => Speaker.TopBackRight,
                33 when rearSurrounds => Speaker.BackLeft,
                34 when rearSurrounds => Speaker.BackRight,
                35 => Speaker.WideLeft,
                36 => Speaker.WideRight,
                60 => Speaker.TopSideLeft,
                61 => Speaker.TopSideRight,
                _ => null
            };
            if (speaker == null) {
                return null;
            }
            speakers.Add(speaker.Value);
        }
        return OutputLayout.FromSpeakers(speakers);
    }

    /// <summary>
    /// Guess if a device plays into ears. Wired headphones announce themselves, wireless ones do not,
    /// so a two-channel Bluetooth device counts as headphones unless its name says otherwise.
    /// </summary>
    internal static bool IsHeadphones(uint transport, uint dataSource, string name, int channels) {
        if (channels > 2) {
            return false;
        }
        if (dataSource == headphoneSource || headphoneNames.Any(word => name.Contains(word, StringComparison.OrdinalIgnoreCase))) {
            return true;
        }
        bool bluetooth = transport == bluetoothTransport || transport == bluetoothLowEnergyTransport;
        return bluetooth && !speakerNames.Any(word => name.Contains(word, StringComparison.OrdinalIgnoreCase));
    }

    [SupportedOSPlatform("macos")]
    internal static OutputDevice? CurrentOutput() {
        uint device = DefaultOutputDevice();
        if (device == 0) {
            return null;
        }

        string name = ReadString(device, new(nameProperty, globalScope, 0)) ?? "";
        ReadValue(device, new(transportProperty, globalScope, 0), out uint transport);
        ReadValue(device, new(dataSourceProperty, outputScope, 0), out uint dataSource);
        uint[]? labels = ReadChannelLabels(device);
        OutputLayout? speakers = labels != null ? LayoutFromLabels(labels) : null;
        return new(name, IsHeadphones(transport, dataSource, name, labels?.Length ?? 2), speakers);
    }

    [SupportedOSPlatform("macos")]
    static uint DefaultOutputDevice() =>
        ReadValue(systemObject, new(defaultOutputProperty, globalScope, 0), out uint device) ? device : 0;

    [SupportedOSPlatform("macos")]
    static bool ReadValue(uint objectId, PropertyAddress address, out uint value) {
        uint size = sizeof(uint);
        fixed (uint* target = &value) {
            *target = 0;
            return AudioObjectGetPropertyData(objectId, address, 0, 0, ref size, target) == 0;
        }
    }

    [SupportedOSPlatform("macos")]
    static string? ReadString(uint objectId, PropertyAddress address) {
        nint text = 0;
        uint size = (uint)sizeof(nint);
        if (AudioObjectGetPropertyData(objectId, address, 0, 0, ref size, &text) != 0 || text == 0) {
            return null;
        }
        try {
            byte[] buffer = new byte[4 * CFStringGetLength(text) + 1];
            fixed (byte* target = buffer) {
                return CFStringGetCString(text, target, buffer.Length, utf8Encoding) != 0 ?
                    Encoding.UTF8.GetString(buffer, 0, Array.IndexOf(buffer, (byte)0)) : null;
            }
        } finally {
            CFRelease(text);
        }
    }

    /// <summary>
    /// Get the labels of the speaker configuration chosen for the device in Audio MIDI Setup.
    /// </summary>
    [SupportedOSPlatform("macos")]
    static uint[]? ReadChannelLabels(uint device) {
        PropertyAddress address = new(preferredLayoutProperty, outputScope, 0);
        if (AudioObjectGetPropertyDataSize(device, address, 0, 0, out uint size) != 0 || size < layoutHeaderSize) {
            return null;
        }
        byte[] layout = new byte[size];
        fixed (byte* target = layout) {
            if (AudioObjectGetPropertyData(device, address, 0, 0, ref size, target) != 0) {
                return null;
            }
        }

        uint tag = BitConverter.ToUInt32(layout, 0);
        if (tag == useChannelBitmap) {
            uint bitmap = BitConverter.ToUInt32(layout, 4);
            // Bit n of the bitmap is the channel label n + 1
            return [.. Enumerable.Range(0, 32).Where(bit => (bitmap & (1u << bit)) != 0).Select(bit => (uint)bit + 1)];
        }
        if (tag != useChannelDescriptions) {
            // A predefined layout, which the system can spell out
            if (AudioFormatGetPropertyInfo(layoutForTagProperty, sizeof(uint), &tag, out size) != 0 || size < layoutHeaderSize) {
                return null;
            }
            layout = new byte[size];
            fixed (byte* target = layout) {
                if (AudioFormatGetProperty(layoutForTagProperty, sizeof(uint), &tag, ref size, target) != 0) {
                    return null;
                }
            }
        }

        uint descriptions = BitConverter.ToUInt32(layout, 8);
        if (layoutHeaderSize + descriptions * descriptionSize > layout.Length) {
            return null;
        }
        uint[] labels = new uint[descriptions];
        for (int i = 0; i < labels.Length; i++) {
            labels[i] = BitConverter.ToUInt32(layout, layoutHeaderSize + i * descriptionSize);
        }
        return labels;
    }

    /// <summary>
    /// Reports changes of the default output device and of that device's data source and speaker configuration.
    /// </summary>
    [SupportedOSPlatform("macos")]
    internal sealed class Watcher : IDisposable {
        static readonly PropertyAddress defaultOutput = new(defaultOutputProperty, globalScope, 0);
        static readonly PropertyAddress[] deviceProperties = [
            new(dataSourceProperty, outputScope, 0),
            new(preferredLayoutProperty, outputScope, 0)
        ];

        readonly Action changed;
        GCHandle self;
        uint device;

        public Watcher(Action changed) {
            this.changed = changed;
            self = GCHandle.Alloc(this);
            AudioObjectAddPropertyListener(systemObject, defaultOutput, &OnChange, GCHandle.ToIntPtr(self));
            WatchDevice(DefaultOutputDevice());
        }

        public void Dispose() {
            lock (this) {
                if (!self.IsAllocated) {
                    return;
                }
                AudioObjectRemovePropertyListener(systemObject, defaultOutput, &OnChange, GCHandle.ToIntPtr(self));
                WatchDevice(0);
                self.Free();
            }
        }

        /// <summary>
        /// Move the per-device listeners to <paramref name="newDevice"/>, 0 meaning none.
        /// </summary>
        void WatchDevice(uint newDevice) {
            foreach (PropertyAddress property in deviceProperties) {
                if (device != 0) {
                    AudioObjectRemovePropertyListener(device, property, &OnChange, GCHandle.ToIntPtr(self));
                }
                if (newDevice != 0) {
                    AudioObjectAddPropertyListener(newDevice, property, &OnChange, GCHandle.ToIntPtr(self));
                }
            }
            device = newDevice;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        static int OnChange(uint objectId, uint addressCount, PropertyAddress* addresses, nint context) {
            if (GCHandle.FromIntPtr(context).Target is Watcher watcher) {
                lock (watcher) {
                    if (!watcher.self.IsAllocated) {
                        return 0;
                    }
                    if (objectId == systemObject) {
                        watcher.WatchDevice(DefaultOutputDevice());
                    }
                }
                watcher.changed();
            }
            return 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct PropertyAddress(uint selector, uint scope, uint element) {
        readonly uint selector = selector, scope = scope, element = element;
    }

    static uint FourCC(string code) => (uint)(code[0] << 24 | code[1] << 16 | code[2] << 8 | code[3]);

    const uint systemObject = 1;
    const uint useChannelDescriptions = 0, useChannelBitmap = 1 << 16;
    const int layoutHeaderSize = 12, descriptionSize = 20;
    const uint utf8Encoding = 0x08000100;

    static readonly uint globalScope = FourCC("glob"),
        outputScope = FourCC("outp"),
        defaultOutputProperty = FourCC("dOut"),
        nameProperty = FourCC("lnam"),
        transportProperty = FourCC("tran"),
        dataSourceProperty = FourCC("ssrc"),
        preferredLayoutProperty = FourCC("srnd"),
        layoutForTagProperty = FourCC("cmpl"),
        headphoneSource = FourCC("hdpn"),
        bluetoothTransport = FourCC("blue"),
        bluetoothLowEnergyTransport = FourCC("blea");

    static readonly string[] headphoneNames = ["headphone", "headset", "earphone", "earbud", "airpods", "buds"];
    static readonly string[] speakerNames = ["speaker", "soundbar", "homepod", "boombox"];

    const string coreAudio = "/System/Library/Frameworks/CoreAudio.framework/CoreAudio";
    const string audioToolbox = "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox";
    const string coreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    [DllImport(coreAudio)]
    static extern int AudioObjectGetPropertyDataSize(uint objectId, in PropertyAddress address, uint qualifierSize, nint qualifier, out uint size);

    [DllImport(coreAudio)]
    static extern int AudioObjectGetPropertyData(uint objectId, in PropertyAddress address, uint qualifierSize, nint qualifier, ref uint size, void* data);

    [DllImport(coreAudio)]
    static extern int AudioObjectAddPropertyListener(uint objectId, in PropertyAddress address,
        delegate* unmanaged[Cdecl]<uint, uint, PropertyAddress*, nint, int> listener, nint context);

    [DllImport(coreAudio)]
    static extern int AudioObjectRemovePropertyListener(uint objectId, in PropertyAddress address,
        delegate* unmanaged[Cdecl]<uint, uint, PropertyAddress*, nint, int> listener, nint context);

    [DllImport(audioToolbox)]
    static extern int AudioFormatGetPropertyInfo(uint property, uint specifierSize, void* specifier, out uint size);

    [DllImport(audioToolbox)]
    static extern int AudioFormatGetProperty(uint property, uint specifierSize, void* specifier, ref uint size, void* data);

    [DllImport(coreFoundation)]
    static extern nint CFStringGetLength(nint text);

    [DllImport(coreFoundation)]
    static extern byte CFStringGetCString(nint text, byte* buffer, nint bufferSize, uint encoding);

    [DllImport(coreFoundation)]
    static extern void CFRelease(nint reference);
}
