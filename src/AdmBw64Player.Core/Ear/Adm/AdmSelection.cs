namespace AdmBw64Player.Ear;

/// <summary>
/// Chooses what to render from an ADM document, as BS.2127 section 5.2 and the reference renderer do
/// (ear.core.select_items.select_rendering_items with its default options).
/// </summary>
static class AdmSelection {
    /// <summary>
    /// Blocks this close to the next one are taken to touch it: times in files are rounded to 10 microseconds or so.
    /// </summary>
    const double gapTolerance = 0.001;

    /// <summary>
    /// The rendering items of the document, and a display name for each of the file's channels.
    /// </summary>
    public static (List<RenderItem> Items, string[] ChannelNames) Select(AdmDocument adm, int channels) {
        Validate(adm);
        foreach (AdmChannel channel in adm.Channels) {
            if (channel.Type == AdmType.Objects) {
                FixBlockTimes(channel.Blocks);
            }
        }

        // Matrix packs are not rendered; every other pack is offered with the channels of its nested packs
        List<AllocationPack> packs = [.. adm.Packs.Where(pack => pack.Type != AdmType.Matrix).Select(pack => new AllocationPack(pack,
            [.. PathsFrom(pack, p => p.Packs).SelectMany(path => path[^1].Channels.Select(channel => new AllocationChannel(channel, path)))]))];

        // Of each group of complementary objects only the first, which lists the others, is played
        HashSet<AdmObject> ignored = [.. adm.Objects.SelectMany(audioObject => audioObject.Complementary)];

        List<RenderItem> items = [];
        string[] names = [.. Enumerable.Range(1, channels).Select(number => $"Channel {number}")];

        foreach (List<AdmObject>? objectPath in ObjectPaths(adm)) {
            if (objectPath != null && objectPath.Any(ignored.Contains)) {
                continue;
            }
            AdmObject? audioObject = objectPath?[^1];

            // Without objects, all tracks of the chna chunk are sorted into packs
            IReadOnlyList<AdmTrackUid> tracks = audioObject == null ? adm.TrackUids : [.. audioObject.TrackUids.OfType<AdmTrackUid>()];
            if (audioObject == null) {
                tracks = [.. tracks.Where(track => track.Pack?.Type != AdmType.Matrix)];
            } else if (audioObject.Packs.Any(pack => pack.Type == AdmType.Matrix)) {
                continue;
            }
            foreach (AdmTrackUid track in tracks) {
                if (track.TrackIndex is not int index) {
                    throw new InvalidDataException($"{track} has no track number, which the chna chunk should give.");
                }
                if (index < 1 || index > channels) {
                    throw new InvalidDataException($"{track} is on track {index}, but the file has {channels} channels.");
                }
                if (track.Pack == null) {
                    throw new InvalidDataException($"{track} has no audioPackFormat reference.");
                }
                _ = track.Channel; // Throws when the track does not lead to a channel format
            }

            int silent = audioObject?.TrackUids.Count(track => track == null) ?? 0;
            List<List<AllocatedPack>> solutions = [.. AdmPackAllocation.Allocate(packs,
                [.. tracks, .. Enumerable.Repeat<AdmTrackUid?>(null, silent)], audioObject?.Packs).Take(2)];
            if (solutions.Count != 1) {
                throw new InvalidDataException($"{(solutions.Count == 0 ? "Conflicting" : "Ambiguous")} format references in " +
                    $"{audioObject?.ToString() ?? "the chna chunk"}: its audioTrackUIDs do not fill " +
                    $"{(audioObject == null ? "audioPackFormats" : "its audioPackFormats")} in exactly one way.");
            }

            foreach (AllocatedPack allocated in solutions[0]) {
                AddItems(adm, allocated, objectPath, items, names);
            }
        }
        return (items, names);
    }

