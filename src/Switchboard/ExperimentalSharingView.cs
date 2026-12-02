using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;

namespace Switchboard;

public sealed partial class MainWindow {
    private CheckBox? experimentalToggle;
    private bool restoreExperimentalFocus;
    private string? experimentalNavigationNotice;
    private readonly Dictionary<string, string> experimentalAnnouncements = new();

    private void FocusExperimental(string? notice = null) {
        experimentalNavigationNotice = notice;
        if (advanced) Refresh(forceBody: true);
        else advancedTab.IsChecked = true;
        FocusExperimentalToggle(scrollToToggle: true);
    }

    private void FocusExperimentalToggle(bool scrollToToggle) {
        if (experimentalToggle is not { } toggle || !IsActive) return;
        if (scrollToToggle) toggle.BringIntoView();
        if (toggle.IsEnabled) {
            restoreExperimentalFocus = false;
            toggle.Focus();
        } else {
            restoreExperimentalFocus = advancedTab.Focus();
        }
    }

    private void RestoreDeferredExperimentalFocus() {
        if (!restoreExperimentalFocus) return;
        if (!advanced || !IsActive || Keyboard.FocusedElement != advancedTab) {
            restoreExperimentalFocus = false;
        } else if (experimentalToggle is { IsEnabled: true }) {
            FocusExperimentalToggle(scrollToToggle: true);
        }
    }

    private void RenderExperimentalSettings() {
        const string description = "Show features that are still in development. Turning this off stops Public Sharing.";
        var sharing = manager.PublicSharing;
        var check = experimentalToggle = new CheckBox {
            Content = "Enable experimental features", IsChecked = sharing.Enabled,
            IsEnabled = sharing.Enabled || sharing.CanOptIn, Margin = new Thickness(0,8,0,0)
        };
        AutomationProperties.SetAutomationId(check, "ExperimentalToggle");
        AutomationProperties.SetHelpText(check, description);
        check.Click += async (_, _) => await sharing.SetExperimental(check.IsChecked == true);
        body.Children.Add(check);
        Text(description);

        void Feedback(string slot, string? message, string? action = null, Func<Task>? retry = null, bool enabled = true) {
            if (message == null) {
                experimentalAnnouncements.Remove(slot);
                return;
            }
            var announce = experimentalAnnouncements.GetValueOrDefault(slot) != message;
            experimentalAnnouncements[slot] = message;
            LiveMessage(message, body, announce && IsActive);
            if (action != null && retry != null)
                AutomationProperties.SetAutomationId(Button(action, retry, enabled), "Experimental" + slot);
        }

        Feedback("Save", sharing.Saving ? "Saving experimental features preference…" : sharing.SavePending
            ? "Switchboard couldn’t save your preference. Experimental features are off."
            : sharing.PreferenceSaved ? "Experimental features preference saved." : null,
            sharing.SavePending && !sharing.Saving ? "Retry saving" : null, sharing.RetrySaving);
        Feedback("Stop", sharing.ShutdownVerified ? "Public sharing stopped."
            : sharing.Recovering ? "Stopping public sharing…"
            : sharing.ShutdownPending ? "Switchboard couldn’t confirm that public access has stopped. It may still be reachable." : null,
            sharing.ShutdownPending && !sharing.Recovering ? "Retry stopping public access" : null, sharing.RetryShutdown);
        Feedback("Interrupted", sharing.Interrupted
            ? "Switchboard didn’t finish its last session. Turn on experimental features again to use Public Sharing." : null);
        Feedback("OptIn", sharing.OptInFailed
            ? "Switchboard couldn’t save your opt-in. Try turning on experimental features again." : null);
        Feedback("Navigation", experimentalNavigationNotice);
        if (!sharing.CanOptIn) Text((sharing.SavePending, sharing.ShutdownPending) switch {
            (true, true) => "Finish saving your preference and stopping public access before turning experimental features back on.",
            (true, false) => "Save your preference before turning experimental features back on.",
            _ => "Confirm that public sharing has stopped before turning experimental features back on."
        });
    }

    private static readonly Geometry Flask = Geometry.Parse("M5,1 L11,1 M7,1 L7,6 L2,13 Q1,15 4,15 L12,15 Q15,15 14,13 L9,6 L9,1 M5,10 L11,10");

    private void AddExperimentalBadge(Panel panel) {
        var badge = new WrapPanel { Margin = new Thickness(0,0,0,6) };
        var flask = new System.Windows.Shapes.Path {
            Data = Flask, Stroke = Foreground, StrokeThickness = 1.25, Width = 17, Height = 17,
            Stretch = Stretch.Uniform, Margin = new Thickness(0,0,6,0)
        };
        flask.IsHitTestVisible = false;
        badge.Children.Add(flask);
        badge.Children.Add(new TextBlock { Text = "Experimental", Foreground = Foreground });
        panel.Children.Add(badge);
    }

    internal static System.Drawing.Bitmap ExperimentalMenuIcon(System.Drawing.Color color) {
        var bitmap = new System.Drawing.Bitmap(16, 16);
        using var graphics = System.Drawing.Graphics.FromImage(bitmap);
        using var pen = new System.Drawing.Pen(color, 1.25f);
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        graphics.DrawLine(pen, 5, 1, 11, 1);
        graphics.DrawLines(pen, new System.Drawing.Point[] {new(7, 1), new(7, 6), new(2, 13), new(3, 15),
            new(13, 15), new(14, 13), new(9, 6), new(9, 1) });
        graphics.DrawLine(pen, 5, 10, 11, 10);
        return bitmap;
    }
}
