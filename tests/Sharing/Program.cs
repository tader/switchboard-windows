using System.Net;
using System.Text.Json;
using Switchboard;

static void Require(bool condition, string message) {
    if (!condition) throw new Exception(message);
}
static async Task Reject<T>(Task task) where T : Exception {
    try { await task; }
    catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}.");
}
static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

var bridge = new { protocol = 2, priorityStop = true };
var core = new {
    protocol = 2, priorityStop = true, instance = "one",
    modes = new[] { "stable" }, ingress = "loopback-tls", proof = "manager-https-v2"
};
var outbound = new Queue<JsonElement>();
var pipe = new SharingPipe((message, _) => { outbound.Enqueue(Json(message)); return Task.CompletedTask; });
JsonElement Status(object? bridgeInfo, object? coreInfo, bool ready = true, string lifecycle = "open") =>
    Json(new { @event = "status", ready, lifecycle, sharingBridge = bridgeInfo, sharing = coreInfo });

foreach (var failure in new[] {
    Status(bridge, null), Status(null, core), Status(new { protocol = 1, priorityStop = true }, core),
    Status(new { protocol = 2, priorityStop = "true" }, core), Status(bridge, core, ready: false),
    Status(bridge, core, lifecycle: "draining")
}) {
    pipe.AcceptStatus(failure);
    Require(!pipe.Supports("instant") && !pipe.Supports("stable"), "A mixed or unready pair enabled sharing.");
    await Reject<InvalidOperationException>(pipe.Request("stable", "prepare"));
}
pipe.AcceptStatus(Json(new { @event = "started", ready = true, lifecycle = "open", sharingBridge = bridge, sharing = core }));
Require(!pipe.Supports("stable"), "A started handshake enabled sharing.");
Require(outbound.Count == 0, "A rejected pair wrote a sharing request.");
pipe.AcceptStatus(Status(bridge, core));
Require(pipe.Supports("stable") && !pipe.Supports("instant"), "The advertised mode was not required.");

var start = pipe.Request("stable", "prepare");
var startMessage = outbound.Dequeue();
var stop = pipe.Request("stable", "stop");
var stopMessage = outbound.Dequeue();
Require(stopMessage.GetProperty("payload").GetProperty("operation").GetString() == "stop", "Stop waited for Start.");
var requestId = startMessage.GetProperty("requestId").GetString();
pipe.AcceptResult(Json(new { requestId, sharingBridge = bridge, state = "online" }));
await Reject<OperationCanceledException>(start);
requestId = stopMessage.GetProperty("requestId").GetString();
pipe.AcceptResult(Json(new { requestId, sharingBridge = bridge, instance = "one", state = "off" }));
Require((await stop).GetProperty("state").GetString() == "off", "Stop lost its acknowledgement.");

var recovery = pipe.Request("stable", "prepare");
requestId = outbound.Dequeue().GetProperty("requestId").GetString();
pipe.AcceptResult(Json(new { requestId, sharingBridge = bridge, error = "fixture error", code = "stable_endpoint_recovery_required" }));
await Reject<StableEndpointRecoveryException>(recovery);

var stale = pipe.Request("stable", "status");
requestId = outbound.Dequeue().GetProperty("requestId").GetString();
pipe.AcceptStatus(Status(bridge, new {
    core.protocol, core.priorityStop, instance = "two", core.modes, core.ingress, core.proof
}));
pipe.AcceptResult(Json(new { requestId, sharingBridge = bridge, state = "online" }));
await Reject<OperationCanceledException>(stale);
Require(pipe.Supports("stable"), "A supported replacement core was not detected.");

var unconfirmedStop = pipe.Request("stable", "stop");
requestId = outbound.Dequeue().GetProperty("requestId").GetString();
pipe.AcceptResult(Json(new { requestId, sharingBridge = bridge, state = "suspended" }));
await Reject<IOException>(unconfirmedStop);

foreach (var badReply in new object[] {
    new { instance = "one", state = "off" },
    new { instance = "two", state = "off", urls = new { web = "https://example.test/" } }
}) {
    var mismatch = pipe.Request("stable", "stop");
    requestId = outbound.Dequeue().GetProperty("requestId").GetString();
    var fields = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(Json(badReply))!;
    fields["requestId"] = Json(requestId!);
    fields["sharingBridge"] = Json(bridge);
    pipe.AcceptResult(Json(fields));
    await Reject<IOException>(mismatch);
}

