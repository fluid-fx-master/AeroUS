# AeroUS — AI Agent Execution Playbook

## Global Guardrails (Mandatory)
- NEVER commit `sing-box.exe`, `wintun.dll`, `*.srs`, `cache.db`, runtime-generated configs, or real `profile.json` to Git.
- ALWAYS keep `<EnableWindowsTargeting>true</EnableWindowsTargeting>` in `src/AeroUS.App/AeroUS.App.csproj`.
- ALWAYS keep `AeroUS.Core` and `AeroUS.Tests` on `net8.0` (no Windows-only TFM) so Linux CI runs unit tests cleanly.
- Do NOT use deprecated `sing-box` fields (`inet4_address`, inbound `sniff`, `block`/`dns` outbounds, legacy `dns.servers[].address`).
- Verify EVERY phase by running `dotnet build AeroUS.sln` and `dotnet test AeroUS.sln` before moving to the next phase.
- In this workspace, NEVER execute `scripts/fetch-deps.ps1`; create or update the script as code only.
- Immediately after EVERY `dotnet build` or `dotnet test`, run `dotnet clean AeroUS.sln`, then `find . -type d \( -name "bin" -o -name "obj" \) -exec rm -rf {} +` before continuing. Keep generated workspace data under 5 MB.
- Keep NuGet restore packages outside snapshot-included paths; in this environment set `NUGET_PACKAGES` to a directory under `$HOME/.cache/` so `~/.nuget/packages` does not inflate the workspace snapshot.

## Phase 0: Repository Hygiene & Dependencies Script
- [x] **T0.1** Create `.gitignore` ignoring `bin/`, `obj/`, `core/sing-box.exe`, `core/wintun.dll`, all `*.srs` (including `rules/*.srs`), `profile.json`, `profile.runtime.json`, and `cache.db`.
- [x] **T0.2** Create `scripts/fetch-deps.ps1` downloading the latest stable `sing-box` `v1.12.x` windows-amd64 release via the GitHub Releases API, Wintun `0.14.1` amd64, and the Iran `.srs` rule sets into `core/` and `rules/`. `geoip-ir.srs` is from `SagerNet/sing-geoip`; with user approval, `geosite-ir.srs` is from `Chocolate4U/Iran-sing-box-rules` because `SagerNet/sing-geosite` does not publish that file. The script also preserves upstream license files under `licenses/`.
- [x] **T0.3** Keep `profile.example.json` at the repository root using the valid `sing-box v1.12+` schema with RFC 5737 documentation IPs (`203.0.113.1`) and valid placeholder `clash_api` defaults.

## Phase 1: Solution Skeleton & CI Pipeline
- [x] **T1.1** Initialize `AeroUS.sln`, `src/AeroUS.Core/AeroUS.Core.csproj` (`net8.0`), `src/AeroUS.App/AeroUS.App.csproj` (`net8.0-windows`, `UseWPF=true`, `EnableWindowsTargeting=true`, `WPF-UI`), and `tests/AeroUS.Tests/AeroUS.Tests.csproj` (`net8.0`, `xUnit`, `NSubstitute`).
  - Configure `AeroUS.App.csproj` to copy runtime dependencies and distribution notices into the build output directory (`bin/...`) when present (so local Windows builds work without breaking Linux CI when generated `core/`, `rules/`, or `licenses/` directories are absent):
    - `<None Include="..\..\core\**" LinkBase="core" CopyToOutputDirectory="PreserveNewest" Condition="Exists('..\..\core')" />`
    - `<None Include="..\..\rules\**" LinkBase="rules" CopyToOutputDirectory="PreserveNewest" Condition="Exists('..\..\rules')" />`
    - `<None Include="..\..\licenses\**" LinkBase="licenses" CopyToOutputDirectory="PreserveNewest" Condition="Exists('..\..\licenses')" />`
    - `<None Include="..\..\profile.example.json" CopyToOutputDirectory="PreserveNewest" Condition="Exists('..\..\profile.example.json')" />`
- [x] **T1.2** Create `.github/workflows/ci.yml` running `dotnet restore`, `dotnet build --no-restore`, and `dotnet test --no-build` on `ubuntu-latest`.
- **Gate 1 — PASSED:** `dotnet restore` succeeded; `dotnet build AeroUS.sln` succeeded with zero warnings/errors; `dotnet test AeroUS.sln` passed all 31 tests on Linux.

