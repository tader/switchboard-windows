using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Switchboard;

internal static class SharingChecks {
    internal static void Run(Action<Task> wait, Func<DependencyObject, IEnumerable<DependencyObject>> descendants) {
        var fixture = Path.Combine(Path.GetTempPath(), "switchboard-sharing-" + Guid.NewGuid().ToString("N"));
        Settings.PrivateFolder(fixture);
        string? originId = null;
        try {
            var first = SharingIdentity.Load(fixture, endpointExists: false);
            var fingerprint = first.Fingerprint;
            first.Dispose();
            originId = File.ReadAllText(Path.Combine(fixture, "origin-id"));
            using var restored = SharingIdentity.Load(fixture, endpointExists: true);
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
            wait(manager.PublicSharing.SetExperimental(true));
            Require(manager.PublicSharing.AutoRequiresStart, "Opt-in made saved autostart eligible without an explicit Start.");
            window.FocusPublicSharing();
            window.UpdateLayout();
            content = descendants(window).OfType<FrameworkElement>().ToArray();
            var heading = content.Single(element => AutomationProperties.GetAutomationId(element) == "SharingHeading");
            Require(AutomationProperties.GetHeadingLevel(heading) == AutomationHeadingLevel.Level2, "Public sharing lacks a semantic heading.");
            Require(Keyboard.FocusedElement == heading || System.Windows.Input.FocusManager.GetFocusedElement(window) == heading,
                "The tray destination did not move focus into Public sharing.");
            var instant = content.OfType<RadioButton>().Single(button => AutomationProperties.GetAutomationId(button) == "SharingModeinstant");
            Require(instant.IsChecked == true && instant.Focus(), "Instant Link is not the keyboard-accessible default.");
            Require(content.OfType<TextBlock>().Any(label => label.Text.Contains("Every fresh start creates a new URL")),
                "Instant Link lifetime was not disclosed.");
            Require(content.OfType<TextBlock>().Any(label => label.Text == "For live event streams, use Stable Link."),
                "The Instant Link transport limit was not disclosed.");
            var start = content.OfType<Button>().Single(button => AutomationProperties.GetAutomationId(button) == "SharingStart");
            Require(!start.IsEnabled && !content.Any(element => AutomationProperties.GetAutomationId(element).StartsWith("SharingCopy")),
                "An unsupported local runtime exposed Start or Copy.");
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
            wait(optOut);
            if (window.IsActive)
                Require(Keyboard.FocusedElement is CheckBox focused &&
                    AutomationProperties.GetAutomationId(focused) == "ExperimentalToggle",
                    "Opt-out did not restore deferred focus to the available toggle.");
            window.UpdateLayout();
            Require(!descendants(window).OfType<FrameworkElement>()
                .Any(element => AutomationProperties.GetAutomationId(element) == "SharingHeading"),
                "Opt-out left the experimental section in the focus tree.");
            wait(manager.PublicSharing.SetExperimental(true));
            using (var interrupted = new Manager(prefs, _ => { }, fixture)) {
                Require(!interrupted.PublicSharing.Enabled && interrupted.PublicSharing.Interrupted,
                    "An interrupted session restored stale consent.");
            }
            manager.PublicSharing.FinishSession();
            using (var relaunched = new Manager(prefs, _ => { }, fixture)) {
                Require(relaunched.PublicSharing.Enabled && relaunched.PublicSharing.AutoRequiresStart,
                    "A clean relaunch lost consent or enabled unverified autostart.");
                relaunched.PublicSharing.FinishSession();
            }
            window.Hide();
            wait(CheckStaleConsent(fixture, prefs, descendants));
            wait(CheckSaveBeforeShutdown(fixture, descendants));
            wait(CheckUnassignedConnector(fixture));

            if (CloudflareHelper.Supported) {
                using var badDownload = new HttpClient(new InvalidBinary());
                wait(CheckInstaller(fixture, badDownload));
            }
            Console.WriteLine("PASS: fixed Stable identity, Public sharing keyboard focus, lifetime and capability disclosure.");
        } finally {
            if (originId != null) new GithubTokenStore("Switchboard/CloudflareOrigin/" + originId).Remove();
            Directory.Delete(fixture, true);
        }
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
        File.WriteAllText(serverLock, System.Text.Json.JsonSerializer.Serialize(new { pid = Environment.ProcessId }));
        using var manager = new Manager(prefs, _ => { }, folder);
        var sharing = manager.PublicSharing;
        await sharing.RetrySaving();
        await sharing.RetryShutdown();
        Require(sharing.PreferenceSaved && sharing.ShutdownPending,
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
            File.Delete(serverLock);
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
        System.Diagnostics.Process Launch(string file) => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file) {
            Arguments = "/d /q /k", UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true
        })!;
        using var other = Launch(unrelated);
        using var orphan = Launch(owned);
        try {
            var identity = SharingProcess.Capture(other);
            Require((identity with { Created = identity.Created - 1 }).Exited(),
                "The process identity did not reject a reused PID.");
            await CloudflareHelper.RetireOwnedExecutable(owned);
            Require(orphan.HasExited && !other.HasExited,
                "Recovery missed an unassigned connector or stopped a same-named unrelated process.");
        } finally {
            if (!other.HasExited) other.Kill();
            if (!orphan.HasExited) orphan.Kill();
            await Task.WhenAll(other.WaitForExitAsync(), orphan.WaitForExitAsync());
        }
    }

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
