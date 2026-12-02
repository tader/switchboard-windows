using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Switchboard;

internal sealed record StableAddress(string Host, string? Record = null);
internal sealed record StableReservation(string Account, string Zone, string Domain, string Name,
    string Target, string? Tunnel, StableAddress Current, StableAddress? Candidate = null, StableAddress? Retired = null, bool PendingCutover = false, string? PendingSetupRecord = null);

internal sealed class CloudflareAccount(string account, string zone, string token, HttpClient client, Action? authorize) {
    private static readonly HttpClient Api = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { BaseAddress = new Uri("https://api.cloudflare.com/client/v4/"), Timeout = TimeSpan.FromSeconds(15) };
    private string Tunnels => $"accounts/{account}/cfd_tunnel";
    private string Records => $"zones/{zone}/dns_records";

    internal static CloudflareAccount Connect(string account, string zone, string token, HttpClient? client = null, Action? authorize = null) {
        if (!Id(account) || !Id(zone)) throw new IOException("Enter the 32-character Cloudflare Account ID and Zone ID.");
        if (token.Length is < 1 or > 2048 || token.Any(c => c <= ' ' || c >= 127))
            throw new IOException("Enter a Cloudflare API token without spaces or line breaks.");
        return new(account, zone, token, client ?? Api, authorize);
    }

    internal static bool Id(string? value) => value != null && Regex.IsMatch(value, @"^[a-fA-F0-9]{32}\z");
    private static string Required(JsonElement value, string name) =>
        SharingPipe.ReadString(value, name) ?? throw new IOException("Cloudflare returned incomplete configuration.");

    internal async Task<string> Domain(CancellationToken cancellation) {
        var result = await Send(HttpMethod.Get, $"zones/{zone}", null, cancellation);
        var domain = Required(result, "name");
        if (!string.Equals(Required(result.GetProperty("account"), "id"), account, StringComparison.OrdinalIgnoreCase) ||
            domain.Length > 210 || !Regex.IsMatch(domain, @"^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]*[a-z0-9])?)+\z") ||
            domain.Split('.').Any(label => label.Length > 63))
            throw new IOException("Cloudflare could not verify this domain belongs to the selected account.");
        return domain;
    }

    internal async Task<string> EnsureTunnel(string name, CancellationToken cancellation) {
        var found = await Send(HttpMethod.Get, Tunnels + "?is_deleted=false&name=" + Uri.EscapeDataString(name), null, cancellation);
        if (found.ValueKind != JsonValueKind.Array) throw new IOException("Cloudflare returned an invalid tunnel list.");
        var matches = found.EnumerateArray().Where(tunnel => SharingPipe.ReadString(tunnel, "name") == name).ToArray();
        if (matches.Length > 1) throw new IOException("Multiple Cloudflare tunnels match this reservation.");
        var result = matches.Length == 1 ? matches[0] :
            await Send(HttpMethod.Post, Tunnels, new { name, config_src = "cloudflare" }, cancellation);
        var id = Required(result, "id");
        return Guid.TryParseExact(id, "D", out _) ? id : throw new IOException("Cloudflare returned an invalid tunnel ID.");
    }

    internal async Task<string> Connector(string tunnel, CancellationToken cancellation) {
        var result = await Send(HttpMethod.Get, $"{Tunnels}/{tunnel}/token", null, cancellation);
        return result.ValueKind == JsonValueKind.String && result.GetString() is { Length: > 0 and <= 2000 } value &&
            !value.Any(char.IsWhiteSpace) ? value : throw new IOException("Cloudflare returned an invalid connector token.");
    }

    internal async Task Configure(StableReservation reservation, IEnumerable<StableAddress> addresses,
        string caPath, CancellationToken cancellation) {
        var ingress = addresses.Select<StableAddress, object>(address => new {
            hostname = address.Host, service = reservation.Target,
            originRequest = new { originServerName = SharingProof.OriginServerName, caPool = caPath }
        }).Append(new { service = "http_status:404" }).ToArray();
        await Send(HttpMethod.Put, $"{Tunnels}/{reservation.Tunnel}/configurations", new { config = new { ingress } }, cancellation);
    }

    internal async Task<string> EnsureRecord(StableReservation reservation, StableAddress address, CancellationToken cancellation) {
        var found = await RecordsFor(address.Host, cancellation);
        if (found.Length == 1 && Owned(found[0], reservation, address)) {
            var id = RecordId(found[0]);
            if (address.Record == null || string.Equals(address.Record, id, StringComparison.OrdinalIgnoreCase)) return id;
        }
        if (address.Record != null)
            throw new IOException("The recorded Cloudflare DNS record is missing or has changed. The saved reservation was kept.");
        if (found.Length > 0) throw new IOException("That Cloudflare address is already in use.");
        var result = await Send(HttpMethod.Post, Records, new {
            type = "CNAME", name = address.Host, content = reservation.Tunnel + ".cfargotunnel.com",
            proxied = true, ttl = 1, comment = reservation.Name
        }, cancellation);
        if (!Owned(result, reservation, address)) throw new IOException("Cloudflare did not return the expected DNS record.");
        return RecordId(result);
    }

    internal async Task DeleteRecord(StableReservation reservation, StableAddress address, CancellationToken cancellation) {
        var found = await RecordsFor(address.Host, cancellation);
        var record = found.SingleOrDefault(value => Owned(value, reservation, address));
        if (record.ValueKind == JsonValueKind.Undefined) return;
        var id = Required(record, "id");
        if (!Id(id) || (address.Record != null && id != address.Record))
            throw new IOException("The retired Cloudflare record changed ownership.");
        await Send(HttpMethod.Delete, $"{Records}/{id}", null, cancellation);
    }

    private static string RecordId(JsonElement value) {
        var id = Required(value, "id");
        return Id(id) ? id : throw new IOException("Cloudflare returned an invalid DNS record ID.");
    }

    private async Task<JsonElement[]> RecordsFor(string host, CancellationToken cancellation) {
        var found = await Send(HttpMethod.Get, Records + "?name=" + Uri.EscapeDataString(host), null, cancellation);
        if (found.ValueKind != JsonValueKind.Array) throw new IOException("Cloudflare returned an invalid DNS record list.");
        return found.EnumerateArray().Where(record => SharingPipe.ReadString(record, "name") == host).ToArray();
    }

    private static bool Owned(JsonElement record, StableReservation owner, StableAddress address) =>
        SharingPipe.ReadString(record, "name") == address.Host && SharingPipe.ReadString(record, "type") == "CNAME" &&
        SharingPipe.ReadString(record, "content") == owner.Tunnel + ".cfargotunnel.com" &&
        SharingPipe.ReadString(record, "comment") == owner.Name &&
        SharingPipe.Field(record, "proxied").ValueKind == JsonValueKind.True;

    private async Task<JsonElement> Send(HttpMethod method, string path, object? body, CancellationToken cancellation) {
        cancellation.ThrowIfCancellationRequested();
        authorize?.Invoke();
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body != null) request.Content = JsonContent.Create(body);
        using var reply = await client.SendAsync(request, cancellation);
        if (!reply.IsSuccessStatusCode)
            throw new IOException("Cloudflare rejected the request. Check the token permissions and the account and zone IDs.");
        using var document = JsonDocument.Parse(await reply.Content.ReadAsStreamAsync(cancellation));
        if (SharingPipe.Field(document.RootElement, "success").ValueKind != JsonValueKind.True)
            throw new IOException("Cloudflare could not complete the request.");
        return SharingPipe.Field(document.RootElement, "result").Clone();
    }
}
