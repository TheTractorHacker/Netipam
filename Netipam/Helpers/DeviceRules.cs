using Microsoft.EntityFrameworkCore;
using Netipam.Data;

namespace Netipam.Helpers;

/// <summary>
/// Input rules for device records. Callers apply them only to values the user actually changed, so a record that
/// already holds a bad or duplicate value can still be edited.
/// </summary>
public static class DeviceRules
{
    /// <summary>aa:bb:cc:dd:ee:ff, or null. Accepts ':' / '-' pairs, Cisco dotted quads and bare 12 hex digits.</summary>
    public static string? CanonicalMac(string? text)
    {
        var t = (text ?? "").Trim().ToLowerInvariant();
        var sep = t.FirstOrDefault(c => c is ':' or '-' or '.');
        var parts = sep == default ? new[] { t } : t.Split(sep);
        var shapeOk = sep switch
        {
            default(char) => t.Length == 12,
            '.' => parts.Length == 3 && parts.All(p => p.Length == 4),
            _ => parts.Length == 6 && parts.All(p => p.Length == 2),
        };
        var hex = string.Concat(parts);
        if (!shapeOk || !hex.All(Uri.IsHexDigit)) return null;
        return string.Join(":", Enumerable.Range(0, 6).Select(i => hex.Substring(i * 2, 2)));
    }

    /// <summary>Name of another device that has this MAC, however it was written.</summary>
    public static async Task<string?> MacOwnerAsync(AppDbContext db, string canonicalMac, int selfId, CancellationToken ct)
    {
        var rows = await db.Devices.AsNoTracking().Where(d => d.Id != selfId && d.MacAddress != null)
            .Select(d => new { d.Name, d.MacAddress }).ToListAsync(ct);
        return rows.FirstOrDefault(r => CanonicalMac(r.MacAddress) == canonicalMac)?.Name;
    }

    /// <summary>Validates a new or changed device IP and returns it in canonical form.</summary>
    public static async Task<(string? Ip, string? Error)> CheckIpAsync(AppDbContext db, string text, int selfId, CancellationToken ct)
    {
        if (!IpCidr.TryParseIPv4(text, out var value, out _))
            return (null, "Enter a plain IPv4 address such as 192.168.1.10 (no port, text or leading zeros). Ports belong in the monitor port or access link.");
        var ip = IpCidr.UIntToIPv4(value);

        foreach (var cidr in await db.Subnets.AsNoTracking().Select(s => s.Cidr).ToListAsync(ct))
        {
            if (!IpCidr.TryParseIPv4Cidr(cidr ?? "", out var info, out _)) continue;
            if (SubnetOccupancy.InRange(info, value) && !SubnetOccupancy.IsUsable(info, value))
                return (null, $"{ip} is the {(value == info.NetworkUInt ? "network" : "broadcast")} address of {info.Cidr}.");
        }

        var others = await db.Devices.AsNoTracking().Where(d => d.Id != selfId && d.IpAddress != null && d.IpAddress != "")
            .Select(d => new { d.Name, d.IpAddress }).ToListAsync(ct);
        var clash = others.FirstOrDefault(o => SubnetOccupancy.TryIp(o.IpAddress, out var u) && u == value);
        return clash is null ? (ip, null) : (null, $"IP address {ip} is already used by '{clash.Name}'.");
    }

    /// <summary>Checks a new or changed rack placement. Field is the form field the error belongs to.</summary>
    public static async Task<(string Field, string Error)?> CheckPlacementAsync(
        AppDbContext db, int rackId, int? position, int? size, int selfId, CancellationToken ct)
    {
        if (position is not int pos) return null;
        var units = await db.Racks.AsNoTracking().Where(r => r.Id == rackId).Select(r => r.RackUnits).FirstOrDefaultAsync(ct)
                    ?? DefaultRackUnits;
        if (pos > units) return ("rackUPosition", $"U{pos} is beyond the top of this {units}U rack.");
        if (size is not int sz) return null;
        var top = pos + sz - 1;
        if (top > units) return ("rackUSize", $"U{pos}-U{top} does not fit in this {units}U rack.");

        var others = await db.Devices.AsNoTracking()
            .Where(d => d.RackId == rackId && d.Id != selfId && d.RackUPosition != null && d.RackUSize != null)
            .Select(d => new { d.Name, Position = d.RackUPosition!.Value, Size = d.RackUSize!.Value })
            .ToListAsync(ct);
        var hit = others.FirstOrDefault(o => pos <= o.Position + Math.Max(1, o.Size) - 1 && o.Position <= top);
        return hit is null ? null : ("rackUPosition", $"Overlaps '{hit.Name}' at U{hit.Position}.");
    }

    public const int DefaultRackUnits = 42;
}
