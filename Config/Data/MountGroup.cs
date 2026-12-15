namespace BetterMountRoulette.Config.Data;

using Newtonsoft.Json;

using System;
using System.Collections.Generic;
using System.Globalization;

internal sealed class MountGroup
{
    public string Name { get; set; } = "";

    [JsonProperty("EnabledMounts")]
    public HashSet<uint> IncludedMounts { get; set; } = [];

    [JsonProperty("IncludeNewMounts")]
    public bool IncludedMeansActive { get; set; }

    public bool ForceMultiseatersInParty { get; set; }

    public bool PreferMoreSeats { get; set; }

    public bool ForceSingleSeatersWhileSolo { get; set; }

    public RouletteDisplayType DisplayType { get; set; }

    public FastMode FastMode { get; set; }

    public bool PvpOverrideMultiseaterSettings { get; set; }

    public bool PvpForceMultiseatersInParty { get; set; }

    public bool PvpPreferMoreSeats { get; set; }

    public bool PvpForceSingleSeatersWhileSolo { get; set; }

    // 檔案明寫 null 的清單、群組與欄位補成可用的值；清單裡的 null 群組直接移除。
    public static List<MountGroup> FillMissing(List<MountGroup>? groups)
    {
        groups ??= [];
        _ = groups.RemoveAll(x => x is null);
        for (int i = 0; i < groups.Count; ++i)
        {
            groups[i].Name ??= string.Create(CultureInfo.InvariantCulture, $"群組 {i + 1}");
            groups[i].IncludedMounts ??= [];
        }

        return groups;
    }

    public MultiseatSettings GetMultiSeatSettings(bool isPvp)
    {
        if (isPvp && PvpOverrideMultiseaterSettings)
        {
            return new MultiseatSettings
            {
                MultiSeatInParty = PvpForceMultiseatersInParty,
                PreferMoreSeats = PvpPreferMoreSeats,
                SingleSeatWhileSolo = PvpForceSingleSeatersWhileSolo,
            };
        }

        return new MultiseatSettings
        {
            MultiSeatInParty = ForceMultiseatersInParty,
            PreferMoreSeats = PreferMoreSeats,
            SingleSeatWhileSolo = ForceSingleSeatersWhileSolo,
        };
    }
}

public readonly struct MultiseatSettings : IEquatable<MultiseatSettings>
{
    public bool MultiSeatInParty { get; init; }

    public bool PreferMoreSeats { get; init; }

    public bool SingleSeatWhileSolo { get; init; }

    public override bool Equals(object? obj)
    {
        return obj is MultiseatSettings settings && Equals(settings);
    }

    public bool Equals(MultiseatSettings other)
    {
        return MultiSeatInParty == other.MultiSeatInParty
            && PreferMoreSeats == other.PreferMoreSeats
            && SingleSeatWhileSolo == other.SingleSeatWhileSolo;
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(MultiSeatInParty, PreferMoreSeats, SingleSeatWhileSolo);
    }

    public static bool operator ==(MultiseatSettings left, MultiseatSettings right)
    {
        return left.Equals(right);
    }

    public static bool operator !=(MultiseatSettings left, MultiseatSettings right)
    {
        return !(left == right);
    }
}

public enum FastMode
{
    Off = 0,
    IfGrounded = 1,
    On = 2,
}

public enum RouletteDisplayType
{
    Grounded,
    Flying,
    Show,
}