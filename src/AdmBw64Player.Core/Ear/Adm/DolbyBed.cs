namespace AdmBw64Player.Ear;

/// <summary>
/// Recognises the bed of a Dolby Atmos master: a DirectSpeakers pack with Cartesian positions whose channels are
/// named RoomCentricLeft and so on, with speaker labels like RC_L. The EAR knows no such loudspeakers, so the bed is
/// treated as the pack of the common definitions it stands for, the way the EAR Production Suite does
/// (cartesianspeakerlayouts.cpp).
/// </summary>
static class DolbyBed {
    // The role of each channel, by its name without "RoomCentric" or its speaker label without "RC_".
    // A 5.1 bed calls its surrounds Ls and Rs or Lss and Rss, depending on the tool that wrote it.
    static readonly Dictionary<string, string> roles = new(StringComparer.OrdinalIgnoreCase) {
        ["Left"] = "L", ["Right"] = "R", ["Center"] = "C", ["LFE"] = "LFE",
        ["LeftSurround"] = "Lss", ["RightSurround"] = "Rss", ["LeftSideSurround"] = "Lss", ["RightSideSurround"] = "Rss",
        ["LeftRearSurround"] = "Lrs", ["RightRearSurround"] = "Rrs", ["LeftTopSurround"] = "Lts", ["RightTopSurround"] = "Rts",
        ["L"] = "L", ["R"] = "R", ["C"] = "C", ["Ls"] = "Lss", ["Rs"] = "Rss", ["Lss"] = "Lss", ["Rss"] = "Rss",
        ["Lrs"] = "Lrs", ["Rrs"] = "Rrs", ["Lts"] = "Lts", ["Rts"] = "Rts",
    };

    // The pack of the common definitions for each bed, by its channels without the LFE, and the channel of the
    // common definitions for each role. The channels are named here instead of taken from the pack by position:
    // the suite pairs a bed without LFE with the pack that has one, and the common definitions file lists the wrong
    // side channels in AP_00010016.
    static readonly (string[] Roles, string Pack, string[] Channels)[] layouts = [
        (["L", "R"], "AP_00010002", ["AC_00010001", "AC_00010002"]),
        (["L", "R", "C"], "AP_0001000a", ["AC_00010001", "AC_00010002", "AC_00010003"]),
        (["L", "R", "C", "Lss", "Rss"], "AP_0001000c", ["AC_00010001", "AC_00010002", "AC_00010003", "AC_00010005", "AC_00010006"]),
        (["L", "R", "C", "Lss", "Rss", "Lrs", "Rrs"], "AP_0001000f",
            ["AC_00010001", "AC_00010002", "AC_00010003", "AC_0001000a", "AC_0001000b", "AC_0001001c", "AC_0001001d"]),
        (["L", "R", "C", "Lss", "Rss", "Lrs", "Rrs", "Lts", "Rts"], "AP_00010016",
            ["AC_00010001", "AC_00010002", "AC_00010003", "AC_0001000a", "AC_0001000b", "AC_0001001c", "AC_0001001d",
                "AC_00010013", "AC_00010014"]),
    ];

    const string lfeChannel = "AC_00010004", pack51 = "AP_00010003";

    /// <summary>
    /// The pack of the common definitions a bed stands for and, for each channel of the bed in order,
    /// the channel of the common definitions to render it as. Null when the pack is not a Dolby bed.
    /// </summary>
    public static (AdmPack Pack, IReadOnlyList<AdmChannel> Channels)? Match(AdmDocument adm, AdmPack pack) {
        if (pack.IsCommon || pack.Packs.Count != 0) {
            return null;
        }

        List<string> found = [];
        foreach (AdmChannel channel in pack.Channels) {
            string? label = channel.Blocks[0].Speakers?.SpeakerLabels.FirstOrDefault();
            if (channel.Name.StartsWith("RoomCentric", StringComparison.OrdinalIgnoreCase) &&
                roles.TryGetValue(channel.Name["RoomCentric".Length..], out string? role)) {
                found.Add(role);
            } else if (label != null && label.StartsWith("RC_", StringComparison.OrdinalIgnoreCase) && roles.TryGetValue(label[3..], out role)) {
                found.Add(role);
            } else {
                return null;
            }
        }

        List<string> speakers = [.. found.Where(role => role != "LFE")];
        int lfes = found.Count - speakers.Count;
        (string[] layoutRoles, string packId, string[] channels) = layouts.FirstOrDefault(layout =>
            layout.Roles.Length == speakers.Count && !layout.Roles.Except(speakers).Any());
        // Beds smaller than 5.1 have no LFE
        if (layoutRoles == null || lfes > 1 || (lfes == 1 && layoutRoles.Length < 5)) {
            return null;
        }
        if (lfes == 1 && layoutRoles.Length == 5) {
            packId = pack51; // Only 5.1 has a pack of its own next to the one without LFE
        }

        return (adm.Packs.First(common => common.Id == packId), [.. found.Select(role => {
            string id = role == "LFE" ? lfeChannel : channels[Array.IndexOf(layoutRoles, role)];
            return adm.Channels.First(common => common.Id == id);
        })]);
    }
}
