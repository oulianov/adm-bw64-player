namespace AdmBw64Player.Ear;

/// <summary>
/// A channel to fill in a pack: the track given to it must carry this channel format
/// and refer to one of the packs on the way from the root pack to the channel.
/// </summary>
sealed record AllocationChannel(AdmChannel Channel, IReadOnlyList<AdmPack> Packs);

/// <summary>
/// A pack with all the channels of its nested packs.
/// </summary>
sealed record AllocationPack(AdmPack Root, IReadOnlyList<AllocationChannel> Channels);

/// <summary>
/// A pack whose channels have tracks. A null track is a silent one.
/// </summary>
sealed record AllocatedPack(AllocationPack Pack, IReadOnlyList<AdmTrackUid?> Tracks);

/// <summary>
/// Works out which pack and channel each track of an audioObject (or of the whole chna chunk) belongs to,
/// as BS.2127 section 5.2 requires. A port of ear.core.select_items.pack_allocation.
/// </summary>
static class AdmPackAllocation {
    // A channel of a partial solution: empty until a track (or silence, a null track) is put on it
    readonly record struct Slot(bool Filled, AdmTrackUid? Track);

    sealed record Partial(AllocationPack Pack, IReadOnlyList<Slot> Slots);

    /// <summary>
    /// Every way to use each track exactly once to fill complete packs. No result means the references
    /// contradict each other; more than one means they are ambiguous.
    /// </summary>
    /// <param name="packs">The packs that exist.</param>
    /// <param name="tracks">The tracks to place, silent ones (null) last.</param>
    /// <param name="packRefs">The packs that must be used, one use per entry, or null for any.</param>
    public static IEnumerable<List<AllocatedPack>> Allocate(IReadOnlyList<AllocationPack> packs,
        IReadOnlyList<AdmTrackUid?> tracks, IReadOnlyList<AdmPack>? packRefs) =>
        Search(packs, tracks, packRefs, []).Select(solution =>
            solution.Select(pack => new AllocatedPack(pack.Pack, [.. pack.Slots.Select(slot => slot.Track)])).ToList());

    static bool Compatible(AdmTrackUid? track, AllocationChannel channel) =>
        track == null || (track.Channel == channel.Channel && channel.Packs.Contains(track.Pack!));

    /// <summary>
    /// Try each place the first track could go, in a pack already started or in a new one, and recurse on the rest.
    /// </summary>
    static IEnumerable<List<Partial>> Search(IReadOnlyList<AllocationPack> packs, IReadOnlyList<AdmTrackUid?> tracks,
        IReadOnlyList<AdmPack>? packRefs, List<Partial> partial) {
        if (tracks.Count == 0) {
            if ((packRefs == null || packRefs.Count == 0) && partial.All(pack => pack.Slots.All(slot => slot.Filled))) {
                yield return partial;
            }
            yield break;
        }

        int emptySlots = partial.Sum(pack => pack.Slots.Count(slot => !slot.Filled));
        if (tracks.Count < emptySlots) {
            yield break;
        }

        // Drop the packs that cannot be completed any more: too large, not asked for, or with a channel no track fits
        packs = [.. packs.Where(pack => pack.Channels.Count <= tracks.Count - emptySlots &&
            (packRefs == null || packRefs.Contains(pack.Root)) &&
            pack.Channels.All(channel => tracks.Any(track => Compatible(track, channel))))];

        AdmTrackUid? first = tracks[0];
        List<AdmTrackUid?> rest = [.. tracks.Skip(1)];

        Partial? Place(Partial pack) {
            for (int i = 0; i < pack.Slots.Count; i++) {
                if (!pack.Slots[i].Filled && Compatible(first, pack.Pack.Channels[i])) {
                    List<Slot> slots = [.. pack.Slots];
                    slots[i] = new(true, first);
                    return pack with { Slots = slots };
                }
            }
            return null;
        }

        for (int i = 0; i < partial.Count; i++) {
            if (Place(partial[i]) is Partial placed) {
                List<Partial> next = [.. partial];
                next[i] = placed;
                foreach (List<Partial> solution in FillObvious(packs, rest, packRefs, next)) {
                    yield return solution;
                }
                // Silence fits anywhere, so trying other places would only repeat the same solution
                if (first == null) {
                    yield break;
                }
            }
        }

        foreach (AllocationPack pack in packs) {
            IReadOnlyList<AdmPack>? remainingRefs = null;
            if (packRefs != null) {
                int used = packRefs.ToList().IndexOf(pack.Root);
                if (used < 0) {
                    continue;
                }
                remainingRefs = [.. packRefs.Where((_, index) => index != used)];
            }
            if (Place(new(pack, [.. pack.Channels.Select(_ => new Slot(false, null))])) is Partial placed) {
                foreach (List<Partial> solution in FillObvious(packs, rest, remainingRefs, [.. partial, placed])) {
                    yield return solution;
                }
            }
        }
    }

    /// <summary>
    /// Fill the empty channels only one track fits, and give up when a channel has no possible track.
    /// This keeps the search above for the cases that are really ambiguous.
    /// </summary>
    static IEnumerable<List<Partial>> FillObvious(IReadOnlyList<AllocationPack> packs, List<AdmTrackUid?> tracks,
        IReadOnlyList<AdmPack>? packRefs, List<Partial> partial) {
        tracks = [.. tracks];
        List<Partial> filled = [];
        foreach (Partial pack in partial) {
            List<Slot> slots = [];
            for (int i = 0; i < pack.Slots.Count; i++) {
                Slot slot = pack.Slots[i];
                if (!slot.Filled) {
                    List<int> possible = [.. Enumerable.Range(0, tracks.Count).Where(t => Compatible(tracks[t], pack.Pack.Channels[i]))];
                    if (possible.Count == 0) {
                        yield break;
                    }
                    // Silent tracks come last and are all the same, so one of them is as good as another
                    if (possible.Count == 1 || tracks[possible[0]] == null) {
                        slot = new(true, tracks[possible[0]]);
                        tracks.RemoveAt(possible[0]);
                    }
                }
                slots.Add(slot);
            }
            filled.Add(pack with { Slots = slots });
        }

        foreach (List<Partial> solution in Search(packs, tracks, packRefs, filled)) {
            yield return solution;
        }
    }
}