## Phase 2: AeroUS.Core (Config, Clash API & Engine)
- [x] **T2.1** Implement `PortAllocator` (ephemeral free loopback TCP port + 256-bit cryptographic URL-safe bearer secret) and `ProfileValidator` (validates JSON syntax, the `us-auto` `urltest` group, a `tun` inbound, and existing local binary `geosite-ir.srs` / `geoip-ir.srs` paths relative to the engine base directory). Add unit tests for valid and invalid profiles, rule-file resolution, free-port binding, and fresh secrets.
- [x] **T2.2** Implement `RuntimeConfigBuilder` using `System.Text.Json.Nodes.JsonNode` (DOM manipulation, NOT string replacement) to inject `127.0.0.1:<DynamicPort>` and `secret` into `experimental.clash_api`, and automatically extract all outbound `server` hostnames/IPs (skipping `urltest`/`direct` outbounds and deduplicating) into `route.rules` (`domain` or `ip_cidr` -> `direct`) to guarantee zero routing loops. Direct rules preserve initial `sniff` / `hijack-dns` actions, are idempotent, are promoted ahead of conflicting earlier routes, and do not treat conditional direct rules as unconditional exceptions.
- [x] **T2.3** Implement `ClashApiClient` (`GET /proxies/us-auto`, `GET /proxies/us-auto/delay`, WebSocket `/traffic`) with `Authorization: Bearer <secret>`; use the generate_204 delay probe and an injectable WebSocket connector.
- [x] **T2.4** Implement `VpnEngineService` using `IProcessRunner` and `INetworkMonitor` abstractions to manage state (`Disconnected`, `Connecting`, `Connected`), silent failover, and re-test triggers. Keep sing-box/urltest and the TUN running on a failed network re-test; bound re-test duration, report process exits by process-instance ID, retry cleanup when termination fails, and retry an explicit Clash API port conflict with fresh credentials.
- [x] **T2.5** Write unit tests in `AeroUS.Tests` for all Phase 2 components using mocks/fakes (31 tests; no external network or driver dependency).
- **Gate 2 — PASSED:** `dotnet build AeroUS.sln` succeeded with zero warnings/errors; all 31 `AeroUS.Tests` passed on Linux with no external network or driver dependency.

## Phase 3: Windows Platform Integration & Elevation (`AeroUS.App/Platform`)
- [x] **T3.1** Add `src/AeroUS.App/app.manifest` configured with `<requestedExecutionLevel level="requireAdministrator" uiAccess="false" />` and reference `<ApplicationManifest>app.manifest</ApplicationManifest>` in `AeroUS.App.csproj` so `wintun.dll` can create the virtual TUN adapter without access denied errors.
- [x] **T3.2** Implement `WindowsJobObject` via P/Invoke (`CreateJobObjectW`, `SetInformationJobObject` with `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`, `AssignProcessToJobObject`) implementing `IProcessRunner`.
- [x] **T3.3** Implement `WindowsLifecycleMonitor` hooking `NetworkChange.NetworkAddressChanged` and `SystemEvents.PowerModeChanged` (debounced) to trigger `VpnEngineService` re-evaluation.
- **Gate 3 — PASSED:** `dotnet build AeroUS.sln` succeeded on Linux with zero warnings/errors (`EnableWindowsTargeting=true`); `dotnet test AeroUS.sln` passed all 31 tests.

## Phase 4: Minimalist WPF-UI Shell & Tray (`AeroUS.App`)
- [x] **T4.1** Implement `Named Mutex` single-instance guard in `App.xaml.cs` with IPC/window activation so launching a second instance restores the existing window from Tray.
- [x] **T4.2** Build `MainWindow.xaml` (`360x520`, borderless, dark Mica/Acrylic, minimize-to-tray & close-to-tray) with only 3 sections: Header (`US • Static IP` + click-to-reveal masked IP), Center Action (animated status ring), Footer Telemetry (download/upload speed + ping `ms`).
- [x] **T4.3** Implement `TrayIconManager` with `Connect`, `Disconnect`, `Exit` context menu and state-colored icon.
- [x] **T4.4** Ensure `profile.example.json` is available in `AppContext.BaseDirectory` on first launch when `profile.json` is missing; validate an existing user profile and show human-readable setup/validation errors in the UI without crashing.
- **Gate 4:** Full `dotnet build` and `dotnet test` pass in CI; ready for manual Windows 10/11 verification with `fetch-deps.ps1`.
