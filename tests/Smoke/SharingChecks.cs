using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;
using Switchboard;

internal static class SharingChecks {
    internal static void Run(Action<Task> wait, Func<DependencyObject, IEnumerable<DependencyObject>> descendants) {
        Require(Thread.CurrentThread.GetApartmentState() == ApartmentState.STA, "The sharing fixture requires STA.");
        var dispatcher = Dispatcher.CurrentDispatcher;
        wait(dispatcher.InvokeAsync(() => RunAsync(descendants)).Task.Unwrap());
    }

    private static Hyperlink CheckMacRemoteCredit(IEnumerable<FrameworkElement> content) {
        const string prefix = "Switchboard’s Cloudflare tunnel support was inspired by Federico Viticci’s ";
        var credit = content.OfType<TextBlock>().SingleOrDefault(block =>
            block.Inlines.FirstInline is Run run && run.Text == prefix)
            ?? throw new Exception("The MacRemote attribution is missing.");
        Require(credit.IsVisible && credit.TextWrapping == TextWrapping.Wrap && credit.ActualHeight > credit.FontSize * 2,
            "The MacRemote attribution did not wrap at the minimum settings width.");
        var inlines = credit.Inlines.ToArray();
        if (inlines is not [Run { Text: prefix }, Hyperlink link, Run { Text: "." }])
            throw new Exception("The MacRemote attribution lost its inline link or closing punctuation.");
        Require(link.Inlines.ToArray() is [Run { Text: "MacRemote" }] &&
            link.NavigateUri?.AbsoluteUri == "https://www.macstories.net/stories/macremote-connect-any-agent-to-your-macs-tools-now-free-and-open-source/" &&
            KeyboardNavigation.GetIsTabStop(link), "The MacRemote hyperlink lost its label, destination, or tab stop.");
        return link;
    }

    private static async Task RunAsync(Func<DependencyObject, IEnumerable<DependencyObject>> descendants) {
        var fixture = Path.Combine(Path.GetTempPath(), "switchboard-sharing-" + Guid.NewGuid().ToString("N"));
        Settings.PrivateFolder(fixture);
        string? originId = null;
        try {
            try {
                using var missing = SharingIdentity.Load(fixture, endpointExists: true);
                throw new Exception("A pinned endpoint silently acquired a replacement identity.");
            } catch (StableEndpointRecoveryException) { }
            string fingerprint;
            using (var first = SharingIdentity.Load(fixture, endpointExists: false)) {
                CheckNamedCurve(first.Certificate);
                fingerprint = first.Fingerprint;
            }
            originId = File.ReadAllText(Path.Combine(fixture, "origin-id"));
            using var restored = SharingIdentity.Load(fixture, endpointExists: true);
            CheckNamedCurve(restored.Certificate);
            Require(restored.Fingerprint == fingerprint, "The Stable origin identity did not survive reload.");

            var app = new Application();
            app.Resources.MergedDictionaries.Add(new ResourceDictionary {
                Source = new Uri("pack://application:,,,/PresentationFramework.Fluent;component/Themes/Fluent.xaml")
            });
            var prefs = new Settings { Configured = true, DataPath = Path.Combine(fixture, "Data"), StatePath = Path.Combine(fixture, "Updater") };
            using var manager = new Manager(prefs, _ => { }, fixture);
            var window = new MainWindow(manager) { Width = 460, Height = 500 };
            manager.Changed += window.Refresh;
            window.Show();
            window.Activate();
            window.FocusPublicSharing();
            window.UpdateLayout();
            var content = descendants(window).OfType<FrameworkElement>().ToArray();
            Require(!content.Any(element => AutomationProperties.GetAutomationId(element) == "SharingHeading"),
                "Public Sharing was visible before opt-in.");
            var toggle = content.OfType<CheckBox>().Single(element => AutomationProperties.GetAutomationId(element) == "ExperimentalToggle");
            Require(toggle.IsChecked == false && toggle.IsEnabled, "A fresh profile did not default off.");
            Require(content.OfType<TextBlock>().Any(label => label.Text == "Enable experimental features to open Public Sharing."),
                "Blocked navigation did not explain opt-in.");
            await manager.PublicSharing.SetExperimental(true);
            Require(manager.PublicSharing.AutoRequiresStart, "Opt-in made saved autostart eligible without an explicit Start.");
            window.FocusPublicSharing();
            window.UpdateLayout();
            content = descendants(window).OfType<FrameworkElement>().ToArray();
            var heading = content.Single(element => AutomationProperties.GetAutomationId(element) == "SharingHeading");
            Require(AutomationProperties.GetHeadingLevel(heading) == AutomationHeadingLevel.Level2, "Public sharing lacks a semantic heading.");
            Require(AutomationProperties.GetName(heading) == "Public Sharing, experimental" &&
                content.OfType<TextBlock>().Any(label => label.Text == "Experimental"),
                "Public Sharing lost its visible or accessible Experimental label.");
            Require(Keyboard.FocusedElement == heading || System.Windows.Input.FocusManager.GetFocusedElement(window) == heading,
                "The tray destination did not move focus into Public sharing.");
            var instant = content.OfType<RadioButton>().Single(button => AutomationProperties.GetAutomationId(button) == "SharingModeinstant");
            Require(instant.IsChecked == true && instant.Focus(), "Instant Link is not the keyboard-accessible default.");
            Require(content.OfType<TextBlock>().Any(label => label.Text.Contains("Every fresh start creates a new URL")),
                "Instant Link lifetime was not disclosed.");
            Require(content.OfType<TextBlock>().Any(label => label.Text == "For live event streams, use Custom Domain Link."),
                "The Instant Link transport limit was not disclosed.");
            var credit = CheckMacRemoteCredit(content);
            Require(credit.Focus(), "The MacRemote hyperlink cannot receive keyboard focus.");
            window.Refresh();
            window.UpdateLayout();
            content = descendants(window).OfType<FrameworkElement>().ToArray();
            credit = CheckMacRemoteCredit(content);
            Require(System.Windows.Input.FocusManager.GetFocusedElement(window) == credit &&
                (!window.IsActive || Keyboard.FocusedElement == credit),
                "Refreshing Public Sharing lost focus on the MacRemote hyperlink.");
            var start = content.OfType<Button>().Single(button => AutomationProperties.GetAutomationId(button) == "SharingStart");
            Require(!start.IsEnabled && !content.Any(element => AutomationProperties.GetAutomationId(element).StartsWith("SharingCopy")),
                "An unsupported local runtime exposed Start or Copy.");
            var customOption = content.OfType<RadioButton>().Single(button => AutomationProperties.GetAutomationId(button) == "SharingModestable");
            customOption.Focus();
            customOption.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            content = descendants(window).OfType<FrameworkElement>().ToArray();
            var custom = content.OfType<RadioButton>().Single(button => AutomationProperties.GetAutomationId(button) == "SharingModestable");
            CheckMacRemoteCredit(content);
            Require(custom.IsChecked == true && Equals(custom.Content, "Custom Domain Link") &&
                new RadioButtonAutomationPeer(custom).GetName() == "Custom Domain Link",
                "The saved named mode lost its visible or accessible Custom Domain Link label.");
            Require(System.Windows.Input.FocusManager.GetFocusedElement(window) == custom &&
                (!window.IsActive || Keyboard.FocusedElement == custom),
                "Selecting a link type did not restore focus to the rebuilt radio button.");
            const string disclosure = "Use a Cloudflare account with permission to manage tunnels in that account and DNS for your domain on Cloudflare. Switchboard assigns an address on that domain. It stays reserved when you stop sharing or restart your computer and works while sharing is online. When Regenerate replaces the address, the previous address stops serving Switchboard.";
            Require(content.OfType<TextBlock>().SingleOrDefault(label => label.Text == disclosure)?.TextWrapping == TextWrapping.Wrap &&
                content.OfType<Button>().Any(button => AutomationProperties.GetAutomationId(button) == "SharingStart" &&
                    Equals(button.Content, "Set up Custom Domain Link…") && !button.IsEnabled),
                "The named mode lacks its wrapped disclosure or expected setup action.");
            manager.PublicSharing.Select("instant", clearAuto: false);
            Require(!prefs.InstantSharingAuto && !prefs.StableSharingAuto, "Public sharing autostart should default Off.");
            var label = new TextBlock { Text = "MCP endpoint" };
            const string address = "https://switchboard-fixture.example.test/mcp";
            var url = MainWindow.CreateSharingUrl(address, label);
            Require(url.IsReadOnly && url.Text == address && AutomationProperties.GetLabeledBy(url) == label,
                "The full URL is not available in a labeled read-only field.");
            Require(!MainWindow.TryCopySharingUrl(url, _ => throw new System.Runtime.InteropServices.ExternalException()) &&
                url.SelectedText == address, "Clipboard failure did not leave the full URL selected.");
            var dialog = new Window();
            var dialogContent = new StackPanel();
            MainWindow.AddDialogButtons(dialogContent, dialog, "Regenerate", (_, _) => { }, safeDefault: true);
            var actions = (WrapPanel)dialogContent.Children[0];
            var cancel = (Button)actions.Children[0];
            var proceed = (Button)actions.Children[1];
            Require(cancel.IsCancel && cancel.IsDefault && !proceed.IsDefault, "The destructive default action was not Cancel.");
            CheckEditDialog(window, descendants);
            await CheckStableSettingsTransaction(Path.Combine(fixture, "stable-settings"));
            window.FocusPublicSharing();
            var optOut = manager.PublicSharing.SetExperimental(false);
            if (window.IsActive) {
                Require(Keyboard.FocusedElement is RadioButton { Content: "Advanced" },
                    "Opt-out did not move focus out of the removed sharing section.");
                Require(manager.PublicSharing.Saving && manager.PublicSharing.ShutdownVerified &&
                    descendants(window).OfType<TextBlock>().Any(text => text.Text == "Public sharing stopped.") &&
                    descendants(window).OfType<TextBlock>().Any(text => text.Text == "Saving experimental features preference…"),
                    "Confirmed shutdown was hidden while the preference was being saved.");
            }
            await optOut;
            if (window.IsActive)
                Require(Keyboard.FocusedElement is CheckBox focused &&
                    AutomationProperties.GetAutomationId(focused) == "ExperimentalToggle",
                    "Opt-out did not restore deferred focus to the available toggle.");
            window.UpdateLayout();
            Require(!descendants(window).OfType<FrameworkElement>()
                .Any(element => AutomationProperties.GetAutomationId(element) == "SharingHeading"),
                "Opt-out left the experimental section in the focus tree.");
            await manager.PublicSharing.SetExperimental(true);
            using (var interrupted = new Manager(prefs, _ => { }, fixture)) {
                Require(!interrupted.PublicSharing.Enabled && interrupted.PublicSharing.Interrupted,
                    "An interrupted session restored stale consent.");
            }
            var preferenceFile = Path.Combine(fixture, "experimental-sharing.json");
            CheckQuitPolicy(preferenceFile, "before clean quit", sessionOpen: true);
            await Quit(manager);
            CheckQuitPolicy(preferenceFile, "after clean quit", sessionOpen: false);
            using (var relaunched = new Manager(prefs, _ => { }, fixture)) {
                Require(relaunched.PublicSharing.Enabled,
                    $"Clean relaunch lost consent: interrupted={relaunched.PublicSharing.Interrupted}, " +
                    $"savePending={relaunched.PublicSharing.SavePending}, optInFailed={relaunched.PublicSharing.OptInFailed}.");
                Require(relaunched.PublicSharing.AutoRequiresStart,
                    "Clean relaunch enabled saved autostart without a verified manual Start.");
                await Quit(relaunched);
            }
            window.Hide();
            await CheckStaleConsent(fixture, prefs, descendants);
            await CheckSaveBeforeShutdown(fixture, descendants);
            await CheckIncompleteOwner(fixture);
            await CheckDamagedPolicy(fixture);
            await CheckUnknownEvidenceAcrossRelaunch(fixture);
            await CheckReplacementReclassification(fixture);
            await CheckInvalidFallbackPids(fixture);
            await CheckUnreadableOwnershipFlags(fixture);
            await CheckLateUnreadableRecord(fixture);
            await CheckProvisionalInspectionFailure(fixture);
            CheckPendingImageOwnership(fixture);
            await CheckStoppedProviderOwnership(fixture);
            await CheckSharingContinuations(fixture);
            await CheckRotationCommitLoss(fixture);
            await CheckCredentialWriteOrdering(fixture);
            Console.WriteLine("PASS: pending image ownership, stale continuations, lost commit acknowledgement, and credential retry ordering.");
            await CheckUnassignedConnector(fixture);
            CheckProfileWriter();
            CheckListenerSnapshotChanges();
            CheckDistinctLoopbackListeners();

            if (CloudflareHelper.Supported) {
                using var badDownload = new HttpClient(new InvalidBinary());
                await CheckInstaller(fixture, badDownload);
            }
            Console.WriteLine("PASS: fixed Stable identity, Public sharing keyboard focus, lifetime and capability disclosure.");
        } finally {
            if (originId != null) new GithubTokenStore("Switchboard/CloudflareOrigin/" + originId).Remove();
            Directory.Delete(fixture, true);
        }
    }

