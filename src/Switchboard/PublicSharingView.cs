using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using CheckBox = System.Windows.Controls.CheckBox;
using GroupBox = System.Windows.Controls.GroupBox;
using Label = System.Windows.Controls.Label;
using MessageBox = System.Windows.MessageBox;
using Panel = System.Windows.Controls.Panel;
using RadioButton = System.Windows.Controls.RadioButton;
using TextBox = System.Windows.Controls.TextBox;

namespace Switchboard;

public sealed partial class MainWindow {
    private const string CustomDomainLinkDescription = "Use a Cloudflare account with permission to manage tunnels in that account and DNS for your domain on Cloudflare. Switchboard assigns an address on that domain. It stays reserved when you stop sharing or restart your computer and works while sharing is online. When Regenerate replaces the address, the previous address stops serving Switchboard.";

    private readonly StackPanel publicSharingPanel = new();
    private FrameworkElement? publicSharingHeading;
    private Hyperlink? sharingCreditLink;
    private readonly Dictionary<string, FrameworkElement> sharingControls = new(StringComparer.Ordinal);
    private string? sharingNotice;
    private string? lastSharingStatus;
    private long announcedEligibilityFailure;
    private string setupAccount = "";
    private string setupZone = "";

    internal void FocusPublicSharing() {
        if (!manager.PublicSharing.Enabled) {
            FocusExperimental("Enable experimental features to open Public Sharing.");
            return;
        }
        generalTab.IsChecked = true;
        Refresh();
        if (publicSharingHeading is { } heading) {
            System.Windows.Input.FocusManager.SetFocusedElement(this, heading);
            heading.Focus();
        }
        publicSharingHeading?.BringIntoView();
    }

    private void RestoreSharingFocus(string id) {
        if (!body.Children.Contains(publicSharingPanel)) return;
        UpdateLayout();
        if (id == "SharingCredit" && sharingCreditLink is { } link) {
            System.Windows.Input.FocusManager.SetFocusedElement(this, link);
            if (!IsActive || link.Focus()) return;
        }
        if (TryFocus(id) || TryFocus("SharingStop") || TryFocus("SharingStart") ||
            TryFocus("SharingMode" + manager.PublicSharing.Mode)) return;
        TryFocus("SharingHeading");

        bool TryFocus(string target) {
            if (!sharingControls.TryGetValue(target, out var control) || !control.IsEnabled ||
                !control.IsVisible || !control.Focusable) return false;
            System.Windows.Input.FocusManager.SetFocusedElement(this, control);
            return !IsActive || control.Focus();
        }
    }