    /// <summary>
    /// The audioObjects to render, each as the path of nested objects that leads to it: those of the programme
    /// (the one with the lowest ID when there are several), or all of them when there is no programme.
    /// A single null stands for a document without objects, whose tracks are all rendered.
    /// </summary>
    static IEnumerable<List<AdmObject>?> ObjectPaths(AdmDocument adm) {
        if (adm.Programmes.Count == 0 && adm.Objects.Count == 0) {
            return [null];
        }

        IEnumerable<AdmObject> roots;
        if (adm.Programmes.Count != 0) {
            roots = adm.Programmes.MinBy(programme => programme.Id, StringComparer.Ordinal)!.Contents.SelectMany(content => content.Objects);
        } else {
            HashSet<AdmObject> nested = [.. adm.Objects.SelectMany(audioObject => audioObject.Objects)];
            roots = adm.Objects.Where(audioObject => !nested.Contains(audioObject));
        }
        return roots.SelectMany(root => PathsFrom(root, audioObject => audioObject.Objects));
    }

    /// <summary>
    /// Every path through a tree that starts at <paramref name="start"/>, parents before children.
    /// </summary>
    static IEnumerable<List<T>> PathsFrom<T>(T start, Func<T, IEnumerable<T>> children) {
        yield return [start];
        foreach (T child in children(start)) {
            foreach (List<T> path in PathsFrom(child, children)) {
                yield return [start, .. path];
            }
        }
    }

    /// <summary>
    /// Make the rendering items of one pack whose channels have been given tracks.
    /// </summary>
    static void AddItems(AdmDocument adm, AllocatedPack allocated, List<AdmObject>? objectPath, List<RenderItem> items, string[] names) {
        AdmPack root = allocated.Pack.Root;
        AdmObject? audioObject = objectPath?[^1];
        bool mute = objectPath?.Any(parent => parent.Mute) ?? false;
        (AdmPack Pack, IReadOnlyList<AdmChannel> Channels)? bed = root.Type == AdmType.DirectSpeakers ? DolbyBed.Match(adm, root) : null;

        List<int> hoaChannels = [], orders = [], degrees = [];
        for (int i = 0; i < allocated.Tracks.Count; i++) {
            if (allocated.Tracks[i] is not AdmTrackUid track) {
                continue; // A silent track: nothing to render
            }
            AllocationChannel slot = allocated.Pack.Channels[i];
            AdmChannel channel = slot.Channel;
            int fileChannel = track.TrackIndex!.Value - 1;

            switch (root.Type) {
                case AdmType.Objects:
                    double gain = mute ? 0 : objectPath?.Aggregate(1.0, (product, parent) => product * parent.Gain) ?? 1;
                    items.Add(new ObjectsItem(fileChannel, ObjectsBlocks(channel, audioObject, gain)));
                    names[fileChannel] = audioObject?.Name is { Length: > 0 } objectName ? objectName : channel.Name;
                    break;
                case AdmType.DirectSpeakers when !mute:
                    // A Dolby bed channel is rendered as the channel of the common definitions it stands for
                    AdmChannel speaker = bed?.Channels[i] ?? channel;
                    items.Add(new DirectSpeakersItem(fileChannel, speaker.Blocks[0].Speakers! with {
                        LowPass = speaker.LowPass,
                        HighPass = speaker.HighPass,
                        AudioPackFormatId = bed?.Pack.Id ?? slot.Packs[^1].Id,
                    }));
                    names[fileChannel] = channel.Name;
                    break;
                case AdmType.Hoa when !mute:
                    hoaChannels.Add(fileChannel);
                    orders.Add(channel.Blocks[0].Order!.Value);
                    degrees.Add(channel.Blocks[0].Degree!.Value);
                    names[fileChannel] = channel.Name;
                    break;
            }
        }

        if (hoaChannels.Count != 0) {
            // Validation made sure all channels of the pack agree, so the first one speaks for the pack
            AllocationChannel first = allocated.Pack.Channels[0];
            items.Add(new HoaItem(hoaChannels, new() {
                Orders = orders,
                Degrees = degrees,
                Normalization = HoaNormalization(first.Packs, first.Channel),
                NfcRefDist = HoaNfcRefDist(first.Packs, first.Channel),
                ScreenRef = HoaScreenRef(first.Packs, first.Channel),
            }));
        }
    }

