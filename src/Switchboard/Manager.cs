using System.Diagnostics;
using System.IO;
using System.Text.Json;
namespace Switchboard;
public sealed class Manager : IDisposable {
    public Settings Settings { get; private set; }
    readonly Action<Settings> saveSettings;
    public string Status { get; private set; } = "Not running";
    public string? Error { get; private set; }
    public int? OwnedSupervisorId => Running ? child!.Id : null;
    public bool Running => child is { HasExited: false };
    public Guid Session { get; private set; } = Guid.NewGuid();
    public bool Busy { get; private set; }
    public bool CanCancelInstallation {get;private set;}
    public string UpdateState {get;private set;}="";
    public string RuntimeVersion {get {try {var pointer=Path.Combine(Settings.StatePath,"current.json");var runtime=File.Exists(pointer)?JsonDocument.Parse(File.ReadAllText(pointer)).RootElement.GetProperty("release").GetString():Settings.RuntimePath;return JsonDocument.Parse(File.ReadAllText(Path.Combine(runtime!,"runtime.json"))).RootElement.GetProperty("version").GetString()!;}catch{return "Not installed";}}}
    public int Attention { get; private set; }
    private long lastStatus;
    internal string ServerStatus => Error != null ? "Needs attention" :
        !Running && !Busy && !Settings.Configured ? "Setup required" : Status;
    internal string? AccountStatus => AccountReady ? "Account ready" :
        NeedsAccountSetup ? "Finish account setup" : null;
    public bool AccountReady { get; private set; }
    internal bool NeedsAccountSetup { get; private set; }
    internal bool ServerStarted => Running && Status == "Running on this PC" && !stopping;
    public event Action? Changed;
    public void ApplySettings(Settings value, bool copyFolders = false) {
        var source = Settings;
        var foldersChanged = !Maintenance.Same(source.DataPath,value.DataPath) || !Maintenance.Same(source.StatePath,value.StatePath);
        if (foldersChanged) {
            if (Running || Busy) throw new Exception("Stop Switchboard before changing folders.");
            Maintenance.Relocate(source,value,copyFolders,selected=>{saveSettings(selected);Settings=selected;});
            Error = null;
        } else {
            saveSettings(value); Settings = value;
        }
        Notify();
    }
    public CancellationTokenSource? Installation { get; private set; }
    internal Func<Settings, Action<string>, CancellationToken, Task<string>>? RuntimeInstallation { get; set; }
    internal Action? BeforeRuntimeRestart { get; set; }
    internal Action<Process>? ServingRuntimeAcknowledged { get; set; }
    private Process? child;
    private Task? reader;
    internal SharingPipe Sharing { get; }
    internal PublicSharing PublicSharing { get; }
    internal SharingProcess? SharingProcessIdentity() {
        if (!ServerStarted) return null;
        SharingProcess? serving = null;
        foreach (var pid in WindowsTcpListeners.Owners(Settings.Host, Settings.Port).Distinct()) {
            if (child?.Id == pid) continue;
            Process process;
            try { process = Process.GetProcessById(pid); }
            catch (ArgumentException) { continue; }
            using (process) {
                if (process.HasExited || !job.Owns(process)) continue;
                if (serving != null) return null;
                serving = SharingProcess.Capture(process);
            }
        }
        return serving;
    }
    private string? observedCore;
    internal bool CoreReplacementConfirmed(string owner) => observedCore != null && observedCore != owner;
    private readonly SemaphoreSlim commands = new(1);
    private readonly System.Windows.Threading.DispatcherTimer poll = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool stopping;
    private bool servingNeedsFinalization;
    private TaskCompletionSource<JsonElement>? account;
    private string? accountId;
    private Job job = new();
    private bool disposed;
    public Action<string> AccountBrowserOpener { get; set; } = OpenUrl;
    public Manager(Settings? settings=null) : this(settings,value=>value.Save()) {}
    internal Manager(Settings? settings, Action<Settings> saveSettings, string? preferenceFolder = null,
        Func<SharingProcess, bool>? inspectProvisionalExit = null) {
        Settings=settings??global::Switchboard.Settings.Load();
        this.saveSettings=saveSettings;
        Sharing = new SharingPipe(SendSharing);
        PublicSharing = new PublicSharing(this, preferenceFolder ?? global::Switchboard.Settings.Root, inspectProvisionalExit);
        Maintenance.RecoverCommittedRelocation(Settings);
        try { RecoverPendingSelection(); }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException) {
            Error = error.Message;
        }
        if (File.Exists(Path.Combine(Settings.StatePath, RuntimeRetention.RetryFile)) &&
            !File.Exists(Path.Combine(Settings.StatePath, RuntimeSelection.Journal)) &&
            !File.Exists(Path.Combine(Settings.StatePath, Maintenance.RelocationFile))) {
            try { WithRuntimeLeases(Settings, () => { RuntimeRetention.Resume(Settings.StatePath); return true; }); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException) {
                RuntimeRetention.Report(Settings.StatePath, error);
            }
        }
        poll.Tick += async (_, _) => {
            if (!ServerStarted) return;
            if (lastStatus != 0 && Environment.TickCount64 - lastStatus > 8000) {
                ClearAccountStatus();
                Notify();
            }
            try { await Send(new { action = "status" }); _ = PublicSharing.Health(); }
            catch (IOException) { ClearAccountStatus(); Notify(); }
        };
    }
    private bool RecoverPendingSelection() {
        if (!Path.Exists(Path.Combine(Settings.StatePath, RuntimeSelection.Journal)) ||
            File.Exists(Path.Combine(Settings.StatePath, Maintenance.RelocationFile))) return false;
        using var controller = RuntimeInstaller.Lease(Path.Combine(Settings.StatePath, "controller-lease.db"));
        if (RuntimeSelection.ReadPending(Settings) is not { } pending) return false;
        RuntimeSelection.EnsureData(Settings);
        using var server = RuntimeInstaller.Lease(Path.Combine(Settings.DataPath, ".server-lease.db"));
        pending.Settings.Validate();
        RuntimeSelection.Select(Settings, pending, saveSettings);
        Settings = pending.Settings;
        return true;
    }

    private void ClearAccountStatus() {
        Sharing.Reset();
        PublicSharing.PipeLost(disposed || !Running);
        lastStatus=0;
        Attention=0;
        AccountReady=false;
        NeedsAccountSetup=false;
    }
    public void Notify() => Changed?.Invoke();
    public static void OpenUrl(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    public void ShowLogs() { global::Switchboard.Settings.PrivateFolder(Settings.StatePath);OpenUrl(Settings.StatePath); }
    public void Open() { if (ServerStarted) OpenUrl(Settings.BrowserUrl); }
    internal Action<string> ConnectionsBrowserOpener { get; set; } = OpenUrl;
    internal void OpenConnections() {
        if (ServerStarted && Attention > 0) ConnectionsBrowserOpener(Settings.BrowserUrl.TrimEnd('/')+"/connections");
    }
    public async Task Start() {
        if (Busy || Running) return;
        await Work(async () => {
            if (Settings.RuntimePath == null && !RecoverPendingSelection()) await InstallCore();
            await Launch();
        });
    }
    internal Task InstallAndStart() => Work(async () => {
        if (Running && !await Stop()) return;
        await InstallCore();
        await Launch();
    });
    private async Task Launch() {
        Maintenance.RecoverCommittedRelocation(Settings);
        if (File.Exists(Path.Combine(Settings.StatePath,Maintenance.RelocationFile))) throw new Exception("A folder move is pending. Retry Save Changes with the same destination folders before starting the server.");
        Settings.Validate();
        var needsConfirmation = RecoverPendingSelection();
        RuntimeSelection.EnsureData(Settings);
        global::Switchboard.Settings.PrivateFolder(Settings.StatePath);
        // Reclaim a connector token left by a previous owner crash where possible.
        // Sharing retries cleanup before launching; local startup remains available.
        try { PublicSharing.ReclaimConnectorFiles(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        var serverEnvironment = GithubApi.ServerEnvironment(Settings, new GithubTokenStore().Read());
        var runtime = PreviewLifecycle.SelectedRuntime(Settings) ?? throw new InvalidOperationException("Install a runtime first.");
        var start = new ProcessStartInfo(Path.Combine(runtime, "bin", "node.exe")) { WorkingDirectory = runtime, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("--disable-warning=ExperimentalWarning"); start.ArgumentList.Add("updater/desktop.ts");
        start.Environment.Remove("SWITCHBOARD_PLUGIN_INSTALL_GITHUB_TOKEN");
        start.Environment.Remove("NODE_OPTIONS"); start.Environment.Remove("NODE_PATH");
        Session = Guid.NewGuid();
        observedCore = null;
        ClearAccountStatus();
        Status = "Starting…";
        child = Process.Start(start) ?? throw new Exception("Could not start Switchboard.");
        job.Attach(child);
        // Never forward raw stderr, IPC payloads or setup links into logs.
        _ = child.StandardError.ReadToEndAsync();
        var request = new { action = "start", settings = new { instance = "local-manager", mode = "runtime", runtimePreviewLifecycle = true, dataDir = Settings.DataPath, stateDir = Settings.StatePath, initialRelease = runtime, appUrl = Settings.ControlUrl, env = serverEnvironment } };
        reader = Read(child, request, runtime, needsConfirmation);
        await Send(request);
        poll.Start();
    }
    private async Task Read(Process process, object startRequest, string runtime, bool needsConfirmation) {
        var awaitingLease = false;
        RuntimeSelection.ConfirmationStamp? restartStamp = null;
        RuntimeSelection.ConfirmationStamp? servingStamp = null;
        try { while (await process.StandardOutput.ReadLineAsync() is { } line) {
            if (line.Length > 1024 * 1024) throw new Exception("Invalid manager response.");
            var before=(Status,AccountReady,NeedsAccountSetup,Attention,Error,UpdateState);
            using var document = JsonDocument.Parse(line);
            var m = document.RootElement;
            var sharingChanged = false;
            switch (m.GetProperty("event").GetString()) {
                case "started":
                    if (disposed || stopping || Status=="Stopping…" || process.HasExited) break;
                    if (needsConfirmation && restartStamp == null) {
                        if (awaitingLease) break;
                        // Older supervisors acknowledge bootstrap while holding the lease.
                        // Check the rollback snapshot under both leases before the serving start.
                        awaitingLease = true;
                        await Send(new { action = "stop" });
                        break;
                    }
                    if (needsConfirmation) {
                        // This acknowledgement proves readiness, but the supervisor still owns
                        // the lease. Legacy supervisors finalize only after a clean stop.
                        servingStamp = restartStamp;
                        servingNeedsFinalization = true;
                        needsConfirmation = false;
                        ServingRuntimeAcknowledged?.Invoke(process);
                    }
                    Status = "Running on this PC";
                    NeedsAccountSetup = m.TryGetProperty("setupUrl", out var setup) && setup.ValueKind == JsonValueKind.String;
                    if (NeedsAccountSetup) AccountBrowserOpener(setup.GetString()!);
                    await Send(new { action = "status" });
                    break;
                case "status":
                    UpdateState=m.TryGetProperty("job",out var jobState)&&jobState.ValueKind==JsonValueKind.Object&&jobState.TryGetProperty("state",out var jobPhase)?jobPhase.GetString()??"":"";
                    if (!ServerStarted) break;
                    observedCore = SharingPipe.ReadString(SharingPipe.Field(m, "sharing"), "instance") ?? observedCore;
                    sharingChanged = Sharing.AcceptStatus(m);
                    if (m.TryGetProperty("ready", out var ready) && ready.ValueKind is JsonValueKind.True or JsonValueKind.False) {
                        lastStatus=Environment.TickCount64;
                        AccountReady = ready.GetBoolean();
                        NeedsAccountSetup = !AccountReady;
                        Attention = AccountReady && m.TryGetProperty("attention", out var attention) &&
                            attention.ValueKind == JsonValueKind.Number && attention.TryGetInt32(out var count) ? Math.Max(0,count) : 0;
                    } else ClearAccountStatus();
                    PublicSharing.Observe(m);
                    break;
                case "server-failed":
                    servingStamp = null;
                    if (stopping && servingNeedsFinalization) await Send(new { action = "quit" });
                    servingNeedsFinalization = false;
                    ClearAccountStatus();
                    PublicSharing.PipeLost(true);
                    Status = "Not running";
                    Error = "The server stopped repeatedly. Check the logs before starting it again.";
                    break;
                case "stopped":
                    if (awaitingLease && !stopping) {
                        awaitingLease = false;
                        try {
                            restartStamp = await Task.Run(() => WithRuntimeLeases(Settings,
                                () => RuntimeSelection.CaptureConfirmation(Settings, runtime)));
                            BeforeRuntimeRestart?.Invoke();
                        } catch (Exception error) {
                            Error = error.Message;
                            Status = "Stopping…";
                            await Send(new { action = "quit" });
                            break;
                        }
                        if (stopping || disposed) break;
                        await Send(startRequest);
                    } else {
                        if (stopping && servingStamp is { } confirmedStartup) {
                            servingStamp = null;
                            var settings = Settings;
                            try {
                                await Task.Run(() => WithRuntimeLeases(settings, () => {
                                    RuntimeSelection.Confirm(settings, runtime, confirmedStartup);
                                    return true;
                                }));
                            } catch (Exception error) {
                                RuntimeRetention.Report(settings.StatePath, error);
                            }
                            servingNeedsFinalization = false;
                            await Send(new { action = "quit" });
                        }
                        ClearAccountStatus();
                        PublicSharing.PipeLost(true);
                        Status = "Not running";
                    }
                    break;
                case "sharing-result":
                    sharingChanged = Sharing.AcceptResult(m);
                    if (sharingChanged) PublicSharing.PipeLost(false);
                    break;
                case "account-result": if (m.GetProperty("requestId").GetString() == accountId) account?.TrySetResult(m.Clone()); break;
                case "error":
                    if (stopping && servingNeedsFinalization) {
                        servingStamp = null;
                        servingNeedsFinalization = false;
                        await Send(new { action = "quit" });
                    }
                    ClearAccountStatus();
                    Error = "The action could not complete. Check folders, port and the recovery journal.";
                    if (Status == "Starting…") {
                        Status = "Stopping…";
                        await Send(new { action = "quit" });
                    }
                    break;
            }
            if(sharingChanged || before!=(Status,AccountReady,NeedsAccountSetup,Attention,Error,UpdateState))Notify();
        } } catch { Error = "The local manager disconnected. Stop and inspect the recovery journal."; }
        finally { ClearAccountStatus(); PublicSharing.PipeLost(true); poll.Stop(); if(ReferenceEquals(child,process)){servingNeedsFinalization=false;job.Dispose();if(!disposed)job=new Job();}Status = "Not running"; Notify(); }
    }
    private static T WithRuntimeLeases<T>(Settings settings, Func<T> action) {
        using var controller = RuntimeInstaller.Lease(Path.Combine(settings.StatePath, "controller-lease.db"));
        RuntimeSelection.EnsureData(settings);
        using var server = RuntimeInstaller.Lease(Path.Combine(settings.DataPath, ".server-lease.db"));
        return action();
    }

    private async Task SendSharing(object message, CancellationToken cancellation) {
        var owner = child;
        var session = Session;
        await commands.WaitAsync(cancellation);
        try {
            cancellation.ThrowIfCancellationRequested();
            if (Session != session || !ReferenceEquals(child, owner) || owner is not { HasExited: false } || !ServerStarted)
                throw new IOException("The local manager pipe is unavailable.");
            await owner.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message));
            await owner.StandardInput.FlushAsync();
        } finally {
            commands.Release();
        }
    }

    private async Task Send(object message) {
        await commands.WaitAsync(); try { if (child is { HasExited: false }) { await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message)); await child.StandardInput.FlushAsync(); } } finally { commands.Release(); }
    }
    public async Task<bool> Stop() {
        if (!Running) return true;
        if (stopping) return false;
        stopping=true;
        Session = Guid.NewGuid();
        Status = "Stopping…";
        ClearAccountStatus();
        Notify();
        try {
            // Keep the supervisor pipe open until Settings receives the stop acknowledgement.
            await Send(new { action = servingNeedsFinalization ? "stop" : "quit" });
            await child!.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(5));if(reader!=null)await reader; poll.Stop(); child.Dispose(); child = null; Status = "Not running"; Notify(); return true; }
        catch { Error = "Switchboard is still finishing an operation. Wait and retry."; Notify(); return false; }
        finally { stopping=false; }
    }
    public Task CancelServerUpdate()=>Send(new {action="cancel"});
    public Task<JsonElement> Account(string action) {
        if(action is not ("account-users" or "account-setup"))throw new Exception("This account action requires fresh Windows verification.");
        return AccountAction(action);
    }
    public async Task<JsonElement> RecoverAccount(string userId,IntPtr owner,Func<bool> visible) {
        var session=Session;JsonElement result=default;
        await RecoveryAuthorization.Run(async()=>{
            var available=await Windows.Security.Credentials.UI.UserConsentVerifier.CheckAvailabilityAsync();
            if(available!=Windows.Security.Credentials.UI.UserConsentVerifierAvailability.Available)throw new Exception("Windows verification is unavailable. Set up Windows Hello/PIN in Windows Settings, then retry.");
            return await Windows.Security.Credentials.UI.UserConsentVerifierInterop.RequestVerificationForWindowAsync(owner,"Recover a Switchboard password on this PC.")==Windows.Security.Credentials.UI.UserConsentVerificationResult.Verified;
        },()=>visible()&&session==Session&&ServerStarted&&!Busy,async()=>result=await AccountAction("account-recovery",userId));
        return result;
    }
    private async Task<JsonElement> AccountAction(string action, string? userId = null) {
        if (account != null) throw new Exception("An account action is already in progress.");
        var pending = account = new(TaskCreationOptions.RunContinuationsAsynchronously); accountId = Guid.NewGuid().ToString();
        try { await Send(new { action, requestId = accountId, userId }); var result = await pending.Task.WaitAsync(TimeSpan.FromSeconds(35)); if (result.TryGetProperty("error", out _)) throw new Exception("Update Switchboard or retry when it is idle."); return result; }
        finally { account = null; accountId = null; }
    }
    private Task currentWork=Task.CompletedTask;
    public Task Work(Func<Task> action) { if(Busy)return Task.CompletedTask;return currentWork=RunWork(action); }
    public async Task<bool> Shutdown() {
        if (Busy) { Installation?.Cancel(); await currentWork; }
        if (!await Stop()) return false;
        if (PublicSharing.ShutdownPending) await PublicSharing.RetryShutdown();
        if (!PublicSharing.ShutdownPending && !await PublicSharing.Stop()) return true;
        PublicSharing.FinishSession();
        return true;
    }
    private async Task RunWork(Func<Task> action) { if (Busy) return; Busy = true; Error = null; Notify(); try { await action(); } catch (Exception e) { Error = e.Message; if(!Running)Status="Not running"; } finally { Busy = false; Notify(); } }
    private async Task InstallCore() {
        if (File.Exists(Path.Combine(Settings.StatePath,Maintenance.RelocationFile))) throw new Exception("A folder move is pending. Retry Save Changes with the same destination folders before installing a runtime.");
        Installation = new CancellationTokenSource();CanCancelInstallation=true;
        var install = RuntimeInstallation;
        void Progress(string text) {
            Status = text;
            if (text == "Finishing installation…") CanCancelInstallation = false;
            Notify();
        }
        string path;
        try {
            path = await Task.Run(() => install == null
                ? RuntimeInstaller.Install(Settings, Progress, Installation.Token, saveSettings)
                : install(Settings, Progress, Installation.Token));
        }
        catch { Status = "Not running"; throw; }
        finally { Installation.Dispose(); Installation = null;CanCancelInstallation=false; }
        Settings.RuntimePath = path;
        Settings.Configured = true;
        if (install != null) saveSettings(Settings);
        Status = "Not running";
    }
    public void Dispose() { disposed=true;Sharing.Reset();PublicSharing.PipeLost(true);poll.Stop(); job.Dispose(); child?.Dispose(); }
}
