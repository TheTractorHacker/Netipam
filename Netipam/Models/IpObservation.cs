namespace Netipam.Data;

/// <summary>
/// An address that a network scan found answering, whether or not any device record uses it.
/// This is what lets the address map say "in use (unmanaged)" instead of wrongly calling it free.
/// </summary>
public class IpObservation
{
    public int Id { get; set; }
    public string IpAddress { get; set; } = "";
    public string? Hostname { get; set; }
    public string? MacAddress { get; set; }
    /// <summary>Open TCP ports from the last scan, comma separated.</summary>
    public string? OpenPorts { get; set; }
    public DateTime FirstSeenUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
}
