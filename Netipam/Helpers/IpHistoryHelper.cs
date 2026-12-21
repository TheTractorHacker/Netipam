using Microsoft.EntityFrameworkCore;
using Netipam.Data;

namespace Netipam.Helpers;

public static class IpHistoryHelper
{
    /// <summary>Records history for devices that are already saved (they need their Id), then saves.</summary>
    public static async Task TrackAndSaveAsync(AppDbContext db, IEnumerable<Device> devices, string source, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        foreach (var d in devices.Distinct())
            await TrackIpChangeAsync(db, d, source, now, ct);
        await db.SaveChangesAsync(ct);
    }

    public static async Task TrackIpChangeAsync(
        AppDbContext db,
        Device device,
        string? source,
        DateTime nowUtc,
        CancellationToken ct = default)
    {
        var ip = device.IpAddress?.Trim();
        if (string.IsNullOrWhiteSpace(ip))
        {
            // IP cleared: close whatever is still open.
            var open = await db.DeviceIpHistories
                .Where(h => h.DeviceId == device.Id && h.LastSeenUtc == null)
                .ToListAsync(ct);
            foreach (var h in open) h.LastSeenUtc = nowUtc;
            return;
        }

        var port = (DisplayFormat.UsesPort(device.MonitorMode) || DisplayFormat.UsesHttp(device.MonitorMode))
            ? device.MonitorPort
            : null;

        var current = await db.DeviceIpHistories
            .Where(h => h.DeviceId == device.Id && h.LastSeenUtc == null)
            .OrderByDescending(h => h.FirstSeenUtc)
            .FirstOrDefaultAsync(ct);

        if (current is not null &&
            string.Equals(current.IpAddress, ip, StringComparison.OrdinalIgnoreCase) &&
            current.Port == port)
        {
            return;
        }

        if (current is not null)
            current.LastSeenUtc = nowUtc;

        db.DeviceIpHistories.Add(new DeviceIpHistory
        {
            DeviceId = device.Id,
            IpAddress = ip,
            Port = port,
            Source = string.IsNullOrWhiteSpace(source) ? null : source.Trim(),
            FirstSeenUtc = nowUtc
        });
    }
}
