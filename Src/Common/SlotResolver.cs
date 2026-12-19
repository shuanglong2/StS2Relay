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
            List<SlotCandidate> steamMatches = candidates
                .Where(slot => slot.SteamId == steamId || slot.NetId == steamId)
                .ToList();
            if (steamMatches.Count == 1)
            {
                return new SlotMatch(SlotMatchKind.SteamId, steamMatches[0].NetId, candidates);
            }
        }

        if (deviceId > 1)
        {
            List<SlotCandidate> deviceMatches = candidates
                .Where(slot => slot.DeviceId == deviceId || slot.NetId == deviceId)
                .ToList();
            if (deviceMatches.Count == 1)
            {
                return new SlotMatch(SlotMatchKind.DeviceId, deviceMatches[0].NetId, candidates);
            }
        }

        List<string> orderedNames = acceptedNames
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (orderedNames.Count > 0)
        {
            string primary = orderedNames[0];
            List<SlotCandidate> primaryNamed = candidates
                .Where(slot => string.Equals(slot.Name?.Trim(), primary, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (primaryNamed.Count == 1)
            {
                return new SlotMatch(SlotMatchKind.UniqueName, primaryNamed[0].NetId, candidates);
            }
        }

        HashSet<string> names = new(orderedNames, StringComparer.OrdinalIgnoreCase);
        List<SlotCandidate> named = candidates
            .Where(slot => !string.IsNullOrWhiteSpace(slot.Name) && names.Contains(slot.Name.Trim()))
            .ToList();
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
