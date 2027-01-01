using System.Text;
using System.Text.Json;

namespace Rlrs.Protocol;

/// <summary>
/// 对接 `pumice-daemon` loopback HTTP 控制面的桥接层（SPEC §3.2/§3.3/§3.4）。
/// 只注册/注销字节流服务名（`rlrs` / `rlrs.&lt;app_id&gt;` / `xfer.&lt;uuid&gt;`）与建链，
/// 绝不解析业务语义；控制面 WebSocket 与文件元数据仍由 SDK 自身处理。
/// </summary>
public sealed class PumiceBridge : IDisposable
{
    private readonly HttpClient _http;
    private readonly Uri _baseUri;

    public PumiceBridge(string baseUrl = "http://127.0.0.1:47626", HttpClient? httpClient = null)
    {
        _baseUri = new Uri(baseUrl.TrimEnd('/') + "/");
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
    }

    public Uri BaseUri => _baseUri;

    /// <summary>注册生态应用控制面服务 `rlrs.&lt;slug&gt;` → 本机 Protocol WebSocket 端口。</summary>
    public Task<JsonElement> RegisterControlServiceAsync(string appId, int protocolPort, string? owner = null)
    {
        if (!AppIds.IsValid(appId)) throw new ArgumentException("app_id 不在 14 项注册表内", nameof(appId));
        return PostAsync("/v1/services", new { name = AppIds.ForApp(appId), port = protocolPort, owner });
    }

    /// <summary>Brain 汇流服务名固定 `rlrs`。</summary>
    public Task<JsonElement> RegisterHubServiceAsync(int protocolPort, string? owner = null)
        => PostAsync("/v1/services", new { name = ProtocolConstants.HubService, port = protocolPort, owner });

    /// <summary>按次注册数据面服务 `xfer.&lt;transfer_id&gt;`（文件字节流经 Pumice，不经过本协议）。</summary>
    public Task<JsonElement> RegisterTransferServiceAsync(
        Guid transferId, int dataPort, TimeSpan? ttl = null, string? owner = null)
    {
        string name = ProtocolConstants.TransferServicePrefix + transferId.ToString("D").ToLowerInvariant();
        return PostAsync("/v1/services", new
        {
            name,
            port = dataPort,
            owner,
            ttl_seconds = (int?)(ttl ?? TimeSpan.FromMinutes(10)).TotalSeconds,
        });
    }

    public Task<JsonElement> UnregisterServiceAsync(string name, string? owner = null)
        => PostAsync("/v1/services/unregister", new { name, owner });

    public Task<JsonElement> GetStatusAsync() => GetAsync("/v1/status");
    public Task<JsonElement> GetServicesAsync() => GetAsync("/v1/services");
    public Task<JsonElement> GetPeersAsync() => GetAsync("/v1/peers");
    public Task<JsonElement> GetLinksAsync() => GetAsync("/v1/links");

    public Task<JsonElement> CreateOfferAsync(string? label = null, int? targetPort = null)
        => PostAsync("/v1/offer", new { label, target_port = targetPort });

    public Task<JsonElement> CreateAnswerAsync(string code, string? label = null)
        => PostAsync("/v1/answer", new { code, label });

    public Task<JsonElement> LinkAsync(string? code = null, string? peerFingerprint = null, int? preferredProxyPort = null)
        => PostAsync("/v1/links", new { code, peer_fingerprint = peerFingerprint, preferred_proxy_port = preferredProxyPort });

    public Task<JsonElement> RetryLinkAsync(string linkId)
        => PostAsync($"/v1/links/{Uri.EscapeDataString(linkId)}/retry", new { });

    /// <summary>
    /// 加入者侧为链路挂 `rlrs.&lt;app_id&gt;` / `xfer.&lt;uuid&gt;` 具名服务代理，
    /// 返回本地 proxy_port；断线自动重连后守护进程会按原端口重挂。
    /// </summary>
    public Task<JsonElement> AddServiceProxyAsync(string linkId, string service, int? preferredProxyPort = null)
        => PostAsync($"/v1/links/{Uri.EscapeDataString(linkId)}/proxy",
            new { service, preferred_proxy_port = preferredProxyPort ?? 0 });

    public Task<JsonElement> DeleteLinkAsync(string linkId)
        => SendAsync(HttpMethod.Delete, $"/v1/links/{Uri.EscapeDataString(linkId)}", null);

    private Task<JsonElement> GetAsync(string path) => SendAsync(HttpMethod.Get, path, null);

    private Task<JsonElement> PostAsync(string path, object body) => SendAsync(HttpMethod.Post, path, body);

    private async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body)
    {
        using var req = new HttpRequestMessage(method, new Uri(_baseUri, path.TrimStart('/')));
        if (body is not null)
            req.Content = new StringContent(ProtocolJson.Serialize(body), Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(req).ConfigureAwait(false);
        string text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        JsonDocument doc;
        try { doc = JsonDocument.Parse(text); }
        catch (JsonException ex) { throw new ProtocolException(ErrorCodes.RouteNotFound, $"Pumice 控制面响应非法：{ex.Message}"); }

        using (doc)
        {
            var root = doc.RootElement;
            if (!resp.IsSuccessStatusCode || (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False))
            {
                string code = root.TryGetProperty("error", out var e) && e.TryGetProperty("code", out var c)
                    ? c.GetString() ?? ErrorCodes.RouteNotFound : ErrorCodes.RouteNotFound;
                string msg = root.TryGetProperty("error", out e) && e.TryGetProperty("message", out var m)
                    ? m.GetString() ?? text : text;
                throw new ProtocolException(ErrorCodes.All.Contains(code) ? code : ErrorCodes.RouteNotFound,
                    $"Pumice 控制面 {method} {path} 失败：{msg}");
            }
            return root.Clone();
        }
    }

    public void Dispose() => _http.Dispose();
}
