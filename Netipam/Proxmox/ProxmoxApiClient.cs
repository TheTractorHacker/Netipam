using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Netipam.Unifi;

namespace Netipam.Proxmox;

public sealed class ProxmoxApiClient
{
    // Cluster resource lists are small; a body far beyond this is not a Proxmox API answer.
    private const long MaxResponseBytes = 16L * 1024 * 1024;

    private readonly HttpClient _http;
    private readonly ILogger<ProxmoxApiClient> _logger;

    public ProxmoxApiClient(HttpClient http, ILogger<ProxmoxApiClient> logger)
    {
        _http = http;
        _logger = logger;
    }

    public async Task<JsonDocument> GetClusterResourcesAsync(
        string baseUrl,
        string apiTokenId,
        string apiTokenSecret,
        string? type,
        CancellationToken ct = default)
    {
        EnsureConfigured(baseUrl, apiTokenId, apiTokenSecret);
        var path = string.IsNullOrWhiteSpace(type)
            ? "/api2/json/cluster/resources"
            : $"/api2/json/cluster/resources?type={Uri.EscapeDataString(type)}";
        return await SendAsync(baseUrl, apiTokenId, apiTokenSecret, path, ct);
    }

    public async Task<JsonDocument> GetVmResourcesAsync(
        string baseUrl,
        string apiTokenId,
        string apiTokenSecret,
        CancellationToken ct = default)
    {
        return await GetClusterResourcesAsync(baseUrl, apiTokenId, apiTokenSecret, "vm", ct);
    }

    public async Task<JsonDocument> GetNodesAsync(
        string baseUrl,
        string apiTokenId,
        string apiTokenSecret,
        CancellationToken ct = default)
    {
        EnsureConfigured(baseUrl, apiTokenId, apiTokenSecret);
        return await SendAsync(baseUrl, apiTokenId, apiTokenSecret, "/api2/json/nodes", ct);
    }

    public async Task<JsonDocument> GetQemuVmsAsync(
        string baseUrl,
        string apiTokenId,
        string apiTokenSecret,
        string node,
        CancellationToken ct = default)
    {
        EnsureConfigured(baseUrl, apiTokenId, apiTokenSecret);
        var n = Uri.EscapeDataString(node);
        return await SendAsync(baseUrl, apiTokenId, apiTokenSecret, $"/api2/json/nodes/{n}/qemu", ct);
    }

    public async Task<JsonDocument> GetLxcContainersAsync(
        string baseUrl,
        string apiTokenId,
        string apiTokenSecret,
        string node,
        CancellationToken ct = default)
    {
        EnsureConfigured(baseUrl, apiTokenId, apiTokenSecret);
        var n = Uri.EscapeDataString(node);
        return await SendAsync(baseUrl, apiTokenId, apiTokenSecret, $"/api2/json/nodes/{n}/lxc", ct);
    }

    public async Task<JsonDocument> GetVmConfigAsync(
        string baseUrl,
        string apiTokenId,
        string apiTokenSecret,
        string node,
        string vmType,
        int vmid,
        CancellationToken ct = default)
    {
        EnsureConfigured(baseUrl, apiTokenId, apiTokenSecret);

        var n = Uri.EscapeDataString(node);
        var t = Uri.EscapeDataString(vmType);
        var path = $"/api2/json/nodes/{n}/{t}/{vmid}/config";

        return await SendAsync(baseUrl, apiTokenId, apiTokenSecret, path, ct);
    }

    private async Task<JsonDocument> SendAsync(
        string baseUrl,
        string apiTokenId,
        string apiTokenSecret,
        string path,
        CancellationToken ct)
    {
        // Rejects query/fragment/userinfo (which would let the base URL steer the request path) and link-local hosts.
        var baseUri = await RemoteEndpointGuard.EnsureSafeAsync(baseUrl, "Proxmox", ct);
        var url = baseUri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{url}{path}");
        req.Headers.Accept.Clear();
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.TryAddWithoutValidation(
            "Authorization",
            $"PVEAPIToken={apiTokenId}={apiTokenSecret}");

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);

        if (!resp.IsSuccessStatusCode)
        {
            // Body goes to the server log only (truncated); clients get the status and a hint.
            var sample = await RemoteEndpointGuard.ReadLogSnippetAsync(resp.Content, ct);
            _logger.LogWarning("Proxmox GET {Path} failed with {Status}. Body: {Body}", path, (int)resp.StatusCode, sample);
            throw new InvalidOperationException(FailureMessage(resp.StatusCode));
        }

        var bytes = await RemoteEndpointGuard.ReadCappedAsync(resp.Content, MaxResponseBytes, "Proxmox", ct);
        if (bytes.Length == 0) return JsonDocument.Parse("{}");
        try
        {
            return JsonDocument.Parse(bytes);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Proxmox GET {Path} returned a non-JSON body.", path);
            throw new InvalidOperationException(
                "Proxmox returned a response that is not JSON. Check that the URL points at the Proxmox API (usually https://host:8006).");
        }
    }

    private static string FailureMessage(HttpStatusCode code) => code switch
    {
        HttpStatusCode.Unauthorized =>
            "Proxmox request failed (401 Unauthorized): the API token ID or secret was rejected. Token ID format is user@realm!tokenname.",
        HttpStatusCode.Forbidden =>
            "Proxmox request failed (403 Forbidden): the API token lacks permission. Grant it at least PVEAuditor on / " +
            "(or disable privilege separation for the token).",
        HttpStatusCode.NotFound =>
            "Proxmox request failed (404 Not Found): no Proxmox API at this URL. Use the host root, e.g. https://proxmox.local:8006.",
        _ => $"Proxmox request failed ({RemoteEndpointGuard.StatusText(code)}).",
    };

    private static void EnsureConfigured(string baseUrl, string apiTokenId, string apiTokenSecret)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) ||
            string.IsNullOrWhiteSpace(apiTokenId) ||
            string.IsNullOrWhiteSpace(apiTokenSecret))
        {
            throw new InvalidOperationException(
                "Proxmox is not fully configured. Set BaseUrl, ApiTokenId, and ApiTokenSecret.");
        }
    }
}