var disconnected = pipe.Request("stable", "status");
pipe.Reset();
await Reject<OperationCanceledException>(disconnected);
Require(!pipe.Supports("stable"), "The old capability survived pipe loss.");

const string origin = "https://first-link.trycloudflare.com";
Require(SharingProof.InstantAnnouncement("| " + origin + " |") == origin, "A valid Quick Tunnel was rejected.");
foreach (var invalid in new[] { origin + ":443", origin + "/x", origin + "?q=1", "https://sub.domain.trycloudflare.com" })
    Require(SharingProof.InstantAnnouncement("| " + invalid + " |") == null, "An invalid Quick Tunnel was accepted.");

long Expiry(int seconds = 20) => DateTimeOffset.UtcNow.AddSeconds(seconds).ToUnixTimeMilliseconds();
foreach (var address in new[] { origin, "https://switchboard-fixture.example.test", "https://switchboard-replacement.example.test" }) {
    var attempts = 0;
    using var dns = new HttpClient(new Fixture((request, _) => {
        Require(request.RequestUri!.Host == "cloudflare-dns.com" && request.RequestUri.AbsolutePath == "/dns-query" &&
            request.RequestUri.Query == "?name=" + new Uri(address).Host + "&type=A" &&
            request.Headers.Accept.Single().MediaType == "application/dns-json", "Unexpected DNS publication request.");
        return new(HttpStatusCode.OK) {
            Content = new StringContent(++attempts switch {
                1 => """{"Status":3}""",
                2 => """{"Status":0,"Answer":[{"type":5,"data":"edge.example.test."}]}""",
                _ => """{"Status":0,"Answer":[{"type":1,"data":"192.0.2.1"}]}"""
            })
        };
    }));
    await SharingProof.AwaitPublication(address, Expiry(), default, dns);
    Require(attempts == 3, "The publication gate accepted a negative answer or a CNAME alone.");
}
using (var unavailable = new HttpClient(new Fixture((_, _) => throw new HttpRequestException("DNS resolver unavailable"))))
    await SharingProof.AwaitPublication(origin, Expiry(), default, unavailable);
using (var expired = new HttpClient(new Fixture((_, _) => throw new Exception("Expired generation queried DNS"))))
    await Reject<TimeoutException>(SharingProof.AwaitPublication(origin, Expiry(10), default, expired));
using (var unpublished = new HttpClient(new Fixture((_, _) => new(HttpStatusCode.OK) { Content = new StringContent("""{"Status":3}""") })))
    await Reject<TimeoutException>(SharingProof.AwaitPublication(origin, Expiry(11), default, unpublished));
using (var cancelDns = new CancellationTokenSource())
using (var cancelled = new HttpClient(new Fixture((_, _) => {
    cancelDns.Cancel();
    return new(HttpStatusCode.OK) { Content = new StringContent("""{"Status":0,"Answer":[{"type":1,"data":"192.0.2.1"}]}""") };
})))
    await Reject<OperationCanceledException>(SharingProof.AwaitPublication(origin, Expiry(), cancelDns.Token, cancelled));

var staged = Json(new {
    generation = "fixture", probeUrl = origin + "/.well-known/switchboard-ingress-proof?challenge=fixture",
    expectedResponse = "proof", expiresAt = DateTimeOffset.UtcNow.AddSeconds(15).ToUnixTimeMilliseconds()
});
using (var correct = new HttpClient(new Fixture((_, _) => new(HttpStatusCode.OK) { Content = new StringContent("proof") })))
    Require(await SharingProof.Attest(staged, origin, "fixture", default, correct) == "proof", "The matching proof was rejected.");
using (var wrong = new HttpClient(new Fixture((_, _) => new(HttpStatusCode.OK) { Content = new StringContent("wrong") })))
    await Reject<IOException>(SharingProof.Attest(staged, origin, "fixture", default, wrong));
using (var redirect = new HttpClient(new Fixture((_, _) => new(HttpStatusCode.Redirect))))
    await Reject<HttpRequestException>(SharingProof.Attest(staged, origin, "fixture", default, redirect));
using (var badTls = new HttpClient(new Fixture((_, _) => throw new HttpRequestException(HttpRequestError.SecureConnectionError, "fixture error"))))
    await Reject<HttpRequestException>(SharingProof.Attest(staged, origin, "fixture", default, badTls));
