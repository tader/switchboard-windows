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
            using var manager = new Manager(prefs, _ => { });
            var window = new MainWindow(manager) { Width = 460, Height = 500 };
            window.Show();
            window.Activate();
            window.FocusPublicSharing();
            window.UpdateLayout();
            var content = descendants(window).OfType<FrameworkElement>().ToArray();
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
            window.Hide();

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