    private static async Task CheckStableSettingsTransaction(string profile) {
        var prefs = new Settings {
            Configured = true, SharingMode = "stable",
            DataPath = Path.Combine(profile, "Data"), StatePath = Path.Combine(profile, "Updater")
        };
        using var manager = new Manager(prefs, _ => { }, profile);
        var sharing = manager.PublicSharing;
        await sharing.SetExperimental(true);
        Require(sharing.Enabled, "The settings fixture could not enable experimental sharing.");
        var root = Path.Combine(manager.Settings.StatePath, "public-sharing");
        Directory.CreateDirectory(root);
        var file = Path.Combine(root, "stable.json");
        var account = new string('a', 32);
        var zone = new string('b', 32);
        var record = new string('c', 32);
        var original = new StableReservation(account, zone, "example.test", "switchboard-" + Guid.NewGuid().ToString("N"),
            "https://127.0.0.1:12345", Guid.NewGuid().ToString("D"),
            new("switchboard-0123456789abcdef.example.test", record));
        File.WriteAllText(file, JsonSerializer.Serialize(original));
        using var provider = new StableSettingsProvider(original);
        using var client = new HttpClient(provider) { BaseAddress = new Uri("https://fixture.invalid/client/v4/") };
        StableReservation? rotated = null;
        StableReservation? replacement = null;
        try {
            try {
                await sharing.UpdateStableSettings(original, account, zone, "refused-token", original.Domain, default, client);
                throw new Exception("Cloudflare settings accepted a token without DNS write access.");
            } catch (IOException) { }
            Require(sharing.Reservation == original && provider.Probe == null,
                "A failed DNS write selected a new credential or changed the reserved link.");
            Require(sharing.PendingStableSettingsChange, "The failed edit did not leave a recovery record.");
            sharing.AbandonStableSettings();
            var abandoned = sharing.AbandonedStableChanges().Single();
            Require(!sharing.PendingStableSettingsChange && sharing.Reservation == original,
                "Abandoning the edit left Regenerate blocked or changed the selected reservation.");
            try {
                await sharing.CleanAbandonedStableChange(abandoned.Version, " ", client);
                throw new Exception("Abandoned cleanup accepted an invalid token.");
            } catch (IOException) { }
            Require(sharing.AbandonedStableChanges().Single() == abandoned && !sharing.PendingStableSettingsChange,
                "Failed cleanup lost the recovery record or blocked Regenerate again.");
            provider.AllowWrite = true;
            await sharing.UpdateStableSettings(original, account, zone, "accepted-token", original.Domain, default, client);
            var committed = rotated = sharing.Reservation ?? throw new Exception("The saved reservation disappeared after rotation.");
            Require(committed.ManagementVersion != null && (committed with { ManagementVersion = null }) == original &&
                PublicSharing.ReadManagementCredential(committed) == "accepted-token" && provider.Probe == null,
                "Rotation changed the reservation or left the provider probe behind.");
            await sharing.CleanAbandonedStableChange(abandoned.Version, "accepted-token", client);
            Require(!sharing.AbandonedStableChanges().Any() && sharing.Reservation == committed &&
                PublicSharing.ReadManagementCredential(committed) == "accepted-token",
                "Cleaning abandoned provider resources disturbed the selected credential.");
            var newZone = new string('d', 32);
            try {
                await sharing.UpdateStableSettings(committed, account, newZone, "accepted-token", "new.example.test", default, client);
                throw new Exception("Replacement was allowed before a confirmed Stop.");
            } catch (IOException) { }
            Require(await sharing.StopForStableReplacement(committed), "The stopped fixture could not confirm Stop.");
            var stopped = sharing.Reservation ?? throw new Exception("Stop removed the saved reservation.");
            Require(stopped == committed with { ExplicitStart = true }, "Stop did not persist the Start requirement.");
            File.WriteAllText(Path.Combine(root, "origin-ca.pem"), "fixture");
            provider.NewZone = newZone;
            provider.RefuseConfiguration = true;
            try {
                await sharing.UpdateStableSettings(stopped, account, newZone, "accepted-token", "new.example.test", default, client);
                throw new Exception("A replacement with failed provisioning was published.");
            } catch (IOException) { }
            Require(sharing.Reservation == stopped && provider.TunnelCreates == 1,
                "A provisioning failure lost the previous reservation or duplicated the candidate.");
            provider.RefuseConfiguration = false;
            await sharing.UpdateStableSettings(stopped, account, newZone, "accepted-token", "new.example.test", default, client);
            replacement = sharing.Reservation ?? throw new Exception("The replacement reservation was not published.");
            Require(replacement.Zone == newZone && replacement.Domain == "new.example.test" &&
                replacement.Tunnel == provider.NewTunnel && replacement.Current.Host.EndsWith(".new.example.test", StringComparison.Ordinal) &&
                replacement.PriorOwner == stopped && replacement.ExplicitStart && !sharing.InUse && provider.TunnelCreates == 1 &&
                PublicSharing.ReadManagementCredential(replacement) == "accepted-token",
                "The stopped zone move lost the previous owner, usable credentials, or the Start requirement.");
        } finally {
            foreach (var saved in new[] { rotated, replacement }.OfType<StableReservation>()) {
                if (saved.ManagementVersion is Guid version)
                    new GithubTokenStore($"Switchboard/CloudflareManagement/{saved.Name}/{saved.Account}/{saved.Zone}/{version:N}").Remove();
                if (saved.ConnectorVersion is Guid connectorVersion)
                    new GithubTokenStore($"Switchboard/CloudflareConnectorVersion/{saved.Tunnel}/{connectorVersion:N}").Remove();
            }
            File.Delete(file);
            File.Delete(Path.Combine(root, "stable-settings.json"));
            File.Delete(Path.Combine(root, "origin-ca.pem"));
            await Quit(manager);
        }
    }

