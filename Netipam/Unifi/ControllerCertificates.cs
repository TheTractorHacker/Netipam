using System.Collections.Concurrent;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Netipam.Unifi;

/// <summary>
/// Certificate check for UniFi and Proxmox connections. Both usually present self-signed certificates, so by
/// default any certificate is accepted (with a log warning that names its fingerprint). When SHA-256
/// fingerprints are configured (Unifi:CertificateSha256 / Proxmox:CertificateSha256), a certificate is accepted
/// only if it is trusted by the system or matches one of them.
/// </summary>
public static class ControllerCertificates
{
    private static readonly ConcurrentDictionary<string, bool> Reported = new();

    public static IReadOnlySet<string> ParsePins(string? configured) =>
        (configured ?? "")
            .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Replace(":", "").ToUpperInvariant())
            .ToHashSet();

    public static RemoteCertificateValidationCallback Validator(string label, IReadOnlySet<string> pins, ILogger log) =>
        (_, certificate, _, errors) =>
        {
            if (errors == SslPolicyErrors.None) return true;
            if (certificate is null) return false;

            var fingerprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);
            if (pins.Contains(fingerprint)) return true;

            var allowed = pins.Count == 0;
            if (Reported.TryAdd($"{label}:{fingerprint}:{allowed}", true))
            {
                if (allowed)
                    log.LogWarning("{Label} certificate is not trusted and was accepted unchecked. To require it, set {Label}__CertificateSha256={Fingerprint}",
                        label, label, fingerprint);
                else
                    log.LogError("{Label} certificate {Fingerprint} does not match {Label}__CertificateSha256; connection refused.",
                        label, fingerprint, label);
            }
            return allowed;
        };
}
