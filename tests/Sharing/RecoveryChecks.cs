using System.Text.Json;
using Switchboard;

internal static class RecoveryChecks {
    internal static async Task Run() {
        foreach (var mode in new[] { "instant", "stable" }) {
            await Verify(mode, Failure.Discovery);
            await Verify(mode, Failure.ClosureRejected);
            await Verify(mode, Failure.StaleClosure);
            await Verify(mode, Failure.InitialSuspend);
            await Verify(mode, Failure.None);
        }
        Console.WriteLine("Both modes recover only after verified discovery and report suspension only after matching acknowledgement.");
    }

    private enum Failure { None, Discovery, ClosureRejected, StaleClosure, InitialSuspend }

    private static async Task Verify(string mode, Failure failure) {
        const string generation = "generation-one";
        var bridge = new { protocol = 2, priorityStop = true };
        var operations = new List<string>();
        var attempts = 0;
        var coreState = "online";
        SharingPipe pipe = null!;
        pipe = new SharingPipe((message, _) => {
            var request = JsonSerializer.SerializeToElement(message);
            var payload = request.GetProperty("payload");
            var operation = payload.GetProperty("operation").GetString()!;
            var id = request.GetProperty("requestId").GetString();
            operations.Add(operation);
            if (operation is "suspend" or "recover" or "commit")
                Require(payload.GetProperty("generation").GetString() == generation, "Recovery targeted an unexpected generation.");
            if (operation == "suspend") {
                attempts++;
                if ((attempts == 1 && failure == Failure.InitialSuspend) || (attempts == 2 && failure == Failure.ClosureRejected)) {
                    pipe.AcceptResult(JsonSerializer.SerializeToElement(new { requestId = id, sharingBridge = bridge, error = "fixture error" }));
                    return Task.CompletedTask;
                }
                if (attempts == 2 && failure == Failure.StaleClosure) {
                    pipe.AcceptResult(JsonSerializer.SerializeToElement(new {
                        requestId = id, sharingBridge = bridge, state = "suspended", generation = "old-generation", mode
                    }));
                    return Task.CompletedTask;
                }
            }
            coreState = operation switch {
                "suspend" or "recover" => "suspended",
                "commit" => "online",
                "stop" => "off",
                _ => coreState
            };
            pipe.AcceptResult(JsonSerializer.SerializeToElement(new {
                requestId = id, sharingBridge = bridge, instance = "one", state = coreState, generation, mode
            }));
            return Task.CompletedTask;
        });
        pipe.AcceptStatus(JsonSerializer.SerializeToElement(new {
            @event = "status", ready = true, lifecycle = "open", sharingBridge = bridge,
            sharing = new { protocol = 2, priorityStop = true, instance = "one", modes = new[] { mode }, ingress = "loopback-tls", proof = "manager-https-v2" }
        }));
        var expectedLinks = new SharingLinks("https://fixture.example/", "https://fixture.example/api", "https://fixture.example/mcp");
        var outcome = await SharingRecovery.Run(pipe, mode, generation, async (_, committing) => {
            committing();
            await pipe.Request(mode, "commit", new Dictionary<string, string> { ["generation"] = generation, ["proof"] = "fixture-proof" });
            if (failure != Failure.None) throw new IOException("Fixture discovery mismatch after successful commit.");
            return expectedLinks;
        }, default);

        var expected = failure switch {
            Failure.InitialSuspend => new[] { "suspend" },
            Failure.None => new[] { "suspend", "recover", "commit" },
            _ => new[] { "suspend", "recover", "commit", "suspend" }
        };
        Require(operations.SequenceEqual(expected), $"{mode} {failure}: unexpected recovery requests.");
        Require(outcome.Links == (failure == Failure.None ? expectedLinks : null), "Unverified URLs were returned.");
        Require(outcome.SuspensionConfirmed == (failure == Failure.Discovery), "Suspension was reported without the matching acknowledgement.");
        Require(coreState == (failure == Failure.Discovery ? "suspended" : "online"), "Unexpected final ingress state.");
        await pipe.Request(mode, "stop");
        Require(operations.Last() == "stop" && coreState == "off", "Priority Stop must remain available.");
    }

    private static void Require(bool condition, string message) {
        if (!condition) throw new Exception(message);
    }
}
