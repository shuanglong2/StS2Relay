namespace StS2Relay.Common;

public sealed record SlotCandidate(
    ulong NetId,
    string Name,
    string Character,
    bool IsHost,
    ulong SteamId = 0,
    ulong DeviceId = 0);

public enum SlotMatchKind
{
    None,
    SteamId,
    DeviceId,
    UniqueName,
    AmbiguousName,
    ManualClaim
}

public readonly record struct SlotMatch(SlotMatchKind Kind, ulong NetId, IReadOnlyList<SlotCandidate> Options);

public static class SlotResolver
{
    public static SlotMatch Resolve(
        IReadOnlyList<SlotCandidate> slots,
        ulong steamId,
        ulong deviceId,
        IReadOnlyCollection<string> acceptedNames)
    {
        List<SlotCandidate> candidates = slots.Where(slot => !slot.IsHost).ToList();
        if (candidates.Count == 0)
        {
            return new SlotMatch(SlotMatchKind.None, 0, candidates);
        }

        if (steamId > 1)
        {
            SlotCandidate? steam = candidates.FirstOrDefault(slot => slot.SteamId == steamId || slot.NetId == steamId);
            if (steam != null)
            {
                return new SlotMatch(SlotMatchKind.SteamId, steam.NetId, candidates);
            }
        }

        if (deviceId > 1)
        {
            SlotCandidate? device = candidates.FirstOrDefault(slot => slot.DeviceId == deviceId || slot.NetId == deviceId);
            if (device != null)
            {
                return new SlotMatch(SlotMatchKind.DeviceId, device.NetId, candidates);
            }
        }

        HashSet<string> names = new(acceptedNames.Where(name => !string.IsNullOrWhiteSpace(name)), StringComparer.OrdinalIgnoreCase);
        List<SlotCandidate> named = candidates.Where(slot => names.Contains(slot.Name)).ToList();
        if (named.Count == 1)
        {
            return new SlotMatch(SlotMatchKind.UniqueName, named[0].NetId, candidates);
        }

        if (named.Count > 1)
        {
            return new SlotMatch(SlotMatchKind.AmbiguousName, 0, named);
        }

        return new SlotMatch(SlotMatchKind.ManualClaim, 0, candidates);
    }
}
