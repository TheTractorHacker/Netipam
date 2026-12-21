using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Netipam.Data;

namespace Netipam.Helpers;

/// <summary>
/// The one rule for "is this address taken", shared by the dashboard, subnet list, /24 block summaries and exports:
/// device records first, then unexpired scan observations, then reservations; an address is counted once.
/// </summary>
public static partial class SubnetOccupancy
{
    /// <summary>An address a scan saw answering counts as occupied for this long.</summary>
    public const int ObservationDays = 30;

    [GeneratedRegex(@"\b(?:(?:25[0-5]|2[0-4]\d|1?\d?\d)\.){3}(?:25[0-5]|2[0-4]\d|1?\d?\d)\b")]
    private static partial Regex FirstIPv4();

    /// <summary>Reads the first IPv4 address out of a stored value (older records may carry extra text).</summary>
    public static bool TryIp(string? text, out uint value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var m = FirstIPv4().Match(text);
        return m.Success && IpCidr.TryParseIPv4(m.Value, out value, out _);
    }

    public static List<uint> ParseAll(IEnumerable<string?> texts)
    {
        var list = new List<uint>();
        foreach (var t in texts)
            if (TryIp(t, out var u)) list.Add(u);
        return list;
    }

    public static bool InRange(IpCidr.CidrInfo info, uint ip) => ip >= info.NetworkUInt && ip <= info.BroadcastUInt;

    /// <summary>Inside the subnet and not its network or broadcast address (/31 and /32 have neither).</summary>
    public static bool IsUsable(IpCidr.CidrInfo info, uint ip)
        => InRange(info, ip) && (info.PrefixLength >= 31 || (ip != info.NetworkUInt && ip != info.BroadcastUInt));

    public static async Task<List<uint>> SeenIpsAsync(AppDbContext db, CancellationToken ct)
    {
        var since = DateTime.UtcNow.AddDays(-ObservationDays);
        return ParseAll(await db.IpObservations.AsNoTracking().Where(o => o.LastSeenUtc >= since)
            .Select(o => o.IpAddress).ToListAsync(ct));
    }

    /// <summary>
    /// Whether a reservation takes its address out of the free count. A "DHCP" mark is pool space, counted as
    /// free like the configured DHCP range (the address map shows both as free).
    /// </summary>
    public static bool Holds(IpReservationStatus status) => status != IpReservationStatus.Dhcp;

    /// <summary>The three sets never share an address.</summary>
    public sealed record Counts(HashSet<uint> Used, HashSet<uint> Seen, HashSet<uint> Reserved, long Free);

    public static Counts Classify(IpCidr.CidrInfo info, IEnumerable<uint> deviceIps, IEnumerable<uint> seenIps, IEnumerable<uint> reservedIps)
    {
        var used = deviceIps.Where(u => InRange(info, u)).ToHashSet();
        var seen = seenIps.Where(u => IsUsable(info, u) && !used.Contains(u)).ToHashSet();
        var reserved = reservedIps.Where(u => IsUsable(info, u) && !used.Contains(u) && !seen.Contains(u)).ToHashSet();
        var free = info.UsableAddresses - used.Count(u => IsUsable(info, u)) - seen.Count - reserved.Count;
        return new Counts(used, seen, reserved, Math.Max(0, free));
    }
}