    private sealed class StableSettingsProvider(StableReservation expected) : HttpMessageHandler {
        public bool AllowWrite { get; set; }
        public JsonElement? Probe { get; private set; }
        public string? NewZone { get; set; }
        public string NewTunnel { get; } = Guid.NewGuid().ToString("D");
        public bool RefuseConfiguration { get; set; }
        public int TunnelCreates { get; private set; }
        private string? newName;
        private JsonElement newConfiguration;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
            var path = request.RequestUri!.AbsolutePath;
            var method = request.Method;
            var token = request.Headers.Authorization?.Parameter;
            Require(token == (AllowWrite ? "accepted-token" : "refused-token"), "The provider received the wrong draft token.");
            if (NewZone != null) return await Replace(request, path, cancellationToken);
            object result;
            if (path.EndsWith("/zones/" + expected.Zone, StringComparison.Ordinal)) {
                result = new { name = expected.Domain, account = new { id = expected.Account } };
            } else if (path.EndsWith("/token", StringComparison.Ordinal)) {
                result = "connector-fixture-token";
            } else if (path.EndsWith("/cfd_tunnel/" + expected.Tunnel, StringComparison.Ordinal)) {
                result = new { id = expected.Tunnel, name = expected.Name, account_tag = expected.Account,
                    config_src = "cloudflare", deleted_at = (string?)null };
            } else if (method == HttpMethod.Get && request.RequestUri.Query == "?name=" + expected.Current.Host) {
                result = new[] { new { id = expected.Current.Record, name = expected.Current.Host, type = "CNAME",
                    content = expected.Tunnel + ".cfargotunnel.com", comment = expected.Name, proxied = true } };
            } else if (method == HttpMethod.Get && path.EndsWith("/dns_records", StringComparison.Ordinal)) {
                result = Probe is JsonElement probe ? new[] { probe } : Array.Empty<JsonElement>();
            } else if (method == HttpMethod.Post && path.EndsWith("/dns_records", StringComparison.Ordinal)) {
                if (!AllowWrite) return new(HttpStatusCode.Forbidden);
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var fields = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(body.RootElement)!;
                fields.Add("id", JsonSerializer.SerializeToElement(new string('e', 32)));
                Probe = JsonSerializer.SerializeToElement(fields);
                result = Probe.Value;
            } else if (method == HttpMethod.Delete && path.EndsWith("/dns_records/" + new string('e', 32), StringComparison.Ordinal)) {
                Require(Probe != null, "Cloudflare received a delete for an unknown probe.");
                Probe = null;
                result = new { id = new string('e', 32) };
            } else {
                throw new InvalidOperationException("Unexpected settings provider operation: " + method + " " + path);
            }
            return Ok(result);
        }