    /// <summary>
    /// The blocks of an Objects channel in file time, with the audioObject's start, duration and gain applied.
    /// </summary>
    static List<ObjectsBlock> ObjectsBlocks(AdmChannel channel, AdmObject? audioObject, double objectGain) {
        double objectStart = audioObject?.Start ?? 0;
        double? objectDuration = audioObject?.Duration;
        List<ObjectsBlock> blocks = [];
        double lastEnd = double.NegativeInfinity;

        foreach (AdmBlock block in channel.Blocks) {
            double? start = null, duration = null, interpolation = block.JumpPosition ? block.InterpolationLength ?? 0 : null;
            if (block.Rtime is double rtime) {
                start = objectStart + rtime;
                duration = block.Duration!.Value;
                // A block may not outlast its object: cut it short, as the reference's timing fix does
                if (objectDuration is double limit && rtime + duration > limit) {
                    if (rtime >= limit) {
                        throw new InvalidDataException($"audioBlockFormat {block.Id} starts after the end of {audioObject}.");
                    }
                    duration = limit - rtime;
                }
            } else if (audioObject?.Start != null || objectDuration != null) {
                // An untimed block lasts as long as its object, which may have no end
                start = objectStart;
                duration = objectDuration ?? double.PositiveInfinity;
            }
            if (interpolation > duration) {
                interpolation = duration;
            }

            double blockStart = start ?? 0, blockEnd = blockStart + (duration ?? double.PositiveInfinity);
            if (blockStart < lastEnd - 1e-9) {
                throw new InvalidDataException($"audioBlockFormat {block.Id} of {channel} overlaps the block before it.");
            }
            lastEnd = blockEnd;

            ObjectsTypeMetadata metadata = block.Objects!;
            blocks.Add(new(metadata with { Gain = metadata.Gain * objectGain }, start, duration) { InterpolationLength = interpolation });
        }
        return blocks;
    }

    /// <summary>
    /// The reference's fixes for block times (ear.fileio.adm.timing_fixes), applied where it would otherwise
    /// refuse to render: a block that runs into the next one is cut, a rounding gap before the next one is closed,
    /// and an interpolation longer than its block is shortened. Real gaps between blocks are kept.
    /// </summary>
    static void FixBlockTimes(List<AdmBlock> blocks) {
        for (int i = 0; i < blocks.Count; i++) {
            AdmBlock block = blocks[i];
            if (block.Rtime is not double rtime) {
                continue;
            }
            if (i + 1 < blocks.Count && blocks[i + 1].Rtime is double next && next - (rtime + block.Duration!.Value) < gapTolerance) {
                block.Duration = next - rtime;
            }
            if (block.JumpPosition && block.InterpolationLength > block.Duration) {
                block.InterpolationLength = block.Duration;
            }
        }
    }

    /// <summary>
    /// A value that the packs on the way to an HOA channel and its block may all give, and must agree on.
    /// </summary>
    static T? HoaParameter<T>(IReadOnlyList<AdmPack> packs, AdmChannel channel, string name, Func<AdmPack, T?> ofPack, Func<AdmBlock, T?> ofBlock) {
        List<T> values = [.. packs.Select(ofPack).Append(ofBlock(channel.Blocks[0])).OfType<T>()];
        if (values.Distinct().Count() > 1) {
            throw new InvalidDataException($"Conflicting {name} values on the way from {packs[0]} to {channel}.");
        }
        return values.FirstOrDefault();
    }

    static string HoaNormalization(IReadOnlyList<AdmPack> packs, AdmChannel channel) =>
        HoaParameter(packs, channel, "normalization", pack => pack.Normalization, block => block.Normalization) ?? "SN3D";

    static double HoaNfcRefDist(IReadOnlyList<AdmPack> packs, AdmChannel channel) =>
        HoaParameter<double?>(packs, channel, "nfcRefDist", pack => pack.NfcRefDist, block => block.NfcRefDist) ?? 0;