using (var cancellation = new CancellationTokenSource())
using (var late = new HttpClient(new Fixture((_, _) => {
    cancellation.Cancel();
    return new(HttpStatusCode.OK) { Content = new StringContent("proof") };
})))
    await Reject<OperationCanceledException>(SharingProof.Attest(staged, origin, "fixture", cancellation.Token, late));
var online = Json(new {
    state = "online", mode = "instant", generation = "fixture",
    urls = new { web = origin + "/", api = origin + "/api", mcp = origin + "/mcp" }
});
JsonElement Discovery(string discoveryOrigin, string path) =>
    path == "/.well-known/oauth-authorization-server"
        ? Json(new { issuer = discoveryOrigin })
        : Json(new { resource = discoveryOrigin + "/mcp", authorization_servers = new[] { discoveryOrigin } });
using (var correct = new HttpClient(new Fixture((request, _) => new(HttpStatusCode.OK) {
    Content = new StringContent(Discovery(origin, request.RequestUri!.AbsolutePath).GetRawText())
}))) {
    var links = await SharingProof.VerifyDiscovery(online, origin, "instant", "fixture", default, correct);
    Require(links == new SharingLinks(origin + "/", origin + "/api", origin + "/mcp"), "Verified discovery lost a URL.");
}
using (var wrongIssuer = new HttpClient(new Fixture((request, _) => new(HttpStatusCode.OK) {
    Content = new StringContent(Discovery("https://other.example.com", request.RequestUri!.AbsolutePath).GetRawText())
})))
    await Reject<IOException>(SharingProof.VerifyDiscovery(online, origin, "instant", "fixture", default, wrongIssuer));

foreach (var activeGeneration in new[] { "previous", "candidate", "unknown" }) {
    var before = new StableAddress("before.example.test");
    var after = new StableAddress("after.example.test");
    var selected = "https://" + (activeGeneration == "candidate" ? after.Host : before.Host);
    var operations = new List<string>();
    SharingPipe cutoverPipe = null!;
    cutoverPipe = new SharingPipe((message, _) => {
        var request = Json(message);
        var payload = request.GetProperty("payload");
        var operation = payload.GetProperty("operation").GetString()!;
        operations.Add(operation);
        if (operation == "revoke")
            Require(payload.GetProperty("generation").GetString() == "candidate", "Revoke targeted the wrong generation.");
        cutoverPipe.AcceptResult(Json(new {
            requestId = request.GetProperty("requestId").GetString(), sharingBridge = bridge,
            instance = "one", state = "online", mode = "stable", generation = activeGeneration,
            urls = new { web = selected + "/", api = selected + "/api", mcp = selected + "/mcp" }
        }));
        return Task.CompletedTask;
    });
    cutoverPipe.AcceptStatus(Status(bridge, core));
    using var discovery = new HttpClient(new Fixture((request, _) => new(HttpStatusCode.OK) {
        Content = new StringContent(Discovery(selected, request.RequestUri!.AbsolutePath).GetRawText())
    }));
    var resolution = SharingRecovery.ResolveCutover(cutoverPipe, new("one", "previous", "candidate"),
        before, after, () => { }, default, discovery);
    if (activeGeneration == "unknown") await Reject<IOException>(resolution);
    else {
        var result = await resolution;
        Require(result.CandidateActive == (activeGeneration == "candidate") && result.Links.Web == selected + "/",
            "The acknowledged generation did not select the expected URL.");
    }
    Require(operations.SequenceEqual(activeGeneration == "previous" ? ["status", "revoke", "status"] : ["status"]),
        "Cutover recovery revoked before learning which generation was active.");
}
Console.WriteLine("Sharing capability, priority Stop, HTTPS proof and cutover fixtures passed.");
await ProviderChecks.Run();
await RecoveryChecks.Run();

sealed class Fixture(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> reply) : HttpMessageHandler {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
        if (request.RequestUri?.Scheme != "https" || request.Headers.Authorization != null ||
            request.Headers.Contains("Cookie") || request.Headers.CacheControl is not { NoCache: true, NoStore: true })
            throw new Exception("The proof request used unexpected transport or headers.");
        return Task.FromResult(reply(request, cancellationToken));
    }
}