        private async Task<HttpResponseMessage> Replace(HttpRequestMessage request, string path, CancellationToken cancellation) {
            var method = request.Method;
            if (path.EndsWith("/zones/" + NewZone, StringComparison.Ordinal))
                return Ok(new { name = "new.example.test", account = new { id = expected.Account } });
            if (path.EndsWith("/cfd_tunnel", StringComparison.Ordinal)) {
                if (method == HttpMethod.Get) return Ok(Array.Empty<object>());
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellation));
                newName = body.RootElement.GetProperty("name").GetString();
                TunnelCreates++;
                return Ok(new { id = NewTunnel });
            }
            if (path.EndsWith("/cfd_tunnel/" + NewTunnel, StringComparison.Ordinal))
                return Ok(new { id = NewTunnel, name = newName, account_tag = expected.Account,
                    config_src = "cloudflare", deleted_at = (string?)null });
            if (path.EndsWith("/configurations", StringComparison.Ordinal)) {
                if (method == HttpMethod.Put) {
                    if (RefuseConfiguration) return new(HttpStatusCode.Forbidden);
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellation));
                    newConfiguration = body.RootElement.Clone();
                }
                return Ok(newConfiguration);
            }
            if (path.EndsWith("/token", StringComparison.Ordinal)) return Ok("replacement-connector-token");
            if (path.EndsWith("/zones/" + NewZone + "/dns_records", StringComparison.Ordinal)) {
                if (method == HttpMethod.Get) return Ok(Array.Empty<object>());
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellation));
                var fields = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(body.RootElement)!;
                fields.Add("id", JsonSerializer.SerializeToElement(new string('f', 32)));
                return Ok(fields);
            }
            throw new InvalidOperationException("Unexpected replacement provider operation: " + method + " " + path);
        }

        private static HttpResponseMessage Ok(object result) => new(HttpStatusCode.OK) {
            Content = new StringContent(JsonSerializer.Serialize(new { success = true, result }))
        };
    }

    private static void CheckEditDialog(MainWindow window, Func<DependencyObject, IEnumerable<DependencyObject>> descendants) {
        var reservation = new StableReservation(new string('a', 32), new string('b', 32), "example.test",
            "switchboard-" + Guid.NewGuid().ToString("N"), "https://127.0.0.1:12345", Guid.NewGuid().ToString("D"),
            new("switchboard-0123456789abcdef.example.test", new string('c', 32)));
        Exception? failure = null;
        window.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() => {
            var dialog = window.OwnedWindows.Cast<Window>().Single(item => item.Title == "Edit Cloudflare Settings");
            try {
                var controls = descendants(dialog).OfType<FrameworkElement>().ToArray();
                var account = controls.OfType<TextBox>().Single(item => AutomationProperties.GetAutomationId(item) == "SharingEditAccount");
                var zone = controls.OfType<TextBox>().Single(item => AutomationProperties.GetAutomationId(item) == "SharingEditZone");
                var token = controls.OfType<PasswordBox>().Single(item => AutomationProperties.GetAutomationId(item) == "SharingEditToken");
                Require(account.Text == reservation.Account && zone.Text == reservation.Zone && token.Password.Length == 0,
                    "Edit did not prefill the saved IDs with an empty password box.");
                Require(new PasswordBoxAutomationPeer(token).IsPassword() && AutomationProperties.GetLabeledBy(token) is Label,
                    "The management token field is not an accessible password control.");
                Require(Keyboard.FocusedElement == account || System.Windows.Input.FocusManager.GetFocusedElement(dialog) == account,
                    "The edit dialog did not focus Account ID.");
                var save = controls.OfType<Button>().Single(item => Equals(item.Content, "Save Changes"));
                Require(save.IsDefault, "Enter did not default to Save Changes for the same owner.");
                zone.Text = new string('d', 32);
                Require(Equals(save.Content, "Verify domain"), "Editing the zone did not require domain verification.");
                Require(controls.OfType<Button>().Single(item => Equals(item.Content, "Cancel")).IsCancel,
                    "Escape is not bound to Cancel.");
            } catch (Exception error) { failure = error; }
            finally { dialog.Close(); }
        }));
        window.EditStableSharing(reservation);
        if (failure != null) throw failure;
    }

    private static async Task CheckSharingContinuations(string fixture) {
        var folder = Path.Combine(fixture, "sharing-continuations");
        var prefs = new Settings { StatePath = Path.Combine(folder, "State"), DataPath = Path.Combine(folder, "Data") };
        using var manager = new Manager(prefs, _ => { }, folder);
        var sharing = manager.PublicSharing;
        await sharing.SetExperimental(true);
        var bridge = new { protocol = 2, priorityStop = true };
        manager.Sharing.AcceptStatus(JsonSerializer.SerializeToElement(new {
            @event = "status", ready = true, lifecycle = "open", sharingBridge = bridge,
            sharing = new { protocol = 2, priorityStop = true, instance = "one", modes = new[] { "stable" }, ingress = "loopback-tls", proof = "manager-https-v2" }
        }));
        var original = sharing.BeginOperation();
        var cancellation = original.Token;
        var core = manager.Sharing.Instance;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var launches = 0;
        var stages = 0;
        var generation = "original";
        async Task Resume(bool start) {
            await release.Task;
            try { sharing.RequireOperation(original, core, cancellation); }
            catch (OperationCanceledException) { return; }
            if (start) {
                launches++;
                stages++;
            }
            generation = "late";
        }
        var startResume = Resume(start: true);
        var rotationResume = Resume(start: false);
        Require(await sharing.Stop(), "Stop did not confirm before the dispatcher continuations resumed.");
        var successor = sharing.BeginOperation();
        generation = "successor";
        release.SetResult();
        await Task.WhenAll(startResume, rotationResume);
        sharing.RequireOperation(successor, core, successor.Token);
        Require(launches == 0 && stages == 0 && generation == "successor", "A stopped continuation changed successor state.");
        await Quit(manager);
    }

    private static async Task CheckRotationCommitLoss(string fixture) {
        var folder = Path.Combine(fixture, "rotation-commit-loss");
        var prefs = new Settings { StatePath = Path.Combine(folder, "State"), DataPath = Path.Combine(folder, "Data") };
        var reservation = Path.Combine(prefs.StatePath, "public-sharing", "stable.json");
        Directory.CreateDirectory(Path.GetDirectoryName(reservation)!);
        using var manager = new Manager(prefs, _ => { }, folder);
        var sharing = manager.PublicSharing;
        using var rotation = new CancellationTokenSource();
        sharing.BeginProviderOperation(rotation);
        var bridge = new { protocol = 2, priorityStop = true };
        var operations = new List<string>();
        var state = "online";
        SharingPipe pipe = null!;
        pipe = new SharingPipe((message, _) => {
            var request = JsonSerializer.SerializeToElement(message);
            var operation = request.GetProperty("payload").GetProperty("operation").GetString()!;
            operations.Add(operation);
            if (operation == "commit") {
                state = "replacement";
                return Task.CompletedTask; // Core accepts commit while the acknowledgement is held.
            }
            Require(operation == "stop" && state == "replacement", "The interrupted rotation did not retire the replacement.");
            state = "off";
            pipe.AcceptResult(JsonSerializer.SerializeToElement(new {
                requestId = request.GetProperty("requestId").GetString(), sharingBridge = bridge, instance = "one", state
            }));
            return Task.CompletedTask;
        });
        pipe.AcceptStatus(JsonSerializer.SerializeToElement(new {
            @event = "status", ready = true, lifecycle = "open", sharingBridge = bridge,
            sharing = new { protocol = 2, priorityStop = true, instance = "one", modes = new[] { "stable" }, ingress = "loopback-tls", proof = "manager-https-v2" }
        }));
        sharing.MarkRotationCommit(rotation);
        var pending = pipe.Request("stable", "commit", cancellation: rotation.Token);
        File.WriteAllText(reservation, "unreadable reservation");
        Require(sharing.Reservation == null && !pending.IsCompleted && sharing.InterruptProviderOperation(rotation),
            "Loss after commit required readable reservation metadata.");
        var stopped = await pipe.Request("stable", "stop");
        try {
            await pending;
            throw new Exception("The interrupted commit remained active.");
        } catch (OperationCanceledException) { }
        Require(operations.SequenceEqual(new[] { "commit", "stop" }) && stopped.GetProperty("state").GetString() == "off",
            "The simulated core did not confirm global Stop.");
        sharing.FinishProviderOperation(rotation);
    }

    private static async Task CheckCredentialWriteOrdering(string fixture) {
        var folder = Path.Combine(fixture, "credential-order");
        var prefs = new Settings { StatePath = Path.Combine(folder, "State"), DataPath = Path.Combine(folder, "Data") };
        using var manager = new Manager(prefs, _ => { }, folder);
        var sharing = manager.PublicSharing;
        await sharing.SetExperimental(true);
        var first = sharing.BeginOperation();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var vault = new GithubTokenStore("Switchboard/CloudflareConnector/fixture-" + Guid.NewGuid().ToString("N"));
        var oldWrite = sharing.RunStorage(() => {
            started.SetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Fixture write was not released.");
            vault.SaveCredential("original-fixture-token");
            return Task.FromResult(true);
        }, first.Token);
        Task? retryWrite = null;
        try {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Require(await sharing.Stop() && !oldWrite.IsCompleted, "Stop waited for the credential writer.");
            var retry = sharing.BeginOperation();
            retryWrite = sharing.RunStorage(() => {
                vault.SaveCredential("retry-fixture-token");
                return Task.FromResult(true);
            }, retry.Token);
            Require(await Task.WhenAny(retryWrite, Task.Delay(150)) != retryWrite,
                "The retry wrote while the original still held the vault worker.");
            release.Set();
            await Task.WhenAll(oldWrite, retryWrite);
            var stored = await sharing.RunStorage(() => Task.FromResult(vault.Read()), retry.Token);
            Require(stored == "retry-fixture-token", "A late credential write overwrote the retry.");
            await Quit(manager);
        } finally {
            release.Set();
            try { await Task.WhenAll(oldWrite, retryWrite ?? Task.CompletedTask); }
            finally { vault.Remove(); }
        }
    }

    private static async Task CheckStoppedProviderOwnership(string fixture) {
        var folder = Path.Combine(fixture, "stopped-provider");
        var prefs = new Settings { DataPath = Path.Combine(folder, "Data"), StatePath = Path.Combine(folder, "State") };
        using var manager = new Manager(prefs, _ => { }, folder);
        var sharing = manager.PublicSharing;
        await sharing.SetExperimental(true);
        using var original = new CancellationTokenSource();
        using var successor = new CancellationTokenSource();
        var heldRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sharing.BeginProviderOperation(original);
        async Task ReleaseAfterRead() {
            try { await heldRead.Task; }
            finally { sharing.FinishProviderOperation(original); }
        }
        var stalled = ReleaseAfterRead();
        try {
            Require(sharing.InUse && await sharing.Stop() && original.IsCancellationRequested && !sharing.InUse && !stalled.IsCompleted,
                "Confirmed Stop kept a stalled provider operation in control.");
            sharing.Select("stable", clearAuto: false);
            Require(sharing.Mode == "stable", "Confirmed Stop left mode selection unavailable.");
            sharing.BeginProviderOperation(successor);
            heldRead.SetResult();
            await stalled;
            Require(sharing.InUse && !successor.IsCancellationRequested, "A late provider completion released its successor.");
        } finally {
            heldRead.TrySetResult();
            await stalled;
            sharing.FinishProviderOperation(successor);
        }
        await Quit(manager);
    }

    private static void CheckPendingImageOwnership(string fixture) {
        const string pending = "connector-fixture.pending";
        const string published = "connector-fixture.exe";
        var path = Path.Combine(fixture, pending);
        using var directory = WindowsRetentionTree.Pin(fixture);
        File.WriteAllText(path, "existing");
        try {
            using var unexpected = directory.CopyPendingImage(pending, new MemoryStream([1]), default);
            throw new Exception("Image copy opened a pre-existing destination.");
        } catch (IOException) { }
        Require(File.ReadAllText(path) == "existing", "A pre-existing destination was modified.");
        File.Delete(path);
        using (var cancellation = new CancellationTokenSource()) {
            cancellation.Cancel();
            try {
                using var unexpected = directory.CopyPendingImage(pending, new MemoryStream([1]), cancellation.Token);
                throw new Exception("The cancelled image copy succeeded.");
            } catch (OperationCanceledException) { }
            Require(!File.Exists(path), "The cancelled copy left its owned destination behind.");
        }
        using (var image = directory.CopyPendingImage(pending, new MemoryStream([1, 2, 3]), default)) {
            try {
                File.Move(path, path + ".replacement");
                throw new Exception("The pending image could be replaced during publication.");
            } catch (IOException) { }
            image.Publish(directory, published);
        }
        Require(!File.Exists(path) && File.ReadAllBytes(Path.Combine(fixture, published)).SequenceEqual(new byte[] { 1, 2, 3 }),
            "Publication failed to move the exclusively created image.");
    }

    private static void CheckNamedCurve(string pem) {
        using var certificate = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(pem);
        var parameters = new System.Formats.Asn1.AsnReader(certificate.PublicKey.EncodedParameters.RawData,
            System.Formats.Asn1.AsnEncodingRules.DER);
        Require(certificate.PublicKey.Oid.Value == "1.2.840.10045.2.1" &&
            parameters.ReadObjectIdentifier() == "1.2.840.10045.3.1.7" && !parameters.HasData,
            "The origin certificate did not encode the P-256 curve as a named OID.");
    }

    private static void CheckQuitPolicy(string file, string stage, bool sessionOpen) {
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
        var state = document.RootElement;
        var enabled = state.GetProperty("Enabled").GetBoolean();
        var open = state.GetProperty("SessionOpen").GetBoolean();
        var eligible = state.GetProperty("AutoEligible").GetBoolean();
        var pending = state.GetProperty("ShutdownPending").GetBoolean();
        Console.WriteLine($"Sharing policy {stage}: enabled={enabled}, sessionOpen={open}, autoEligible={eligible}, pending={pending}");
        Require(enabled && open == sessionOpen && !eligible && !pending, $"Unexpected policy {stage}.");
    }

    private static async Task Quit(Manager manager) =>
        Require(await manager.Shutdown(), "The manager could not complete its clean quit.");

    private static void CheckProfileWriter() {
        var name = App.ProfileWriterName("fixture-" + Guid.NewGuid().ToString("N"));
        Require(name.StartsWith(@"Global\"), "The profile writer guard is session-local.");
        using var first = new Mutex(true, name, out var acquired);
        using var second = new Mutex(true, name, out var duplicate);
        Require(acquired && !duplicate, "Two managers could claim the same profile writer guard.");
    }

    private static void CheckListenerSnapshotChanges() {
        var command = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        using var job = new Job();
        using var first = LaunchCommand(command);
        using var second = LaunchCommand(command);
        job.Attach(first);
        job.Attach(second);

        foreach (int[] changed in new[] { new[] { second.Id }, new[] { first.Id, second.Id }, Array.Empty<int>() }) {
            int snapshots = 0;
            var identity = WindowsTcpListeners.VerifiedOwner(
                () => ++snapshots == 1 ? [first.Id] : changed, job, Environment.ProcessId);
            Require(snapshots == 2 && identity == null, "A removed, reassigned, or ambiguous listener supplied a verified identity.");
        }
        var stable = WindowsTcpListeners.VerifiedOwner(() => [first.Id], job, Environment.ProcessId);
        Require(stable == SharingProcess.Capture(first), "A stable listener did not produce the expected identity.");
        job.Dispose();
        first.WaitForExit();
        second.WaitForExit();
    }

    private static void CheckDistinctLoopbackListeners() {
        var resolved = Dns.GetHostAddresses("localhost");
        var address = resolved.First(ip => ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
        var distinct = new[] { IPAddress.Parse("127.0.0.2"), IPAddress.Parse("127.0.0.3") }
            .First(ip => !resolved.Contains(ip));
        var unrelated = new System.Net.Sockets.TcpListener(distinct, 0);
        unrelated.Start();
        try {
            var port = ((IPEndPoint)unrelated.LocalEndpoint).Port;
            Require(WindowsTcpListeners.Owners(distinct.ToString(), port).Contains(Environment.ProcessId),
                "The unrelated listener was not visible at the distinct loopback address.");
            Require(!WindowsTcpListeners.Owners("localhost", port).Any(),
                "The localhost lookup accepted a listener on an address it did not resolve.");
            var intended = new System.Net.Sockets.TcpListener(address, port);
            intended.Start();
            try {
                Require(WindowsTcpListeners.Owners("localhost", port).SequenceEqual([Environment.ProcessId]),
                    "The intended localhost endpoint was not recognized with both listeners active.");
            } finally { intended.Stop(); }
        } finally { unrelated.Stop(); }
    }

    private static async Task CheckStaleConsent(string fixture, Settings prefs,
        Func<DependencyObject, IEnumerable<DependencyObject>> descendants) {
        var policyFolder = Path.Combine(fixture, "stale-consent");
        using var prior = new Manager(prefs, _ => { }, policyFolder);
        await prior.PublicSharing.SetExperimental(true);
        var file = Path.Combine(policyFolder, "experimental-sharing.json");
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read)) {
            await prior.PublicSharing.SetExperimental(false);
            Require(!prior.PublicSharing.Enabled && prior.PublicSharing.SavePending && prior.PublicSharing.ShutdownVerified,
                "A failed off write kept the gate open or prevented independent retirement.");
            using var interrupted = new Manager(prefs, _ => { }, policyFolder);
            Require(interrupted.PublicSharing.Interrupted && !interrupted.PublicSharing.Enabled,
                "A stale enabled record restored consent after a failed off write.");
        }
        var window = new MainWindow(prior);
        prior.Changed += window.Refresh;
        window.Show();
        window.Activate();
        try {
            window.FocusPublicSharing();
            window.UpdateLayout();
            var retry = descendants(window).OfType<Button>().Single(button =>
                AutomationProperties.GetAutomationId(button) == "ExperimentalSave");
            retry.Focus();
            retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (window.IsActive)
                Require(Keyboard.FocusedElement is RadioButton { Content: "Advanced" },
                    "Retry saving did not keep focus in Advanced while saving.");
            await window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            Require(!prior.PublicSharing.SavePending, "Saving did not converge after the file became writable.");
            if (window.IsActive)
                Require(Keyboard.FocusedElement is CheckBox toggle &&
                    AutomationProperties.GetAutomationId(toggle) == "ExperimentalToggle",
                    "Retry saving did not restore deferred focus to the toggle.");
        } finally {
            prior.Changed -= window.Refresh;
            window.Hide();
        }
    }

    private static async Task CheckSaveBeforeShutdown(string fixture,
        Func<DependencyObject, IEnumerable<DependencyObject>> descendants) {
        var folder = Path.Combine(fixture, "save-first");
        var prefs = new Settings {
            Configured = true, StableSharingAuto = true,
            DataPath = Path.Combine(folder, "Data"), StatePath = Path.Combine(folder, "Updater")
        };
        Directory.CreateDirectory(prefs.DataPath);
        var serverLock = Path.Combine(prefs.DataPath, ".server-lock");
        using var original = LaunchCommand(Path.Combine(Environment.SystemDirectory, "cmd.exe"));
        try {
            Directory.CreateDirectory(prefs.StatePath);
            var childFile = Path.Combine(prefs.StatePath, "child.json");
            File.WriteAllText(childFile, System.Text.Json.JsonSerializer.Serialize(new { pid = original.Id }));
            File.WriteAllText(serverLock, """{"pid":2147483648}""");
            using (var unreadable = new Manager(prefs, _ => { }, folder)) {
                await unreadable.PublicSharing.RetrySaving();
                await unreadable.PublicSharing.RetryShutdown();
                Require(unreadable.PublicSharing.ShutdownPending,
                    "An out-of-range PID did not preserve recovery after local manager startup.");
                var saved = new ExperimentalSharingPolicy(folder, legacy: false).State;
                Require(saved.LegacyRecordsPending == 1 && saved.LegacyProcesses?.Single().Pid == original.Id,
                    "The damaged server lock did not remain independently pending beside the observed child.");
                Require(PublicSharing.ClassifyLegacyCandidate(saved.LegacyProcesses!.Single(),
                    () => throw new ArgumentException("The replacement PID has expired.")) == null,
                    "A failed replacement lookup was treated as evidence that the original exited.");
            }

            using var manager = new Manager(prefs, _ => { }, folder);
            var sharing = manager.PublicSharing;
            await sharing.RetrySaving();
            File.Delete(serverLock);
            await sharing.RetryShutdown();
            Require(sharing.ShutdownPending, "A removed record erased unresolved ownership evidence.");
            File.WriteAllText(serverLock, """{"pid":2147483647}""");
            await sharing.RetryShutdown();
            Require(sharing.ShutdownPending && !sharing.ShutdownVerified,
                "The dead PID in the first record concealed a live core in the second record.");
            manager.Sharing.AcceptStatus(System.Text.Json.JsonSerializer.SerializeToElement(new {
                @event = "status", ready = true, lifecycle = "open", sharingBridge = new { protocol = 2, priorityStop = true },
                sharing = new { protocol = 2, priorityStop = true, instance = "replacement", modes = new[] { "stable" },
                    ingress = "loopback-tls", proof = "manager-https-v2" }
            }));
            File.Delete(serverLock);
            File.Delete(childFile);
            await sharing.RetryShutdown();
            Require(sharing.PreferenceSaved && sharing.ShutdownPending && !sharing.ShutdownVerified,
                "The fixture did not save off before obtaining shutdown proof.");

            var window = new MainWindow(manager);
            var feedback = new List<string[]>();
            void Observe() {
                window.Refresh();
                if (sharing.ShutdownVerified)
                    feedback.Add(descendants(window).OfType<TextBlock>().Select(text => text.Text).ToArray());
            }
            manager.Changed += Observe;
            window.Show();
            try {
                window.FocusPublicSharing();
                window.UpdateLayout();
                original.Kill();
                await original.WaitForExitAsync();
                var file = Path.Combine(folder, "experimental-sharing.json");
                using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read)) {
                    var shutdown = sharing.RetryShutdown();
                    const string stopped = "Public sharing stopped.";
                    const string saving = "Saving experimental features preference…";
                    const string failed = "Switchboard couldn’t save your preference. Experimental features are off.";
                    Require(feedback.Count > 0 && feedback[0].Contains(stopped) && feedback[0].Contains(saving) &&
                        feedback.All(row => !row.Contains(failed)),
                        "Save-first recovery published failure before the follow-up write ran.");
                    await shutdown;
                    Require(feedback.Last().Contains(stopped) && feedback.Last().Contains(failed),
                        "A failed follow-up write did not retain the shutdown proof and expose saving failure.");
                }
                await sharing.RetrySaving();
                Require(sharing.ShutdownVerified && !sharing.SavePending && sharing.CanOptIn,
                    "Retry saving did not converge independently after shutdown.");
            } finally {
                manager.Changed -= Observe;
                window.Hide();
            }
        } finally {
            if (!original.HasExited) original.Kill();
            await original.WaitForExitAsync();
        }
    }

    private static async Task CheckIncompleteOwner(string fixture) {
        var folder = Path.Combine(fixture, "incomplete-core");
        var prefs = new Settings { DataPath = Path.Combine(folder, "Data"), StatePath = Path.Combine(folder, "Updater") };
        Settings.PrivateFolder(folder);
        File.WriteAllText(Path.Combine(folder, "experimental-sharing.json"), System.Text.Json.JsonSerializer.Serialize(new {
            Enabled = true, SessionOpen = true, AutoEligible = true, ShutdownPending = false,
            Core = "old", Process = new { Pid = Environment.ProcessId }
        }));
        using var manager = new Manager(prefs, _ => { }, folder);
        await manager.PublicSharing.RetrySaving();
        await manager.PublicSharing.RetryShutdown();
        Require(!manager.PublicSharing.Enabled && manager.PublicSharing.ShutdownPending &&
            !manager.PublicSharing.ShutdownVerified, "A missing creation time was treated as process exit.");
    }

    private static async Task CheckDamagedPolicy(string fixture) {
        var folder = Path.Combine(fixture, "damaged-policy");
        Settings.PrivateFolder(folder);
        var prefs = new Settings { DataPath = Path.Combine(folder, "Data"), StatePath = Path.Combine(folder, "Updater") };
        using var current = System.Diagnostics.Process.GetCurrentProcess();
        var original = SharingProcess.Capture(current);
        File.WriteAllText(Path.Combine(folder, "experimental-sharing.json"), System.Text.Json.JsonSerializer.Serialize(new {
            Enabled = true, SessionOpen = true, AutoEligible = true, ShutdownPending = false,
            Core = "original", Process = original, ConnectorProcess = "invalid",
            LegacyProcesses = new object[] { original, "invalid" }
        }));
        var state = new ExperimentalSharingPolicy(folder, legacy: false).State;
        Require(state.Process == original && state.Core == "original" &&
            state.LegacyProcesses?.Single() == original && state.ConnectorEvidenceUnresolved,
            "An independently valid owner was lost beside malformed optional data.");
        using var manager = new Manager(prefs, _ => { }, folder);
        await manager.PublicSharing.RetrySaving();
        await manager.PublicSharing.RetryShutdown();
        Require(manager.PublicSharing.ShutdownPending && !manager.PublicSharing.ShutdownVerified,
            "Missing legacy records were treated as proof for unresolved ownership.");
    }

    private static async Task CheckUnknownEvidenceAcrossRelaunch(string fixture) {
        using var former = LaunchCommand(Path.Combine(Environment.SystemDirectory, "cmd.exe"));
        var known = SharingProcess.Capture(former);
        former.Kill();
        await former.WaitForExitAsync();

        foreach (var invalidOriginal in new[] { true, false }) {
            var folder = Path.Combine(fixture, invalidOriginal ? "unreadable-original" : "invalid-record-bits");
            Settings.PrivateFolder(folder);
            var prefs = new Settings { DataPath = Path.Combine(folder, "Data"), StatePath = Path.Combine(folder, "Updater") };
            var file = Path.Combine(folder, "experimental-sharing.json");
            var state = new Dictionary<string, object?> {
                ["Enabled"] = false, ["SessionOpen"] = true, ["AutoEligible"] = false, ["ShutdownPending"] = true,
                ["LegacyProcesses"] = new[] { known }
            };
            if (invalidOriginal) {
                state["Core"] = "unreadable-original";
                state["Process"] = new { Pid = "invalid", Created = known.Created };
            } else {
                state["LegacyRecordsPending"] = "invalid";
            }
            File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(state));
            for (int launch = 0; launch < 2; launch++) {
                using var manager = new Manager(prefs, _ => { }, folder);
                await manager.PublicSharing.RetrySaving();
                await manager.PublicSharing.RetryShutdown();
                var saved = new ExperimentalSharingPolicy(folder, legacy: false).State;
                Require(saved.LegacyProcesses?.Single() == known && saved.ShutdownPending &&
                    (invalidOriginal ? saved.OriginalIdentityInvalid : saved.LegacyRecordsPending == 3) &&
                    !manager.PublicSharing.ShutdownVerified,
                    "An exited legacy owner erased independent unreadable evidence across save or relaunch.");
            }
        }
    }

    private static async Task CheckReplacementReclassification(string fixture) {
        var folder = Path.Combine(fixture, "replacement-reclassification");
        var prefs = new Settings { DataPath = Path.Combine(folder, "Data"), StatePath = Path.Combine(folder, "Updater") };
        var policy = new ExperimentalSharingPolicy(folder, legacy: false);
        policy.Write(new SharingConsent(false, true, false, true, null, null, null, LegacyOwnerUnresolved: true));
        using var running = LaunchCommand(Path.Combine(Environment.SystemDirectory, "cmd.exe"));
        try {
            var replacement = SharingProcess.Capture(running);
            using (var manager = new Manager(prefs, _ => { }, folder)) {
                Directory.CreateDirectory(prefs.DataPath);
                Directory.CreateDirectory(prefs.StatePath);
                File.WriteAllText(Path.Combine(prefs.DataPath, ".server-lock"), """{"pid":2147483647}""");
                File.WriteAllText(Path.Combine(prefs.StatePath, "child.json"),
                    System.Text.Json.JsonSerializer.Serialize(new { pid = replacement.Pid }));
                manager.PublicSharing.ReplacementIdentityFixture = () => throw new ArgumentException("Expired replacement PID");
                await manager.PublicSharing.RetrySaving();
                await manager.PublicSharing.RetryShutdown();
                var saved = new ExperimentalSharingPolicy(folder, legacy: false).State;
                Require(saved.ProvisionalLegacyProcesses?.Single() == replacement && saved.LegacyProcesses?.Length == 0 &&
                    saved.LegacyRecordsInspected == 1 && manager.PublicSharing.ShutdownPending,
                    "An unclassified live replacement was promoted to original ownership.");
            }

            var newOwner = System.Text.Json.JsonSerializer.Serialize(new { pid = replacement.Pid });
            File.WriteAllText(Path.Combine(prefs.DataPath, ".server-lock"), newOwner);
            File.WriteAllText(Path.Combine(prefs.StatePath, "child.json"), newOwner);
            using var relaunched = new Manager(prefs, _ => { }, folder);
            relaunched.PublicSharing.ReplacementIdentityFixture = () => replacement;
            await relaunched.PublicSharing.RetrySaving();
            await relaunched.PublicSharing.RetryShutdown();
            Require(relaunched.PublicSharing.ShutdownVerified && !running.HasExited,
                "Replacing both PID files erased prior exit evidence or stopped the running replacement.");
        } finally {
            if (!running.HasExited) running.Kill();
            await running.WaitForExitAsync();
        }
    }

    private static async Task CheckLateUnreadableRecord(string fixture) {
        var folder = Path.Combine(fixture, "late-unreadable-record");
        var prefs = new Settings {
            StableSharingAuto = true, DataPath = Path.Combine(folder, "Data"), StatePath = Path.Combine(folder, "Updater")
        };
        Directory.CreateDirectory(prefs.DataPath);
        Directory.CreateDirectory(prefs.StatePath);
        var serverLock = Path.Combine(prefs.DataPath, ".server-lock");
        var childFile = Path.Combine(prefs.StatePath, "child.json");
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        using var original = LaunchCommand(cmd);
        using var replacement = LaunchCommand(cmd);
        string Pid(int pid) => System.Text.Json.JsonSerializer.Serialize(new { pid });
        try {
            var originalRecord = Pid(original.Id);
            File.WriteAllText(serverLock, originalRecord);
            using var manager = new Manager(prefs, _ => { }, folder);
            var sharing = manager.PublicSharing;
            sharing.ReplacementIdentityFixture = () => SharingProcess.Capture(replacement);
            await sharing.RetrySaving();
            await sharing.RetryShutdown();
            var initial = new ExperimentalSharingPolicy(folder, legacy: false).State;
            Require(initial.LegacyRecordsInspected == 1 && initial.LegacyRecordsPending == 0 &&
                sharing.ShutdownPending, "The fixture did not begin with one observed live original and one absent PID file.");

            File.WriteAllText(childFile, """{"pid":"unreadable"}""");
            original.Kill();
            await original.WaitForExitAsync();
            File.WriteAllText(serverLock, Pid(replacement.Id));
            await sharing.RetryShutdown();
            var afterExit = new ExperimentalSharingPolicy(folder, legacy: false).State;
            Require(sharing.ShutdownPending && !sharing.ShutdownVerified &&
                afterExit.LegacyRecordsPending == 2 && afterExit.LegacyRecordsInspected == 1,
                "The known original's exit erased the newly unreadable record or its independent evidence.");

            File.WriteAllText(childFile, originalRecord);
            await sharing.RetryShutdown();
            Require(sharing.ShutdownVerified && !replacement.HasExited,
                "Recovery did not complete after repair with the replacement still running.");
        } finally {
            if (!original.HasExited) original.Kill();
            if (!replacement.HasExited) replacement.Kill();
            await Task.WhenAll(original.WaitForExitAsync(), replacement.WaitForExitAsync());
        }
    }

    private static async Task CheckUnreadableOwnershipFlags(string fixture) {
        foreach (var flag in new[] {
            nameof(SharingConsent.OriginalIdentityInvalid), nameof(SharingConsent.LegacyOwnerUnresolved),
            nameof(SharingConsent.ConnectorEvidenceUnresolved)
        }) {
            var folder = Path.Combine(fixture, "unreadable-" + flag);
            Settings.PrivateFolder(folder);
            var prefs = new Settings { DataPath = Path.Combine(folder, "Data"), StatePath = Path.Combine(folder, "Updater") };
            var file = Path.Combine(folder, "experimental-sharing.json");
            var fields = new Dictionary<string, object?> {
                ["Enabled"] = false, ["SessionOpen"] = true, ["AutoEligible"] = false, ["ShutdownPending"] = true,
                [flag] = "unreadable"
            };
            File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(fields));
            for (int launch = 0; launch < 2; launch++) {
                using var manager = new Manager(prefs, _ => { }, folder);
                await manager.PublicSharing.RetrySaving();
                await manager.PublicSharing.RetryShutdown();
                using var saved = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
                Require(saved.RootElement.GetProperty(flag).ValueKind == System.Text.Json.JsonValueKind.True &&
                    manager.PublicSharing.ShutdownPending && !manager.PublicSharing.ShutdownVerified,
                    $"Unreadable ownership field {flag} lost its blocker after save or relaunch.");
            }
        }
    }

    private static async Task CheckInvalidFallbackPids(string fixture) {
        object[] invalidPids = [-1, 0, (long)int.MaxValue + 1, "123"];
        for (int index = 0; index < invalidPids.Length; index++) {
            var folder = Path.Combine(fixture, "invalid-fallback-" + index);
            Settings.PrivateFolder(folder);
            var prefs = new Settings { DataPath = Path.Combine(folder, "Data"), StatePath = Path.Combine(folder, "Updater") };
            var file = Path.Combine(folder, "experimental-sharing.json");
            File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(new {
                Enabled = false, SessionOpen = true, AutoEligible = false, ShutdownPending = true,
                OriginalIdentityInvalid = true, UnresolvedOriginalPid = invalidPids[index]
            }));
            for (int launch = 0; launch < 2; launch++) {
                using var manager = new Manager(prefs, _ => { }, folder);
                await manager.PublicSharing.RetrySaving();
                await manager.PublicSharing.RetryShutdown();
                var saved = new ExperimentalSharingPolicy(folder, legacy: false).State;
                Require(saved.UnresolvedOriginalPid == null && saved.OriginalIdentityInvalid &&
                    saved.ShutdownPending && !manager.PublicSharing.ShutdownVerified,
                    "An invalid fallback PID cleared the original owner's unresolved state after save or relaunch.");
            }
        }
    }

    private static async Task CheckProvisionalInspectionFailure(string fixture) {
        var folder = Path.Combine(fixture, "provisional-inspection");
        var prefs = new Settings { DataPath = Path.Combine(folder, "Data"), StatePath = Path.Combine(folder, "Updater") };
        Directory.CreateDirectory(prefs.DataPath);
        File.WriteAllText(Path.Combine(prefs.DataPath, ".server-lock"), """{"pid":2147483647}""");
        using var running = LaunchCommand(Path.Combine(Environment.SystemDirectory, "cmd.exe"));
        try {
            var replacement = SharingProcess.Capture(running);
            new ExperimentalSharingPolicy(folder, legacy: false).Write(new SharingConsent(
                false, true, false, true, null, null, null, ProvisionalLegacyProcesses: [replacement]));
            bool canInspect = false;
            using var manager = new Manager(prefs, _ => { }, folder, inspectProvisionalExit: candidate =>
                canInspect ? candidate.Exited() : throw new System.ComponentModel.Win32Exception(5));
            var sharing = manager.PublicSharing;
            Require(sharing.ShutdownPending, "Inconclusive startup inspection did not preserve recovery.");
            sharing.ReplacementIdentityFixture = () => replacement;
            await sharing.RetrySaving();
            await sharing.RetryShutdown();
            var saved = new ExperimentalSharingPolicy(folder, legacy: false).State;
            Require(!sharing.ShutdownVerified && saved.ProvisionalLegacyProcesses?.Single() == replacement,
                "Inconclusive process inspection erased the provisional candidate.");
            canInspect = true;
            await sharing.RetryShutdown();
            Require(sharing.ShutdownVerified && !running.HasExited,
                "Recovery did not converge after inspection became available, or stopped the replacement.");
        } finally {
            if (!running.HasExited) running.Kill();
            await running.WaitForExitAsync();
        }
    }

    private static async Task CheckUnassignedConnector(string fixture) {
        const string name = "owned-connector-aabbccddeeff00112233445566778899.exe";
        var directory = Path.Combine(fixture, "unrelated");
        Directory.CreateDirectory(directory);
        var owned = Path.Combine(fixture, name);
        var unrelated = Path.Combine(directory, name);
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        File.Copy(cmd, owned);
        File.Copy(cmd, unrelated);
        using (var installation = WindowsRetentionTree.Pin(fixture))
        using (var pinned = installation.PinImage(name)) {
            Require(pinned != null, "The connector image was not pinned.");
            try {
                File.Move(owned, owned + ".replacement");
                throw new Exception("A connector image could be replaced during retirement.");
            } catch (IOException) { }
        }
        using var other = LaunchCommand(unrelated);
        using var orphan = LaunchCommand(owned);
        bool originalExited = false;
        try {
            var identity = SharingProcess.Capture(other);
            Require((identity with { Created = identity.Created - 1 }).Exited(),
                "The process identity did not reject a reused PID.");
            using (var installation = WindowsRetentionTree.Pin(fixture)) {
                var fileIdentity = installation.ChildIdentity(name)!;
                try {
                    await CloudflareHelper.RetireRecordedLaunch(fixture, unrelated, fileIdentity, 0, null);
                    throw new Exception("Recovery accepted a launch outside the installation.");
                } catch (IOException) { }
                try {
                    await CloudflareHelper.RetireRecordedLaunch(fixture, owned, fileIdentity, 0, identity);
                    throw new Exception("Recovery accepted a different launch identity.");
                } catch (IOException) { }
                Require(!orphan.HasExited && !other.HasExited,
                    "Rejected connector ownership modified a process.");
                var retired = await CloudflareHelper.RetireRecordedLaunch(fixture, owned, fileIdentity, 0, null);
                Require(retired == fileIdentity && orphan.HasExited && !other.HasExited,
                    "Recovery missed an unassigned connector or stopped a same-named unrelated process.");
                Console.WriteLine($"Connector before unlink: ownedExited={orphan.HasExited}, unrelatedExited={other.HasExited}");
                using (File.Open(owned, FileMode.Open, FileAccess.Read, FileShare.Read)) {
                    try {
                        CloudflareHelper.RemoveRetiredLaunch(fixture, owned, retired!);
                        throw new Exception("Unlink ignored a missing delete share.");
                    } catch (IOException) { }
                    Require(File.Exists(owned), "Failed unlink lost the recorded image.");
                }
                originalExited = true;
                orphan.Close(); // Release the fixture's independent process handle after recording its outcome.
                var retry = await CloudflareHelper.RetireRecordedLaunch(fixture, owned, fileIdentity, 0, null);
                CloudflareHelper.RemoveRetiredLaunch(fixture, owned, retry!);
                Require(!File.Exists(owned) && !other.HasExited,
                    "Cleanup did not converge after exit, or affected the unrelated process.");
            }
            var invalidRoot = Path.Combine(fixture, "invalid-root");
            File.WriteAllText(invalidRoot, "An inspection error cannot be reported as retirement.");
            try {
                await CloudflareHelper.RetireLegacyConnectors(invalidRoot, null);
                throw new Exception("Recovery treated an invalid connector directory as an empty one.");
            } catch (IOException) { }
        } finally {
            if (!other.HasExited) other.Kill();
            if (!originalExited && !orphan.HasExited) orphan.Kill();
            await other.WaitForExitAsync();
            if (!originalExited) await orphan.WaitForExitAsync();
        }
    }

    internal static SharingProcess SeedRetiredLegacyOwner(string preferenceFolder, Action<Task> wait) {
        using var original = LaunchCommand(Path.Combine(Environment.SystemDirectory, "cmd.exe"));
        var identity = SharingProcess.Capture(original);
        original.Kill();
        wait(original.WaitForExitAsync());
        new ExperimentalSharingPolicy(preferenceFolder, legacy: false).Write(new SharingConsent(
            false, true, false, true, null, null, null, LegacyProcesses: [identity], LegacyRecordsInspected: 1));
        return identity;
    }

    internal static async Task CheckServingReplacement(Manager manager, SharingProcess original, string childRecord,
        string servingRecord, string cookie) {
        using var http = new HttpClient(new HttpClientHandler { UseCookies = false });
        var origin = manager.Settings.ControlUrl;
        const string allowedName = "recovery-allowed";

        async Task<string> CreateConnection(string name) {
            using var request = new HttpRequestMessage(HttpMethod.Post, origin + "/api/connections");
            request.Headers.Add("Cookie", cookie);
            request.Headers.Add("Origin", origin);
            request.Content = JsonContent.Create(new {
                service = "http", method = "token", name,
                config = new { baseUrl = origin, token = "synthetic-provider-only" }
            });
            using var response = await http.SendAsync(request);
            Require(response.IsSuccessStatusCode, "The disposable HTTP connection could not be created.");
            var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
            return payload.GetProperty("connection").GetProperty("id").GetString()!;
        }

        async Task<string> CreateScopedToken(string allowed) {
            using var request = new HttpRequestMessage(HttpMethod.Post, origin + "/api/tokens");
            request.Headers.Add("Cookie", cookie);
            request.Headers.Add("Origin", origin);
            request.Content = JsonContent.Create(new { name = "recovery-scoped", connectionIds = new[] { allowed } });
            using var response = await http.SendAsync(request);
            Require(response.StatusCode == HttpStatusCode.Created, "The disposable scoped token could not be created.");
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("secret").GetString()!;
        }

        void CheckScopedConnections(JsonElement connections, string allowed, string transport) {
            Require(connections.ValueKind == JsonValueKind.Array && connections.GetArrayLength() == 1 &&
                connections[0].GetProperty("id").GetString() == allowed &&
                connections[0].GetProperty("name").GetString() == allowedName,
                $"{transport} did not return exactly the connection authorized by the token.");
        }

        async Task CheckLocalAccess(string allowed, string token) {
            using var session = new HttpRequestMessage(HttpMethod.Get, origin + "/api/me");
            session.Headers.Add("Cookie", cookie);
            using var sessionResult = await http.SendAsync(session);
            Require(sessionResult.StatusCode == HttpStatusCode.OK, "The authenticated local session failed during ownership recovery.");

            using var api = new HttpRequestMessage(HttpMethod.Get, origin + "/api/connections");
            api.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var apiResult = await http.SendAsync(api);
            Require(apiResult.StatusCode == HttpStatusCode.OK, "The scoped API request failed during ownership recovery.");
            CheckScopedConnections(await apiResult.Content.ReadFromJsonAsync<JsonElement>(), allowed, "API");

            using var mcp = new HttpRequestMessage(HttpMethod.Post, origin + "/mcp");
            mcp.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            mcp.Headers.Accept.ParseAdd("application/json, text/event-stream");
            mcp.Content = JsonContent.Create(new {
                jsonrpc = "2.0", id = 1, method = "tools/call",
                @params = new { name = "list_connections", arguments = new { } }
            });
            using var mcpResult = await http.SendAsync(mcp);
            Require(mcpResult.StatusCode == HttpStatusCode.OK, "The MCP call failed during ownership recovery.");
            var reply = await mcpResult.Content.ReadFromJsonAsync<JsonElement>();
            Require(reply.GetProperty("id").GetInt32() == 1 && !reply.TryGetProperty("error", out _),
                "MCP did not return a successful correlated response.");
            var result = reply.GetProperty("result");
            Require(!result.TryGetProperty("isError", out var error) || !error.GetBoolean(), "The MCP tool returned an error.");
            CheckScopedConnections(result.GetProperty("structuredContent").GetProperty("items"), allowed, "MCP");
        }

        try {
            var serving = manager.SharingProcessIdentity();
            Require(serving != null && serving != original && !serving.Exited(),
                "The production identity lookup could not find the serving core while child.json was malformed.");
            var sharing = manager.PublicSharing;
            await sharing.RetrySaving();
            await sharing.RetryShutdown();
            Require(sharing.ShutdownPending && !sharing.ShutdownVerified,
                "Malformed child.json did not keep its independent retirement blocker.");
            var allowed = await CreateConnection(allowedName);
            var excluded = await CreateConnection("recovery-excluded");
            Require(allowed != excluded, "The disposable connections did not have distinct identities.");
            var token = await CreateScopedToken(allowed);
            await CheckLocalAccess(allowed, token);

            File.WriteAllText(childRecord, System.Text.Json.JsonSerializer.Serialize(new { pid = original.Pid }));
            await sharing.RetryShutdown();
            Require(sharing.ShutdownVerified && manager.SharingProcessIdentity() == serving && !serving!.Exited(),
                "Repairing child.json to the exited original did not retire sharing with the same core still serving.");
            await CheckLocalAccess(allowed, token);
        } finally {
            File.WriteAllText(childRecord, servingRecord);
        }
        Console.WriteLine("PASS: native listener identity, malformed and repaired child record, and browser session, scoped API, and MCP continuity.");
    }

    private static System.Diagnostics.Process LaunchCommand(string file) =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file) {
            Arguments = "/d /q /k", UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true
        })!;

    private static async Task CheckInstaller(string fixture, HttpClient badDownload) {
        var existing = await CloudflareHelper.Install(fixture, default);
        var original = await File.ReadAllBytesAsync(existing);
        Require(await CloudflareHelper.Install(fixture, default, badDownload) == existing, "Installed verified helper was not reused.");
        var failureFolder = Path.Combine(fixture, "failed");
        Settings.PrivateFolder(failureFolder);
        var previous = Path.Combine(failureFolder, Path.GetFileName(existing));
        await File.WriteAllTextAsync(previous, "previous file");
        try {
            await CloudflareHelper.Install(failureFolder, default, badDownload);
            throw new Exception("A bad helper digest was accepted.");
        } catch (IOException error) when (error.Message.Contains("integrity verification")) { }
        Require(await File.ReadAllTextAsync(previous) == "previous file" && Directory.GetFiles(failureFolder).Length == 1,
            "The failed download changed the previous helper or left temporary files.");
        var installed = await File.ReadAllBytesAsync(existing);
        Require(original.AsSpan().SequenceEqual(installed), "The verified helper changed after reuse.");
        Console.WriteLine("PASS: pinned x64 helper checksum, executable version, reuse, and failed-install cleanup.");
    }

    private static void Require(bool condition, string message) {
        if (!condition) throw new Exception(message);
    }

    private sealed class InvalidBinary : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("synthetic invalid binary") });
    }
}