    static bool HoaScreenRef(IReadOnlyList<AdmPack> packs, AdmChannel channel) =>
        HoaParameter<bool?>(packs, channel, "screenRef", pack => pack.ScreenRef, block => block.ScreenRef) ?? false;

    /// <summary>
    /// The checks the reference makes on the whole document before selecting anything (validate_structure),
    /// without those for Matrix content, which is not rendered.
    /// </summary>
    static void Validate(AdmDocument adm) {
        void CheckLoops<T>(IEnumerable<T> nodes, Func<T, IEnumerable<T>> children, string kind) where T : AdmElement {
            HashSet<T> done = [];
            void Visit(T node, List<T> path) {
                if (path.Contains(node)) {
                    throw new InvalidDataException($"Loop in {kind} references: {string.Join(" -> ", path.Append(node).Select(n => n.Id))}.");
                }
                if (done.Add(node)) {
                    foreach (T child in children(node)) {
                        Visit(child, [.. path, node]);
                    }
                }
            }
            foreach (T node in nodes) {
                Visit(node, []);
            }
        }

        CheckLoops(adm.Objects, audioObject => audioObject.Objects, "audioObject");
        CheckLoops(adm.Packs, pack => pack.Packs, "audioPackFormat");

        foreach (AdmChannel channel in adm.Channels) {
            if (channel.Type is AdmType.Objects or AdmType.Hoa && (channel.LowPass != null || channel.HighPass != null)) {
                throw new InvalidDataException($"{channel} of type {channel.Type} must not have frequency information.");
            }
            if (channel.Type == AdmType.Hoa) {
                if (channel.Blocks.Count != 1) {
                    throw new InvalidDataException($"HOA {channel} must have exactly one audioBlockFormat, but has {channel.Blocks.Count}.");
                }
                AdmBlock block = channel.Blocks[0];
                if (block.HasEquation || block.Order == null || block.Degree == null) {
                    throw new InvalidDataException($"HOA audioBlockFormat {block.Id} must have an order and a degree, and no equation.");
                }
            }
        }

        foreach (AdmPack pack in adm.Packs) {
            if (pack.Channels.FirstOrDefault(channel => channel.Type != pack.Type) is AdmChannel wrongChannel) {
                throw new InvalidDataException($"{pack} has type {pack.Type}, but contains {wrongChannel} of type {wrongChannel.Type}.");
            }
            if (pack.Packs.FirstOrDefault(nested => nested.Type != pack.Type) is AdmPack wrongPack) {
                throw new InvalidDataException($"{pack} has type {pack.Type}, but contains {wrongPack} of type {wrongPack.Type}.");
            }

            // Each channel and nested pack may be reached in one way only
            List<List<AdmPack>> paths = [.. PathsFrom(pack, p => p.Packs)];
            List<AdmElement> reached = [.. paths.Select(path => path[^1]), .. paths.SelectMany(path => path[^1].Channels)];
            if (reached.GroupBy(element => element).FirstOrDefault(group => group.Count() > 1) is IGrouping<AdmElement, AdmElement> twice) {
                throw new InvalidDataException($"{twice.Key} is included more than once in {pack}.");
            }

            if (pack.Type == AdmType.Hoa) {
                List<AllocationChannel> channels = [.. paths.SelectMany(path => path[^1].Channels.Select(channel => new AllocationChannel(channel, path)))];
                if (channels.Select(channel => (channel.Channel.Blocks[0].Order, channel.Channel.Blocks[0].Degree)).Distinct().Count() != channels.Count) {
                    throw new InvalidDataException($"Duplicate orders and degrees in HOA {pack}.");
                }
                if (channels.Select(channel => (HoaNormalization(channel.Packs, channel.Channel), HoaNfcRefDist(channel.Packs, channel.Channel),
                    HoaScreenRef(channel.Packs, channel.Channel), channel.Channel.Blocks[0].Rtime, channel.Channel.Blocks[0].Duration)).Distinct().Count() > 1) {
                    throw new InvalidDataException($"All audioChannelFormats of HOA {pack} must share the same normalization, " +
                        "nfcRefDist, screenRef, rtime and duration.");
                }
            }
        }
    }
}
