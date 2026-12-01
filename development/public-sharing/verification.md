## Windows public sharing

Windows consumes the private IPC v2 contract at Switchboard core revision
`194a3069cfb7f1546f807a5ae37ab28e608e46aa`. Release this integration with a
compatible core and bridge. Older and mixed versions continue serving locally.

### Fixture checks

Run the portable IPC, HTTPS and provider fixtures with
`dotnet run --project tests/Sharing`. They exercise capability negotiation,
Stop fencing and acknowledgement, startup and replacement-instance checks,
proof and discovery failure, acknowledged and unconfirmed recovery suspension in both
modes, Cloudflare account/zone verification, remotely
managed exact-host rules and owned DNS cleanup.

On Windows, run
`dotnet run --project tests/Smoke/Smoke.csproj -- --sharing`. The smoke checks
cover the restored Stable identity, initial Public sharing controls at the
minimum window size, containing heading and keyboard focus, and disabled
Start/Copy with an unavailable runtime. They also check the read-only URL field,
selection after a simulated clipboard failure and Cancel as the destructive
dialog default. The x64 check downloads and verifies
the pinned helper, executes only `--version`, and verifies rejection and
cleanup after a bad digest. Windows CI runs these commands. Windows ARM64 keeps
Public sharing unavailable until the x64 helper has been qualified under
emulation on Windows 11.

At the pinned core revision, run the focused core fixture commands shown in
`development/public-sharing/contract-v2.md` in the core repository. The core
fixtures drive the production bridge and exercise mixed versions, local
readiness, retained-helper recovery, updater-priority Stop and Stable endpoint
metadata recovery.

### Native and provider acceptance

On interactive Windows x64, navigate from the tray, exercise forward and
reverse Tab, the Link type radio buttons, dialogs, confirmation and Escape,
copy feedback and live status announcements at minimum width and larger text.
Review Narrator output for the mode, status, token field and Copy controls.
Verify app restart, failed download, helper exit, pointer and keyboard Stop,
mode changes, and local password recovery during and after sharing.

With separate authorization for public exposure, test both connector modes and
an owned disposable Stable zone. Run Start/Stop, mode switching, opt-in
autostart, interrupted network recovery, Stable restart and regeneration, then
verify that the previous hostname stops serving Switchboard. Check all three
URLs, authentication, callback and MCP discovery, WebSockets and Stable
streaming. No Cloudflare account or public tunnel is needed by the fixture
checks.