    private void RenderPublicSharing(bool dark) {
        var sharing = manager.PublicSharing;
        var epoch = sharing.ConsentEpoch;
        var panel = publicSharingPanel;
        panel.Children.Clear();
        sharingControls.Clear();
        body.Children.Add(panel);
        var heading = SharingText("Public Sharing", panel);
        heading.Focusable = true;
        heading.FontSize = 20;
        heading.FontWeight = FontWeights.SemiBold;
        heading.Margin = new Thickness(0,20,0,6);
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        Register(heading, "SharingHeading");
        publicSharingHeading = heading;
        AutomationProperties.SetName(heading, "Public Sharing, experimental");
        AddExperimentalBadge(panel);
        if (sharing.AutoRequiresStart) {
            if (sharing.EligibilityFailed) {
                var announce = IsActive && announcedEligibilityFailure != sharing.EligibilityFailureEpisode;
                if (announce) announcedEligibilityFailure = sharing.EligibilityFailureEpisode;
                LiveMessage("Public sharing started. Automatic start will stay off until Switchboard can save your preference.",
                    panel, announce);
                var retry = Button("Retry saving", () => {
                    if (sharing.Allows(epoch)) sharing.RetryEligibility();
                    return Task.CompletedTask;
                }, parent: panel);
                Register(retry, "SharingEligibilityRetry");
            } else SharingText("Select Start to share. Saved automatic start settings resume after sharing starts successfully.", panel);
        }

        var status = sharing.Status;
        LiveMessage(status, panel, announce: status != lastSharingStatus);
        lastSharingStatus = status;
        SharingText("Start a link to get public URLs for the Web UI, API and MCP. Switchboard sign-in and token requirements still apply.", panel);
        var types = new GroupBox { Header = "Link type", Margin = new Thickness(0,8,0,6) };
        var options = new StackPanel();
        types.Content = options;
        panel.Children.Add(types);
        var instant = sharing.Mode == "instant";
        AddMode("Instant Link", "instant", instant);
        AddMode("Custom Domain Link", "stable", !instant);
        SharingText(instant
            ? "Quick to set up. You don’t need a Cloudflare account or domain. Every fresh start creates a new URL, including after stopping, relaunching the helper, restarting your computer, or choosing Regenerate. The previous URL stops working."
            : CustomDomainLinkDescription, panel);
        if (instant) SharingText("For live event streams, use Custom Domain Link.", panel);
        else if (sharing.Reservation is { } reservation) {
            SharingText("Reserved address · " + reservation.Current.Host, panel);
            if (reservation.PendingCutover)
                SharingText("The previous replacement could not be confirmed. Stop sharing and retry Regenerate to recover the address.", panel);
        }

        var credit = SharingText("Switchboard’s Cloudflare tunnel support was inspired by Federico Viticci’s ", panel);
        var creditLink = ExternalLink("MacRemote",
            "https://www.macstories.net/stories/macremote-connect-any-agent-to-your-macs-tools-now-free-and-open-source/", dark);
        sharingCreditLink = creditLink;
        credit.Inlines.Add(creditLink);
        credit.Inlines.Add(new Run("."));

        if (!CloudflareHelper.Supported)
            SharingText("The Cloudflare helper is supported on Windows x64. Windows ARM64 qualification is pending.", panel);
        else if (!sharing.Available)
            SharingText("Public sharing requires a running, compatible Switchboard runtime and an administrator account.", panel);

        if (sharing.InUse) {
            AddAction("SharingStop", status.StartsWith("Stopping", StringComparison.Ordinal) ? "Stopping…" : "Stop sharing",
                async () => { if (await sharing.Stop() && sharing.Allows(epoch) && !sharing.AutoRequiresStart)
                        sharingNotice = "Automatic start resumes next time you open Switchboard."; },
                sharing.CanStop);
            if (sharing.CanSwitch)
                AddAction("SharingSwitch", "Change link type…", async () => {
                    var next = instant ? "stable" : "instant";
                    var consequence = instant
                        ? "Your Instant Link will expire. If you switch back later, you’ll get a new URL."
                        : "Your Custom Domain Link address stays reserved. It is offline until you switch back and start it.";
                    if (!ConfirmSharing("Change link type", "Switching stops sharing and disconnects active users. Update Web UI bookmarks, API base URLs, MCP client settings and any provider callback URLs that use the old address.\n\n" + consequence, "Stop and switch", safeDefault: true)) return;
                    if (!ChooseSwitchAutostart(next, out var clear)) return;
                    if (sharing.Allows(epoch) && await sharing.Stop() && sharing.Allows(epoch)) {
                        sharingNotice = null;
                        sharing.Select(next, clear);
                    }
                }, sharing.CanStop);
        } else if (!instant && sharing.Reservation?.Current.Record == null) {
            AddAction("SharingStart", "Set up Custom Domain Link…",
                () => sharing.Allows(epoch) ? SetupStableSharing() : Task.CompletedTask, sharing.Available);
        } else {
            AddAction("SharingStart", instant ? "Start Instant Link" : "Start Custom Domain Link", async () => {
                if (!sharing.Allows(epoch)) return;
                sharingNotice = null;
                await sharing.Start();
            }, sharing.CanStart);
        }

        if (!instant && sharing.Reservation?.Current.Record != null) {
            AddAction("SharingEditCloudflare", "Edit Cloudflare Settings…", () => {
                if (sharing.CanEditStableSettings && sharing.Reservation is { } reserved)
                    EditStableSharing(reserved);
                return Task.CompletedTask;
            }, sharing.CanEditStableSettings);
            if (sharing.PendingStableSettingsChange) {
                SharingText("Retry the pending change with the same account and zone, or abandon it to make Regenerate available again.", panel);
                AddAction("SharingAbandonCloudflare", "Abandon pending change…", () => {
                    if (!ConfirmSharing("Abandon pending Cloudflare change",
                        "Switchboard will keep the reserved address and its saved credentials. You can finish cleaning up any temporary Cloudflare resources separately.",
                        "Abandon change", safeDefault: true)) return Task.CompletedTask;
                    try {
                        if (sharing.Allows(epoch)) sharing.AbandonStableSettings();
                    } catch (Exception error) {
                        sharingNotice = error is System.IO.IOException ? error.Message :
                            "Could not abandon the change. The recovery record was kept.";
                        Refresh();
                    }
                    RestoreSharingFocus(sharing.PendingStableSettingsChange ? "SharingAbandonCloudflare" : "SharingEditCloudflare");
                    return Task.CompletedTask;
                }, sharing.CanAbandonStableSettings);
            }
            foreach (var abandoned in sharing.AbandonedStableChanges()) {
                var id = "SharingAbandonedCleanup" + abandoned.Version.ToString("N");
                AddAction(id, $"Clean up abandoned change on {abandoned.Draft.Domain}…", async () => {
                    var token = ManagementToken(abandoned.Draft, "Clean up abandoned Cloudflare change");
                    if (token == null || !sharing.Allows(epoch)) return;
                    sharingNotice = null;
                    try { await sharing.CleanAbandonedStableChange(abandoned.Version, token); }
                    catch (Exception error) {
                        if (!sharing.Allows(epoch)) return;
                        sharingNotice = error is System.IO.IOException ? error.Message :
                            "Could not finish Cloudflare cleanup. The recovery record was kept.";
                    }
                    Refresh();
                    RestoreSharingFocus(sharing.AbandonedStableChanges().Any(item => item.Version == abandoned.Version)
                        ? id : "SharingEditCloudflare");
                }, sharing.Available);
            }
            if (sharing.Reservation is { } saved && (saved.PriorOwner != null || saved.Retired != null))
                AddAction("SharingCloudflareCleanup", "Finish Cloudflare cleanup…", async () => {
                    if (!sharing.Allows(epoch)) return;
                    var previous = saved.PriorOwner ?? saved;
                    if (ManagementToken(previous, "Finish Cloudflare cleanup") is { } token && sharing.Allows(epoch))
                        await sharing.FinishStableCleanup(token);
                    RestoreSharingFocus(sharing.Reservation is { PriorOwner: null, Retired: null }
                        ? "SharingRegenerate" : "SharingCloudflareCleanup");
                }, sharing.Available);
        }

        if ((sharing.Links != null || (!instant && sharing.Reservation?.Current.Record != null && !sharing.InUse)) &&
            (instant || (sharing.Reservation is { Retired: null, PriorOwner: null } && !sharing.PendingStableSettingsChange))) {
            AddAction("SharingRegenerate", "Regenerate…", async () => {
                if (!ConfirmSharing("Regenerate link",
                    "Replacing this address retires the previous URL. Update Web UI bookmarks, API base URLs, MCP client settings and provider callback URLs that use it.", "Regenerate", safeDefault: true)) return;
                if (!sharing.Allows(epoch)) return;
                if (instant) await sharing.Regenerate(null);
                else if (sharing.Reservation is { } saved &&
                    ManagementToken(saved, "Regenerate Custom Domain Link") is { } token && sharing.Allows(epoch)) {
                    if (saved.PendingCutover && !await sharing.Stop()) return;
                    await sharing.Regenerate(token);
                }
            }, sharing.Available);
        }

        if (sharing.Links is { } links) {
            var urlHeading = SharingText("Public URLs", panel);
            urlHeading.FontWeight = FontWeights.SemiBold;
            AddUrl("Web UI", links.Web, data => data.Web);
            AddUrl("API base", links.Api, data => data.Api);
            AddUrl("MCP endpoint", links.Mcp, data => data.Mcp);
        }

        var auto = new CheckBox {
            Content = new TextBlock { Text = "Start this link automatically when Switchboard is ready", TextWrapping = TextWrapping.Wrap },
            IsChecked = sharing.Auto,
            IsEnabled = sharing.CanConfigureAuto,
            Margin = new Thickness(0,8,0,6)
        };
        auto.Click += (_, _) => {
            if (!sharing.Allows(epoch)) return;
            try { sharingNotice = null; sharing.SetAuto(auto.IsChecked == true); }
            catch { sharingNotice = "Could not save automatic start. Try again."; Refresh(); }
        };
        Register(auto, "SharingAuto");
        panel.Children.Add(auto);
        SharingText(instant
            ? "Uses your existing app-at-login and Switchboard startup settings. Automatic start after a restart creates a new URL. Update saved links after each fresh start."
            : "Uses your existing app-at-login and Switchboard startup settings. Automatic start brings back the same URL.", panel);
        if (!sharing.CanConfigureAuto) SharingText("Set up the helper before enabling automatic start.", panel);
        if (sharingNotice != null) LiveMessage(sharingNotice, panel);

        void AddMode(string label, string mode, bool selected) {
            var button = new RadioButton {
                Content = label, GroupName = "SharingLinkType", IsChecked = selected,
                IsEnabled = !sharing.InUse, Margin = new Thickness(8,4,8,4)
            };
            Register(button, "SharingMode" + mode);
            options.Children.Add(button);
            button.Click += (_, _) => {
                try { if (sharing.Allows(epoch)) SelectSharing(mode, epoch); }
                catch { sharingNotice = "Could not save link type. Try again."; }
                Refresh();
                RestoreSharingFocus("SharingMode" + sharing.Mode);
            };
        }

        void AddAction(string id, string label, Func<Task> command, bool enabled) =>
            Register(Button(label, () => sharing.Allows(epoch) ? command() : Task.CompletedTask, enabled, panel), id);

        void AddUrl(string label, string value, Func<SharingLinks, string> current) {
            var caption = SharingText(label, panel);
            var field = CreateSharingUrl(value, caption);
            Register(field, "SharingUrl" + label);
            panel.Children.Add(field);
            var copy = new System.Windows.Controls.Button {
                Content = "Copy " + label, Margin = new Thickness(0,4,0,8),
                Padding = new Thickness(12,6,12,6), HorizontalAlignment = System.Windows.HorizontalAlignment.Left
            };
            Register(copy, "SharingCopy" + label);
            panel.Children.Add(copy);
            var feedback = SharingText("", panel);
            feedback.Visibility = Visibility.Collapsed;
            AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite);
            copy.Click += (_, _) => {
                if (!sharing.Allows(epoch) || sharing.Links is not { } verified || current(verified) != value) return;
                var copied = TryCopySharingUrl(field, System.Windows.Clipboard.SetText);
                feedback.Text = copied ? label + " URL copied."
                    : "Couldn’t copy the URL. The full URL is selected. Press Ctrl+C to copy it manually.";
                feedback.Visibility = Visibility.Visible;
                Announce(feedback);
            };
        }
    }

    internal static TextBox CreateSharingUrl(string value, TextBlock caption) {
        var field = new TextBox { Text = value, IsReadOnly = true, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLabeledBy(field, caption);
        return field;
    }

    internal static bool TryCopySharingUrl(TextBox field, Action<string> copy) {
        try {
            copy(field.Text);
            return true;
        } catch (System.Runtime.InteropServices.ExternalException) {
            field.Focus();
            field.SelectAll();
            return false;
        }
    }

    private void SelectSharing(string mode, long epoch) {
        var sharing = manager.PublicSharing;
        if (mode == sharing.Mode) return;
        if (!ChooseSwitchAutostart(mode, out var clear) || !sharing.Allows(epoch)) return;
        sharingNotice = null;
        sharing.Select(mode, clear);
    }

    private bool ChooseSwitchAutostart(string mode, out bool clear) {
        clear = false;
        var hasAuto = mode == "instant" ? manager.Settings.InstantSharingAuto : manager.Settings.StableSharingAuto;
        if (!hasAuto) return true;
        var choice = MessageBox.Show(this, "Automatic start is saved for this link type and takes effect the next time you open Switchboard. Keep this preference?",
            "Change link type", MessageBoxButton.YesNoCancel, MessageBoxImage.None, MessageBoxResult.Cancel);
        clear = choice == MessageBoxResult.No;
        return choice != MessageBoxResult.Cancel;
    }

    private void Register(FrameworkElement element, string id) {
        sharingControls[id] = element;
        AutomationProperties.SetAutomationId(element, id);
    }

    private static TextBlock SharingText(string text, Panel panel) {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,3,0,6) };
        panel.Children.Add(block);
        return block;
    }

    private (Window Dialog, StackPanel Content) SharingDialog(string title) {
        var content = new StackPanel { Margin = new Thickness(20) };
        var dialog = new Window {
            Owner = this, Title = title, Width = 450, SizeToContent = SizeToContent.Height,
            MaxHeight = SystemParameters.WorkArea.Height, ShowInTaskbar = false, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
        };
        return (dialog, content);
    }

    internal static System.Windows.Controls.Button AddDialogButtons(Panel panel, Window dialog, string label, RoutedEventHandler action, bool safeDefault = false,
        string cancelLabel = "Cancel") {
        var buttons = new WrapPanel { Margin = new Thickness(0,12,0,0) };
        var confirm = new System.Windows.Controls.Button { Content = label, IsDefault = !safeDefault, Padding = new Thickness(12,6,12,6), Margin = new Thickness(0,0,8,0) };
        var cancel = new System.Windows.Controls.Button { Content = cancelLabel, IsCancel = true, IsDefault = safeDefault, Padding = new Thickness(12,6,12,6) };
        confirm.Click += action;
        if (safeDefault) {
            buttons.Children.Add(cancel);
            buttons.Children.Add(confirm);
            dialog.Loaded += (_, _) => {
                System.Windows.Input.FocusManager.SetFocusedElement(dialog, cancel);
                cancel.Focus();
            };
        } else {
            buttons.Children.Add(confirm);
            buttons.Children.Add(cancel);
        }
        panel.Children.Add(buttons);
        return confirm;
    }

    private bool ConfirmSharing(string title, string message, string action, bool safeDefault = false,
        Window? owner = null, string cancelLabel = "Cancel") {
        var (dialog, panel) = SharingDialog(title);
        if (owner != null) dialog.Owner = owner;
        SharingText(message, panel);
        AddDialogButtons(panel, dialog, action, (_, _) => dialog.DialogResult = true, safeDefault, cancelLabel);
        var invoker = System.Windows.Input.Keyboard.FocusedElement as FrameworkElement;
        var id = invoker != null ? AutomationProperties.GetAutomationId(invoker) : null;
        try { return dialog.ShowDialog() == true; }
        finally {
            if (owner != null) invoker?.Focus();
            else if (!string.IsNullOrEmpty(id)) RestoreSharingFocus(id);
        }
    }

    private PasswordBox TokenEntry(Panel panel) {
        var input = new PasswordBox();
        var label = new Label { Content = "Cloudflare API token", Target = input };
        panel.Children.Add(label);
        AutomationProperties.SetLabeledBy(input, label);
        panel.Children.Add(input);
        SharingText("Use a token with Cloudflare Tunnel Edit for this account and DNS Edit for this domain.", panel);
        return input;
    }

    private string? ManagementToken(StableReservation reservation, string title) {
        var (dialog, panel) = SharingDialog(title);
        SharingText($"{reservation.Domain}\nAccount ID {reservation.Account}\nZone ID {reservation.Zone}", panel);
        string? saved = null;
        try { saved = PublicSharing.ReadManagementCredential(reservation); }
        catch (Exception) { SharingText("The saved token is unavailable. Enter a Cloudflare token to continue.", panel); }
        var input = TokenEntry(panel);
        if (saved != null) SharingText("Leave the token blank to use the one saved in Windows Credential Manager.", panel);
        dialog.Loaded += (_, _) => input.Focus();
        AddDialogButtons(panel, dialog, "Continue", (_, _) => {
            if (input.Password.Length != 0 || saved != null) dialog.DialogResult = true;
        });
        try { return dialog.ShowDialog() == true ? input.Password.Length == 0 ? saved : input.Password : null; }
        finally { input.Clear(); }
    }

    internal void EditStableSharing(StableReservation expected) {
        var sharing = manager.PublicSharing;
        var epoch = sharing.ConsentEpoch;
        var (dialog, panel) = SharingDialog("Edit Cloudflare Settings");
        SharingText("Reserved address · " + expected.Current.Host, panel);
        var account = new TextBox { Text = expected.Account, MaxLength = 32 };
        var zone = new TextBox { Text = expected.Zone, MaxLength = 32 };
        AutomationProperties.SetAutomationId(account, "SharingEditAccount");
        AutomationProperties.SetAutomationId(zone, "SharingEditZone");
        void AddId(string name, TextBox field) {
            var label = new Label { Content = name, Target = field };
            AutomationProperties.SetLabeledBy(field, label);
            panel.Children.Add(label);
            panel.Children.Add(field);
        }
        AddId("Account ID", account);
        AddId("Zone ID", zone);
        var input = TokenEntry(panel);
        AutomationProperties.SetAutomationId(input, "SharingEditToken");
        SharingText("Switchboard saves the management token in Windows Credential Manager. Saving a token for the current domain creates and removes a temporary DNS record to verify write access.", panel);
        var message = SharingText("", panel);
        AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);
        using var lifetime = new CancellationTokenSource();
        dialog.Closed += (_, _) => lifetime.Cancel();
        dialog.Loaded += (_, _) => account.Focus();
        string? destination = null;
        var stopped = false;
        var replaced = false;
        var busy = false;
        bool ChangedOwner() => !string.Equals(account.Text, expected.Account, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(zone.Text, expected.Zone, StringComparison.OrdinalIgnoreCase);
        string ActionLabel() => !ChangedOwner() ? "Save Changes" : destination == null ? "Verify domain" :
            !stopped ? "Stop sharing" : "Replace Custom Domain Link";

        var action = AddDialogButtons(panel, dialog, ActionLabel(), async (sender, _) => {
            if (busy || !sharing.Allows(epoch)) return;
            var button = (System.Windows.Controls.Button)sender;
            var change = ChangedOwner();
            if (change && stopped && !ConfirmSharing("Replace Custom Domain Link",
                $"The reserved address {expected.Current.Host} will be replaced with a new address on {destination}. Start sharing when you are ready.",
                "Replace Custom Domain Link", safeDefault: true, owner: dialog, cancelLabel: "Back")) return;
            busy = true;
            button.IsEnabled = account.IsEnabled = zone.IsEnabled = input.IsEnabled = false;
            try {
                if (change && destination != null && !stopped) {
                    message.Text = "Stopping sharing…";
                    stopped = await sharing.StopForStableReplacement(expected);
                    var held = expected with { ExplicitStart = true };
                    if (sharing.Reservation == held) expected = held;
                    message.Text = stopped ? $"Sharing stopped. New domain · {destination}" : "Could not confirm Stop. Retry before replacing the address.";
                } else if (change && destination == null) {
                    message.Text = "Verifying the Cloudflare domain…";
                    destination = await sharing.VerifyDomain(account.Text, zone.Text, input.Password, lifetime.Token);
                    message.Text = $"New domain · {destination}\nStop sharing to replace the reserved address.";
                } else {
                    message.Text = change ? "Reserving the new address…" : "Verifying and saving the Cloudflare token…";
                    await sharing.UpdateStableSettings(expected, account.Text, zone.Text, input.Password,
                        destination ?? expected.Domain, lifetime.Token);
                    replaced = change;
                    if (dialog.IsVisible) dialog.DialogResult = true;
                }
            } catch (Exception error) {
                if (dialog.IsVisible)
                    message.Text = error is System.IO.IOException ? error.Message : "Could not complete the Cloudflare change. Check connectivity and retry.";
            } finally {
                busy = false;
                button.IsEnabled = account.IsEnabled = zone.IsEnabled = input.IsEnabled = true;
                button.Content = ActionLabel();
                if (dialog.IsVisible) Announce(message);
            }
        });
        void ResetDraft() {
            destination = null;
            message.Text = "";
            action.Content = ActionLabel();
        }
        account.TextChanged += (_, _) => ResetDraft();
        zone.TextChanged += (_, _) => ResetDraft();
        input.PasswordChanged += (_, _) => ResetDraft();
        try { dialog.ShowDialog(); }
        finally {
            input.Clear();
            RestoreSharingFocus(replaced ? "SharingStart" : "SharingEditCloudflare");
        }
    }

    private async Task SetupStableSharing() {
        var sharing = manager.PublicSharing;
        var epoch = sharing.ConsentEpoch;
        if (!sharing.Allows(epoch)) return;
        var (dialog, panel) = SharingDialog("Set up Custom Domain Link");
        SharingText(CustomDomainLinkDescription, panel);
        var account = new TextBox { Text = sharing.Reservation?.Account ?? setupAccount, MaxLength = 32 };
        var zone = new TextBox { Text = sharing.Reservation?.Zone ?? setupZone, MaxLength = 32 };
        var accountLabel = new Label { Content = "Account ID", Target = account };
        panel.Children.Add(accountLabel);
        AutomationProperties.SetLabeledBy(account, accountLabel);
        panel.Children.Add(account);
        var zoneLabel = new Label { Content = "Zone ID", Target = zone };
        panel.Children.Add(zoneLabel);
        AutomationProperties.SetLabeledBy(zone, zoneLabel);
        panel.Children.Add(zone);
        var input = TokenEntry(panel);
        var message = SharingText("", panel);
        AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);
        string? domain = null;
        string? secret = null;
        using var verification = new CancellationTokenSource();
        var cancellation = verification.Token;
        dialog.Closed += (_, _) => verification.Cancel();
        dialog.Loaded += (_, _) => account.Focus();
        AddDialogButtons(panel, dialog, "Verify domain", async (sender, _) => {
            var button = (System.Windows.Controls.Button)sender;
            button.IsEnabled = false;
            message.Text = "Verifying the Cloudflare domain…";
            try {
                var value = input.Password;
                var accountValue = account.Text;
                var zoneValue = zone.Text;
                var found = await sharing.VerifyDomain(accountValue, zoneValue, value, cancellation);
                if (!dialog.IsVisible || !sharing.Allows(epoch)) return;
                setupAccount = accountValue;
                setupZone = zoneValue;
                domain = found;
                secret = value;
                dialog.DialogResult = true;
            } catch (Exception error) {
                if (dialog.IsVisible) {
                    message.Text = error is System.IO.IOException ? error.Message : "Could not verify the domain. Check connectivity and try again.";
                    Announce(message);
                }
            } finally { button.IsEnabled = true; }
        });
        bool confirmed;
        try { confirmed = dialog.ShowDialog() == true; }
        finally {
            input.Clear();
            RestoreSharingFocus("SharingStart");
        }
        if (confirmed && sharing.Allows(epoch) && domain != null && secret != null &&
            ConfirmSharing("Confirm Cloudflare domain",
                $"Domain · {domain}\n\nSwitchboard creates a tunnel and reserves a generated address on this domain.", "Set up Custom Domain Link") && sharing.Allows(epoch))
            await sharing.Setup(setupAccount, setupZone, secret, domain);
    }
}
