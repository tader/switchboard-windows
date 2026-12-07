using System.Net;
using System.Text.Json;
using Switchboard;

internal static class ProviderChecks {
    internal static async Task Run() {
        var accountId = new string('a', 32);
        var zoneId = new string('b', 32);
        var recordId = new string('c', 32);
        var tunnelId = "e9c4a60a-2d50-49ff-860b-05e667435891";
        const string domain = "example.test";
        const string host = "switchboard-example.example.test";
        const string candidate = "switchboard-replacement.example.test";
        const string name = "switchboard-installation";
        const string target = "https://127.0.0.1:8765";
        const string caFile = "origin-ca.pem";
        var reservation = new StableReservation(accountId, zoneId, domain, name, target, tunnelId, new(host, recordId));
        var responses = new Queue<(HttpMethod Method, string End, object Result, Action<JsonElement>? Check)>();
        void Expect(HttpMethod method, string end, object result, Action<JsonElement>? check = null) =>
            responses.Enqueue((method, end, result, check));
        using var transport = new HttpClient(new ProviderFixture(async (request, cancellation) => {
            var step = responses.Dequeue();
            Require(request.Method == step.Method && request.RequestUri!.PathAndQuery.EndsWith(step.End, StringComparison.Ordinal), "Unexpected Cloudflare operation.");
            Require(request.Headers.Authorization?.Parameter == "managed-token" && !request.Headers.Contains("Cookie"), "Unexpected provider authentication.");
            if (step.Check != null) {
                using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellation));
                step.Check(document.RootElement);
            }
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { success = true, result = step.Result })) };
        })) { BaseAddress = new Uri("https://fixture.invalid/client/v4/") };
        var client = CloudflareAccount.Connect(accountId, zoneId, "managed-token", transport);
        Expect(HttpMethod.Get, "/zones/" + zoneId, new { name = domain, account = new { id = accountId } });
        Require(await client.Domain(default) == domain, "Cloudflare domain mismatch.");

        Expect(HttpMethod.Get, "?is_deleted=false&name=" + name, Array.Empty<object>());
        Expect(HttpMethod.Post, "/cfd_tunnel", new { id = tunnelId }, result =>
            Require(result.GetProperty("config_src").GetString() == "cloudflare", "Stable tunnel must be remotely managed."));
        Require(await client.EnsureTunnel(name, default) == tunnelId, "Stable tunnel could not be created.");
        Expect(HttpMethod.Get, "?is_deleted=false&name=" + name, new[] { new { id = tunnelId, name } });
        Require(await client.EnsureTunnel(name, default) == tunnelId, "The existing tunnel could not be recovered.");

        Expect(HttpMethod.Put, "/configurations", new { }, result => {
            var rules = result.GetProperty("config").GetProperty("ingress");
            Require(rules.GetArrayLength() == 3 && rules[2].GetProperty("service").GetString() == "http_status:404", "Rotation requires both exact hosts and a fail-closed catch-all.");
            Require(rules[0].GetProperty("hostname").GetString() == host && rules[1].GetProperty("hostname").GetString() == candidate, "Unexpected route during rotation.");
            foreach (var rule in new[] { rules[0], rules[1] }) {
                var policy = rule.GetProperty("originRequest");
                Require(rule.GetProperty("service").GetString() == target &&
                    policy.GetProperty("originServerName").GetString() == SharingProof.OriginServerName &&
                    policy.GetProperty("caPool").GetString() == caFile &&
                    !policy.TryGetProperty("noTLSVerify", out _) && !policy.TryGetProperty("httpHostHeader", out _),
                    "The rule disabled origin TLS verification or rewrote the HTTP Host.");
            }
        });
        await client.Configure(reservation, [reservation.Current, new(candidate)], caFile, default);
        Expect(HttpMethod.Get, "?name=" + host, new[] { new { id = recordId, name = host, type = "CNAME", content = tunnelId + ".cfargotunnel.com", comment = "other", proxied = true } });
        try {
            await client.EnsureRecord(reservation, reservation.Current, default);
            throw new Exception("An unrelated DNS record was accepted.");
        } catch (IOException) { }
        Expect(HttpMethod.Get, "?name=" + host, new[] { new { id = recordId, name = host, type = "CNAME", content = tunnelId + ".cfargotunnel.com", comment = "other", proxied = true } });
        await client.DeleteRecord(reservation, reservation.Current, default);
        Expect(HttpMethod.Get, "?name=" + host, new[] { new { id = recordId, name = host, type = "CNAME", content = tunnelId + ".cfargotunnel.com", comment = name, proxied = true } });
        Expect(HttpMethod.Delete, "/dns_records/" + recordId, new { id = recordId });
        await client.DeleteRecord(reservation, reservation.Current, default);
        var recorded = reservation.Current with { Record = recordId };
        var replacement = new string('d', 32);
        var ownedRecord = new { id = recordId, name = host, type = "CNAME", content = tunnelId + ".cfargotunnel.com", comment = name, proxied = true };
        Expect(HttpMethod.Get, "?name=" + host, new[] { ownedRecord });
        Require(await client.EnsureRecord(reservation, recorded, default) == recordId, "The exact recorded DNS ID was rejected.");
        foreach (var response in new object[] {
            new[] { new { id = replacement, ownedRecord.name, ownedRecord.type, ownedRecord.content, ownedRecord.comment, ownedRecord.proxied } },
            Array.Empty<object>()
        }) {
            Expect(HttpMethod.Get, "?name=" + host, response);
            try {
                await client.EnsureRecord(reservation, recorded, default);
                throw new Exception("Recovery accepted a different or missing recorded DNS ID.");
            } catch (IOException) { }
        }
        const string marker = "switchboard-verify-fixture";
        const string probeHost = marker + "." + domain;
        var probeRecord = new { id = recordId, name = probeHost, type = "TXT", comment = marker, content = marker };
        string? probeId = null;
        Expect(HttpMethod.Get, "?name=" + probeHost, Array.Empty<object>());
        Expect(HttpMethod.Post, "/dns_records", probeRecord, payload =>
            Require(payload.GetProperty("comment").GetString() == marker, "The probe lacked its ownership marker."));
        Expect(HttpMethod.Get, "?name=" + probeHost, new[] { probeRecord });
        Expect(HttpMethod.Delete, "/dns_records/" + recordId, new { id = recordId });
        Expect(HttpMethod.Get, "?name=" + probeHost, Array.Empty<object>());
        await client.WriteProbe(probeHost, marker, null, id => probeId = id, default);
        Require(probeId == recordId, "The verified probe ID was not recorded before deletion.");
        Expect(HttpMethod.Get, "?name=" + probeHost, new[] { probeRecord });
        try {
            await client.WriteProbe(probeHost, marker, replacement, _ => { }, default);
            throw new Exception("A probe with a different record ID was accepted.");
        } catch (IOException) { }
        var tunnel = new { id = tunnelId, name, account_tag = accountId, config_src = "cloudflare", deleted_at = (string?)null };
        object Route(string routeHost) => new {
            hostname = routeHost, service = target,
            originRequest = new { originServerName = SharingProof.OriginServerName, caPool = caFile }
        };
        var fallback = new { service = "http_status:404" };
        var retained = Guid.NewGuid().ToString("D");
        foreach (var extraRoute in new[] { true, false }) {
            Expect(HttpMethod.Get, "?is_deleted=false&name=" + name, new[] { tunnel });
            Expect(HttpMethod.Get, "/cfd_tunnel/" + tunnelId, tunnel);
            object[] ingress = extraRoute ? [Route(host), Route(candidate), fallback] : [Route(host), fallback];
            Expect(HttpMethod.Get, "/configurations", new { config = new { ingress } });
            if (!extraRoute) {
                Expect(HttpMethod.Get, "/teamnet/routes?tunnel_id=" + tunnelId + "&is_deleted=false&per_page=1", Array.Empty<object>());
                Expect(HttpMethod.Get, "/connections", new[] { new { id = "still-active" } });
            }
            try {
                await client.RetireTunnel(reservation, retained, caFile, default);
                throw new Exception("Retired a tunnel that still had another route or connector.");
            } catch (IOException) { }
        }
        Require(responses.Count == 0, "A provider operation was skipped.");
        Console.WriteLine("Stable provider verification, idempotent tunnel creation, TLS rules and owned DNS cleanup passed.");
    }

    private static void Require(bool condition, string message) {
        if (!condition) throw new Exception(message);
    }

    private sealed class ProviderFixture(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
