using StS2Relay.Common;
using Xunit;

namespace StS2Relay.Tests;

public sealed class SlotResolverTests
{
    private static readonly SlotCandidate[] Slots =
    [
        new(1, "Host", "IRONCLAD", true),
        new(22, "Alice", "SILENT", false, SteamId: 1001, DeviceId: 2001),
        new(33, "Bob", "DEFECT", false, SteamId: 1002, DeviceId: 2002)
    ];

    [Fact]
    public void SteamIdWinsOverName()
    {
        SlotMatch match = SlotResolver.Resolve(Slots, 1002, 0, ["Alice"]);
        Assert.Equal(SlotMatchKind.SteamId, match.Kind);
        Assert.Equal(33UL, match.NetId);
    }

    [Fact]
    public void DeviceIdIsUsedWhenSteamIdMisses()
    {
        SlotMatch match = SlotResolver.Resolve(Slots, 0, 2001, ["Nobody"]);
        Assert.Equal(SlotMatchKind.DeviceId, match.Kind);
        Assert.Equal(22UL, match.NetId);
    }

    [Fact]
    public void UniqueNameMatches()
    {
        SlotMatch match = SlotResolver.Resolve(Slots, 0, 0, ["Bob"]);
        Assert.Equal(SlotMatchKind.UniqueName, match.Kind);
        Assert.Equal(33UL, match.NetId);
    }

    [Fact]
    public void DuplicateNamesRequireManualClaim()
    {
        SlotCandidate[] slots =
        [
            new(1, "Host", "IRONCLAD", true),
            new(22, "Same", "SILENT", false),
            new(33, "Same", "DEFECT", false)
        ];
        SlotMatch match = SlotResolver.Resolve(slots, 0, 0, ["Same"]);
        Assert.Equal(SlotMatchKind.AmbiguousName, match.Kind);
        Assert.Equal(2, match.Options.Count);
    }

    [Fact]
    public void DuplicateSteamIdsFallBackToUniqueNickname()
    {
        SlotCandidate[] slots =
        [
            new(1, "Host", "IRONCLAD", true, SteamId: 9001),
            new(22, "ClientA", "SILENT", false, SteamId: 9001),
            new(33, "ClientB", "DEFECT", false, SteamId: 9001)
        ];
        SlotMatch match = SlotResolver.Resolve(slots, 9001, 0, ["ClientB", "SteamShared"]);
        Assert.Equal(SlotMatchKind.UniqueName, match.Kind);
        Assert.Equal(33UL, match.NetId);
    }
}
