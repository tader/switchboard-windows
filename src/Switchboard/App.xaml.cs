using System.Windows;
using System.Diagnostics;
using Forms = System.Windows.Forms;
namespace Switchboard;
public partial class App : System.Windows.Application {
    private readonly CancellationTokenSource activationStop=new();
    private Mutex? mutex;
    private TrayPresentation? tray;
    internal static string ProfileWriterName(string userSid) => @"Global\Switchboard-" + userSid;
    private Manager? manager;
    private MainWindow? settings;
    private readonly System.Windows.Threading.DispatcherTimer updateTimer = new() { Interval = TimeSpan.FromDays(1) };
    protected override void OnStartup(StartupEventArgs e) {
#if APP_UPGRADE_FIXTURE
        if (e.Args is ["--legacy-transfer-fixture", var fixtureRoot]) {
            AppUpgradeFixture.StartLegacyTransfer(fixtureRoot);
            return;
        }
#endif
        Velopack.VelopackApp.Build().SetAutoApplyOnStartup(false).Run();
        ThemeMode=System.Windows.ThemeMode.System;
        base.OnStartup(e);
        var userSid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
        // Hold one writer for this per-user profile across all Windows logon sessions.
        mutex = new Mutex(true, ProfileWriterName(userSid), out var first);
        var pipeName="Switchboard-activate-"+userSid;
        if (!first) {try{using var pipe=new System.IO.Pipes.NamedPipeClientStream(".",pipeName,System.IO.Pipes.PipeDirection.Out);pipe.Connect(2000);pipe.Write(System.Text.Encoding.UTF8.GetBytes("show-settings"));}catch(System.IO.IOException){}catch(TimeoutException){}Shutdown();return;}

#if APP_UPGRADE_FIXTURE
        AppUpgradeFixture.Record("launch");
        updateTimer.Interval = TimeSpan.FromSeconds(3);
#endif
        _ = Task.Run(() => {
            AppUpdateTransfer.Reclaim(Settings.Root);
#if APP_UPGRADE_FIXTURE
            AppUpgradeFixture.Record("startup-sweep");
#endif
        });
        try { manager = new Manager(); } catch(Exception error) {System.Windows.MessageBox.Show(error.Message,"Switchboard needs attention");Shutdown();return;}
        async Task CheckUpdates() { if (manager.Settings.AutomaticAppChecks) { settings ??= new MainWindow(manager); await AppUpdates.Check(settings, manager, true); } }
        updateTimer.Tick += async (_, _) => await CheckUpdates(); updateTimer.Start();
        _ = Dispatcher.InvokeAsync(async () => { await Task.Delay(10000); await CheckUpdates(); });
        _=Task.Run(async()=>{while(!activationStop.IsCancellationRequested){try{using var pipe=new System.IO.Pipes.NamedPipeServerStream(pipeName,System.IO.Pipes.PipeDirection.In,1,System.IO.Pipes.PipeTransmissionMode.Byte,System.IO.Pipes.PipeOptions.Asynchronous|System.IO.Pipes.PipeOptions.CurrentUserOnly);await pipe.WaitForConnectionAsync(activationStop.Token);var bytes=new byte[32];var read=await pipe.ReadAsync(bytes,activationStop.Token);if(System.Text.Encoding.UTF8.GetString(bytes,0,read)=="show-settings")_ = Dispatcher.InvokeAsync(ShowSettings);}catch(OperationCanceledException){break;}catch(System.IO.IOException){}}});
        using var iconStream=GetResourceStream(new Uri("pack://application:,,,/Assets/AppIcon.ico"))!.Stream;
        var icon = new System.Drawing.Icon(iconStream);
        tray = new TrayPresentation(icon, () => Dispatcher.Invoke(manager.OpenConnections));
        var menu = tray.Menu;
        Forms.ToolStripItem Add(string title, Action action) => menu.Items.Add(title, null, (_, _) => Dispatcher.Invoke(action));
        Add("Settings…", ShowSettings);
        var sharingItem = Add("Public Sharing (Experimental)…", () => { ShowSettings(); settings!.FocusPublicSharing(); });
        sharingItem.AccessibleName = "Public Sharing (Experimental)";
        sharingItem.Available = manager.PublicSharing.Enabled;
        var openItem=Add("Open Switchboard", manager.Open);
        var startItem=Add("Start", async () => await StartFromTray());
        var stopItem=Add("Stop", async () => await manager.Stop());
        var restartItem=Add("Restart", async () => { if(await manager.Stop()) await StartFromTray(); });
        Add("Show Logs", manager.ShowLogs);
        Add("Quit Switchboard", async () => { if (await manager.Shutdown()) Shutdown(); });
        menu.Opening+=(_,_)=>{
            sharingItem.Available = manager.PublicSharing.Enabled;
            var oldImage = sharingItem.Image;
            sharingItem.Image = global::Switchboard.MainWindow.ExperimentalMenuIcon(menu.ForeColor);
            oldImage?.Dispose();
            openItem.Enabled=manager.ServerStarted;
            startItem.Enabled=!manager.Running&&!manager.Busy;
            stopItem.Enabled=manager.Running&&!manager.Busy;
            restartItem.Enabled=stopItem.Enabled;
        };
        tray.OnPrimaryClick(() => Dispatcher.Invoke(() => {
            if (manager.ServerStarted) manager.Open(); else ShowSettings();
        }));
        manager.Changed += () => Dispatcher.Invoke(() => {
            sharingItem.Available = manager.PublicSharing.Enabled;
            tray.Update(manager.ServerStatus,manager.Attention);
            settings?.Refresh();
        });
        tray.Update(manager.ServerStatus,manager.Attention);
        if (!manager.Settings.Configured || Maintenance.PendingRelocation(manager.Settings)!=null || e.Args.Contains("--show-settings")) ShowSettings();
#if APP_UPGRADE_FIXTURE
        void RecordRuntimeReady() {
            if (!manager.ServerStarted) return;
            manager.Changed -= RecordRuntimeReady;
            AppUpgradeFixture.Record("runtime-ready");
        }
        manager.Changed += RecordRuntimeReady;
#endif
        manager.PublicSharing.BeginRecovery();
        if (manager.Settings.Configured && manager.Settings.StartServer) _ = manager.Start();
    }
    private Task StartFromTray() => settings?.StartServer() ?? manager!.Start();
    private void ShowSettings() { settings ??= new MainWindow(manager!); settings.Refresh(); settings.Show(); settings.WindowState = WindowState.Normal; settings.Activate(); }
    protected override void OnExit(ExitEventArgs e) { activationStop.Cancel(); tray?.Dispose(); manager?.Dispose(); mutex?.Dispose(); base.OnExit(e); }
}
