using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Switchboard;

internal sealed record StableAddress(string Host, string? Record = null);
internal sealed record StableCutover(string Instance, string PreviousGeneration, string CandidateGeneration);
internal sealed record StableReservation(string Account, string Zone, string Domain, string Name,
    string Target, string? Tunnel, StableAddress Current, StableAddress? Candidate = null, StableAddress? Retired = null, bool PendingCutover = false, string? PendingSetupRecord = null,
    Guid? ManagementVersion = null, Guid? ConnectorVersion = null, bool ExplicitStart = false,
    StableReservation? PriorOwner = null, StableCutover? Cutover = null);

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

    internal async Task VerifyTunnel(StableReservation reservation, CancellationToken cancellation) {
        var tunnel = await Send(HttpMethod.Get, $"{Tunnels}/{reservation.Tunnel}", null, cancellation);
        if (Required(tunnel, "id") != reservation.Tunnel || Required(tunnel, "name") != reservation.Name ||
            !string.Equals(Required(tunnel, "account_tag"), reservation.Account, StringComparison.OrdinalIgnoreCase) ||
            Required(tunnel, "config_src") != "cloudflare" ||
            SharingPipe.Field(tunnel, "deleted_at").ValueKind != JsonValueKind.Null)
            throw new IOException("The saved Cloudflare tunnel could not be verified.");
    }

    internal async Task RetireTunnel(StableReservation reservation, string retainedTunnel, string caPath,
        CancellationToken cancellation, bool unpublished = false) {
        var matches = await FindTunnels(reservation.Name, cancellation);
        if (unpublished && reservation.Tunnel == null && matches.Length == 0) return;
        if (unpublished && reservation.Tunnel == null && matches.Length == 1) {
            var id = Required(matches[0], "id");
            if (!Guid.TryParseExact(id, "D", out _)) throw new IOException("Cloudflare returned an invalid tunnel ID.");
            reservation = reservation with { Tunnel = id };
        }
        if (reservation.Tunnel == null || string.Equals(reservation.Tunnel, retainedTunnel, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The previous Cloudflare tunnel is still in use by the reserved link.");
        var path = $"{Tunnels}/{reservation.Tunnel}";
        if (matches.Length != 0) {
            if (matches.Length != 1 || Required(matches[0], "id") != reservation.Tunnel)
                throw new IOException("The previous Cloudflare tunnel changed ownership.");
            await VerifyTunnel(reservation, cancellation);
            await VerifyDedicatedRoute(reservation, caPath, cancellation, allowEmpty: unpublished);
            var routes = await Send(HttpMethod.Get,
                $"accounts/{account}/teamnet/routes?tunnel_id={reservation.Tunnel}&is_deleted=false&per_page=1",
                null, cancellation);
            if (routes.ValueKind != JsonValueKind.Array || routes.GetArrayLength() != 0)
                throw new IOException("The previous tunnel still has private network routes. Review them before retrying.");
            var connections = await Send(HttpMethod.Get, path + "/connections", null, cancellation);
            if (connections.ValueKind != JsonValueKind.Array || connections.GetArrayLength() != 0)
                throw new IOException("The previous tunnel still has connectors. Stop them before retrying.");
            await DeleteRecord(reservation, reservation.Current, cancellation, requireUnchanged: true);
            await Send(HttpMethod.Delete, path, null, cancellation);
        } else {
            await DeleteRecord(reservation, reservation.Current, cancellation, requireUnchanged: true);
        }
    }

    private async Task<JsonElement[]> FindTunnels(string name, CancellationToken cancellation) {
        var live = await Send(HttpMethod.Get, Tunnels + "?is_deleted=false&name=" + Uri.EscapeDataString(name), null, cancellation);
        if (live.ValueKind != JsonValueKind.Array) throw new IOException("Cloudflare returned an invalid tunnel list.");
        return live.EnumerateArray().Where(item => SharingPipe.ReadString(item, "name") == name).ToArray();
    }

    internal async Task VerifyDedicatedRoute(StableReservation reservation, string caPath, CancellationToken cancellation,
        bool allowEmpty = false) {
        var configuration = await Send(HttpMethod.Get, $"{Tunnels}/{reservation.Tunnel}/configurations", null, cancellation);
        var ingress = SharingPipe.Field(SharingPipe.Field(configuration, "config"), "ingress");
        if (allowEmpty && ingress.ValueKind == JsonValueKind.Array && ingress.GetArrayLength() == 0) return;
        if (ingress.ValueKind != JsonValueKind.Array || ingress.GetArrayLength() != 2 ||
            SharingPipe.ReadString(ingress[0], "hostname") != reservation.Current.Host ||
            SharingPipe.ReadString(ingress[0], "service") != reservation.Target ||
            SharingPipe.Field(ingress[0], "path").ValueKind == JsonValueKind.String ||
            SharingPipe.ReadString(SharingPipe.Field(ingress[0], "originRequest"), "originServerName") != SharingProof.OriginServerName ||
            SharingPipe.ReadString(SharingPipe.Field(ingress[0], "originRequest"), "caPool") != caPath ||
            SharingPipe.Field(SharingPipe.Field(ingress[0], "originRequest"), "noTLSVerify").ValueKind == JsonValueKind.True ||
            SharingPipe.ReadString(ingress[1], "hostname") != null ||
            SharingPipe.ReadString(ingress[1], "service") != "http_status:404")
            throw new IOException("The tunnel route could not be verified. Review its Cloudflare configuration before retrying.");
    }

    internal async Task WriteProbe(string host, string marker, string? recordedId, Action<string?> rememberId,
        CancellationToken cancellation) {
        await RemoveProbe(host, marker, recordedId, rememberId, cancellation);
        rememberId(null);
        try {
            await Send(HttpMethod.Post, Records, new {
                type = "TXT", name = host, content = marker, comment = marker, ttl = 60
            }, cancellation);
        } catch (Exception error) when (!cancellation.IsCancellationRequested && error is IOException or HttpRequestException or OperationCanceledException) {
            if (!await RemoveProbe(host, marker, null, rememberId, cancellation)) throw;
            return;
        }
        if (!await RemoveProbe(host, marker, null, rememberId, cancellation))
            throw new IOException("The DNS write probe could not be verified.");
    }

    internal async Task<bool> RemoveProbe(string host, string marker, string? recordedId, Action<string?> rememberId,
        CancellationToken cancellation) {
        var records = await RecordsFor(host, cancellation);
        if (records.Length == 0) return false;
        if (records.Length != 1 || Required(records[0], "type") != "TXT" ||
            Required(records[0], "comment") != marker ||
            Required(records[0], "content").Trim('"') != marker)
            throw new IOException("The temporary DNS record could not be identified.");
        var id = RecordId(records[0]);
        if (recordedId != null && id != recordedId) throw new IOException("The temporary DNS record changed identity.");
        rememberId(id);
        await Send(HttpMethod.Delete, $"{Records}/{id}", null, cancellation);
        if ((await RecordsFor(host, cancellation)).Length != 0)
            throw new IOException("The temporary DNS record is still present. Retry with access to this zone.");
        return true;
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

    internal async Task DeleteRecord(StableReservation reservation, StableAddress address, CancellationToken cancellation,
        bool requireUnchanged = false) {
        var found = await RecordsFor(address.Host, cancellation);
        var record = found.SingleOrDefault(value => Owned(value, reservation, address));
        if (record.ValueKind == JsonValueKind.Undefined) {
            if (requireUnchanged && found.Length != 0) throw new IOException("The retired Cloudflare record changed ownership.");
            return;
        }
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
