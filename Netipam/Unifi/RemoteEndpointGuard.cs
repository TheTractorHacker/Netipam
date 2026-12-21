using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Netipam.Unifi;

/// <summary>
/// Validation for admin-configured controller URLs (UniFi, Proxmox) and helpers for reading their responses safely.
/// Private LAN ranges are allowed on purpose (the controllers live there); link-local (169.254.0.0/16, fe80::/10)
/// is blocked because it hosts cloud metadata services.
/// </summary>
public static class RemoteEndpointGuard
{
    /// <summary>Returns an error message, or null when the URL is an acceptable base URL.</summary>
    public static string? ValidateBaseUrl(string? raw, string label)
    {
        var s = (raw ?? "").Trim();
        if (s.Length == 0) return $"{label} URL is required.";
        if (s.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            return $"{label} URL must not contain spaces or control characters.";
        if (s.Contains('?') || s.Contains('#'))
            return $"{label} URL must not contain a query string (?) or fragment (#).";
        if (!Uri.TryCreate(s, UriKind.Absolute, out var uri))
            return $"{label} URL must be an absolute URL such as https://192.168.1.1.";
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return $"{label} URL must start with http:// or https://.";
        if (!string.IsNullOrEmpty(uri.UserInfo) || s.Contains('@'))
            return $"{label} URL must not contain a username or password (user@host).";
        if (string.IsNullOrWhiteSpace(uri.Host))
            return $"{label} URL must include a host.";
        if (IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var ip) && IsBlocked(ip))
            return $"{label} URL points to a link-local address (169.254.x.x / fe80::), which is not allowed.";
        return null;
    }

    /// <summary>Parses and validates the URL, resolving the host to make sure it is not link-local. Throws on failure.</summary>
    public static async Task<Uri> EnsureSafeAsync(string? raw, string label, CancellationToken ct)
    {
        var err = ValidateBaseUrl(raw, label);
        if (err is not null) throw new InvalidOperationException(err);
        var uri = new Uri(raw!.Trim(), UriKind.Absolute);
        await EnsureHostAllowedAsync(uri, label, ct);
        return uri;
    }

    /// <summary>Resolves the host of an outgoing request and rejects link-local targets.</summary>
    public static async Task EnsureHostAllowedAsync(Uri uri, string label, CancellationToken ct)
    {
        var host = uri.IdnHost.Trim('[', ']');
        if (IPAddress.TryParse(host, out var literal))
        {
            if (IsBlocked(literal))
                throw new InvalidOperationException($"{label} URL points to a link-local address, which is not allowed.");
            return;
        }

        IPAddress[] addrs;
        try { addrs = await Dns.GetHostAddressesAsync(host, ct); }
        catch (SocketException)
        {
            // Let the HTTP request report the DNS failure in its usual friendly way.
            return;
        }
        if (addrs.Any(IsBlocked))
            throw new InvalidOperationException($"{label} host '{host}' resolves to a link-local address, which is not allowed.");
    }

    public static bool IsBlocked(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 169 && b[1] == 254;
        }
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            return ip.IsIPv6LinkLocal;
        return false;
    }

    /// <summary>Reads at most <paramref name="maxBytes"/> of the body; throws when the remote sends more.</summary>
    public static async Task<byte[]> ReadCappedAsync(HttpContent content, long maxBytes, string label, CancellationToken ct)
    {
        if (content.Headers.ContentLength is long len && len > maxBytes)
            throw new InvalidOperationException($"{label} response is too large ({len / 1024 / 1024} MB; limit {maxBytes / 1024 / 1024} MB).");

        await using var stream = await content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            if (ms.Length + read > maxBytes)
                throw new InvalidOperationException($"{label} response is too large (limit {maxBytes / 1024 / 1024} MB).");
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    /// <summary>Short, single-line excerpt of a response body for server-side logs only. Never return it to clients.</summary>
    public static async Task<string> ReadLogSnippetAsync(HttpContent? content, CancellationToken ct, int maxChars = 300)
    {
        if (content is null) return "(none)";
        try
        {
            await using var stream = await content.ReadAsStreamAsync(ct);
            var buf = new byte[maxChars * 4];
            var total = 0;
            int n;
            while (total < buf.Length && (n = await stream.ReadAsync(buf.AsMemory(total, buf.Length - total), ct)) > 0)
                total += n;
            var s = Encoding.UTF8.GetString(buf, 0, total);
            s = new string(s.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
            if (s.Length == 0) return "(empty)";
            return s.Length <= maxChars ? s : s[..maxChars] + "...";
        }
        catch
        {
            return "(unreadable body)";
        }
    }

    /// <summary>Status text derived from the code only (the remote's reason phrase is not echoed).</summary>
    public static string StatusText(HttpStatusCode code)
    {
        var name = Enum.IsDefined(code) ? code.ToString() : "";
        // Insert spaces into PascalCase names: "ServiceUnavailable" -> "Service Unavailable".
        var sb = new StringBuilder();
        foreach (var c in name)
        {
            if (sb.Length > 0 && char.IsUpper(c)) sb.Append(' ');
            sb.Append(c);
        }
        return sb.Length == 0 ? ((int)code).ToString() : $"{(int)code} {sb}";
    }
}
