using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Switchboard;

internal sealed record SharingLinks(string Web, string Api, string Mcp);

internal sealed class SharingProof {
    internal const string OriginServerName = "switchboard-ingress.local";
    internal const int StageReserveMilliseconds = 10_000;
    internal static long StageBudget(long expiresAt) {
        var remaining = expiresAt - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - StageReserveMilliseconds;
        return remaining > 0 ? remaining : throw new TimeoutException();
    }
    private static readonly HttpClient PublicHttps = new(new HttpClientHandler {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseDefaultCredentials = false,
        UseProxy = false
    });

    internal static string? InstantAnnouncement(string message) {
        var match = Regex.Match(message, @"^\|\s+(https://[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.trycloudflare\.com)\s+\|$",
            RegexOptions.CultureInvariant);
        return match.Success ? match.Groups[1].Value : null;
    }

    internal static async Task AwaitPublication(string origin, long expiresAt, CancellationToken cancellation,
        HttpClient? client = null) {
        cancellation.ThrowIfCancellationRequested();
        var host = new Uri(origin).IdnHost;
        var url = new Uri("https://cloudflare-dns.com/dns-query?name=" + Uri.EscapeDataString(host) + "&type=A");
        var remaining = Math.Min(50_000, StageBudget(expiresAt));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(remaining));
        try {
            while (true) {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                attempt.CancelAfter(TimeSpan.FromSeconds(3));
                try {
                    using var response = JsonDocument.Parse(await Read(client ?? PublicHttps, url, 16384, attempt.Token,
                        "application/dns-json"));
                    var status = SharingPipe.Field(response.RootElement, "Status");
                    if (status.ValueKind != JsonValueKind.Number || !status.TryGetInt32(out var code) || code is not (0 or 3))
                        break;
                    var answers = SharingPipe.Field(response.RootElement, "Answer");
                    if (code == 0 && answers.ValueKind == JsonValueKind.Array && answers.EnumerateArray().Any(IsAddress))
                        break;
                } catch (Exception error) when (error is HttpRequestException or JsonException or IOException ||
                    error is OperationCanceledException && !deadline.IsCancellationRequested) {
                    // Resolver unavailable. The native HTTPS proof still decides whether the route works.
                    break;
                }
                await Task.Delay(TimeSpan.FromSeconds(1), deadline.Token);
            }
            deadline.Token.ThrowIfCancellationRequested();
        } catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) {
            throw new TimeoutException();
        }
    }

    private static bool IsAddress(JsonElement answer) =>
        SharingPipe.Field(answer, "type") is { ValueKind: JsonValueKind.Number } type &&
        type.TryGetInt32(out var value) && value == 1 &&
        IPAddress.TryParse(SharingPipe.ReadString(answer, "data"), out var address) &&
        address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork;

    internal static async Task<string> Attest(JsonElement staged, string origin, string generation,
        CancellationToken cancellation, HttpClient? client = null) {
        var probe = SharingPipe.ReadString(staged, "probeUrl");
        var expected = SharingPipe.ReadString(staged, "expectedResponse");
        var expiry = SharingPipe.Field(staged, "expiresAt");
        if (SharingPipe.ReadString(staged, "generation") != generation ||
            probe == null || !probe.StartsWith(origin + "/.well-known/switchboard-ingress-proof?challenge=", StringComparison.Ordinal) ||
            !Uri.TryCreate(probe, UriKind.Absolute, out var url) || url.GetLeftPart(UriPartial.Authority) != origin ||
            url.Scheme != "https" || url.Fragment.Length != 0 ||
            string.IsNullOrEmpty(expected) || expected.Length > 512 ||
            expiry.ValueKind != JsonValueKind.Number || !expiry.TryGetInt64(out var expiresAt))
            throw new IOException("Switchboard returned an invalid Public Sharing challenge.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var remaining = Math.Min(50_000, expiresAt - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 1500);
        if (remaining <= 0) throw new IOException("The Public Sharing challenge expired.");
        deadline.CancelAfter(TimeSpan.FromMilliseconds(remaining));
        var transport = client ?? PublicHttps;
        while (true) {
            var retry = false;
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            attempt.CancelAfter(TimeSpan.FromSeconds(5));
            try {
                var response = await Read(transport, url, 512, attempt.Token);
                if (response.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(expected))) {
                    deadline.Token.ThrowIfCancellationRequested();
                    return expected;
                }
                throw new IOException("The public link reached a different installation.");
            } catch (HttpRequestException error) when (error.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError ||
                error.StatusCode == HttpStatusCode.NotFound || (int?)error.StatusCode >= 500) {
                retry = true;
            } catch (OperationCanceledException) when (!deadline.IsCancellationRequested) {
                retry = true;
            }
            if (retry) await Task.Delay(TimeSpan.FromMilliseconds(750), deadline.Token);
        }
    }

    internal static async Task<SharingLinks> VerifyDiscovery(JsonElement snapshot, string origin,
        string mode, string generation, CancellationToken cancellation, HttpClient? client = null) {
        var urls = SharingPipe.Field(snapshot, "urls");
        if (SharingPipe.ReadString(snapshot, "state") != "online" ||
            SharingPipe.ReadString(snapshot, "mode") != mode ||
            SharingPipe.ReadString(snapshot, "generation") != generation ||
            SharingPipe.ReadString(urls, "web") != origin + "/" ||
            SharingPipe.ReadString(urls, "api") != origin + "/api" ||
            SharingPipe.ReadString(urls, "mcp") != origin + "/mcp")
            throw new IOException("Switchboard returned unexpected public URLs.");

        var transport = client ?? PublicHttps;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var issuer = JsonDocument.Parse(await Read(transport, new Uri(origin + "/.well-known/oauth-authorization-server"), 16384, deadline.Token));
        using var resource = JsonDocument.Parse(await Read(transport, new Uri(origin + "/.well-known/oauth-protected-resource/mcp"), 16384, deadline.Token));
        var servers = SharingPipe.Field(resource.RootElement, "authorization_servers");
        if (SharingPipe.ReadString(issuer.RootElement, "issuer") != origin ||
            SharingPipe.ReadString(resource.RootElement, "resource") != origin + "/mcp" ||
            servers.ValueKind != JsonValueKind.Array || servers.GetArrayLength() != 1 ||
            servers[0].ValueKind != JsonValueKind.String || servers[0].GetString() != origin)
            throw new IOException("Public OAuth discovery did not match the Switchboard installation.");
        deadline.Token.ThrowIfCancellationRequested();
        return new(origin + "/", origin + "/api", origin + "/mcp");
    }

    private static async Task<byte[]> Read(HttpClient client, Uri url, int limit, CancellationToken cancellation,
        string? accept = null) {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
        if (accept != null) request.Headers.Accept.ParseAdd(accept);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException("The public HTTPS check did not return HTTP 200.", null, response.StatusCode);
        if (response.Content.Headers.ContentLength > limit) throw new IOException("The public HTTPS response was too large.");
        var bytes = new byte[limit + 1];
        using var body = await response.Content.ReadAsStreamAsync(cancellation);
        var offset = 0;
        while (offset < bytes.Length) {
            var read = await body.ReadAsync(bytes.AsMemory(offset), cancellation);
            if (read == 0) return bytes[..offset];
            offset += read;
        }
        throw new IOException("The public HTTPS response was too large.");
    }
}
