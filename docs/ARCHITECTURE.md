# AeroUS — Architecture & Solution Structure

## 1. Architecture Diagram

```mermaid
flowchart TB
    subgraph WindowsOS["Windows 10/11 (x64)"]
        App["AeroUS.App (.NET 8, WPF-UI)<br/>360x520 Dark/Mica | Mutex | System Tray"]
        Events["OS Lifecycle Listeners<br/>NetworkAddressChanged & PowerModeChanged"]
        Core["AeroUS.Core (.NET 8 Class Library)<br/>ConfigValidator | ClashApiClient | HealthWatchdog"]
        Job["Windows Job Object<br/>(KILL_ON_JOB_CLOSE)"]
        SingBox["sing-box.exe (v1.12.x)"]
        Wintun["wintun.dll (v0.14.1)<br/>TUN 172.19.0.1/30 (IPv4 Only)"]
    end

    subgraph Routing["sing-box Routing & End-to-End Chaining"]
        Sniff["Rule Actions: sniff + hijack-dns"]
        Direct["Direct Bypass<br/>Private IPs, Server IPs, geosite-ir.srs, geoip-ir.srs"]
        URLTest["us-auto (urltest: generate_204)"]
        DirectUS["Direct US Paths<br/>VLESS+Reality / Hysteria2"]
        ExitUS["us-relayed-exit<br/>(detour -> ir-bridge-ws)"]
        Bridge["ir-bridge-ws<br/>(TLS + fragment + record_fragment)"]
        StaticUS["Dedicated Static US IP Server"]
    end

    App --> Core
    Events --> App
    Core -->|"Start / Attach"| Job
    Job -->|"Owns Process"| SingBox
    Core <-->|"HTTP/WS 127.0.0.1:DynamicPort<br/>Bearer RandomSecret"| SingBox
    Wintun <-->|"Packets"| SingBox
    SingBox --> Sniff
    Sniff --> Direct
    Sniff --> URLTest
    URLTest --> DirectUS
    URLTest --> ExitUS
    ExitUS -->|"Reverse Detour"| Bridge
    DirectUS --> StaticUS
    Bridge --> StaticUS
```

## 2. Solution Structure (.NET 8, CI/CD Compatible)

```text
AeroUS/
├── .github/
│   └── workflows/
│       ├── ci.yml
│       └── build-portable.yml
├── .gitignore
├── AeroUS.sln
├── profile.example.json                 # Single canonical template at repository root
├── docs/
│   ├── PRD.md
│   ├── ARCHITECTURE.md
│   └── PLAYBOOK.md
├── scripts/
│   └── fetch-deps.ps1                   # Downloads dependencies to core/, rules/, and licenses/
├── licenses/                            # Populated by fetch-deps.ps1 with upstream notices
│   ├── sing-box/LICENSE
│   ├── wintun/LICENSE.txt
│   ├── geosite-ir/LICENSE
│   └── geoip-ir/LICENSE
├── src/
│   ├── AeroUS.Core/
│   │   ├── AeroUS.Core.csproj           # <TargetFramework>net8.0</TargetFramework>
│   │   ├── Abstractions/
│   │   │   ├── IClashApiClient.cs
│   │   │   ├── IClashApiClientFactory.cs
│   │   │   ├── IProcessRunner.cs
│   │   │   ├── ProcessExitedEventArgs.cs
│   │   │   ├── INetworkMonitor.cs
│   │   │   └── IWebSocketConnector.cs
│   │   ├── Config/
│   │   │   ├── ProfileValidationResult.cs
│   │   │   ├── ProfileValidator.cs
│   │   │   └── RuntimeConfigBuilder.cs
│   │   ├── Clash/
│   │   │   ├── ClashApiClient.cs
│   │   │   ├── ClashApiClientFactory.cs
│   │   │   └── ClientWebSocketConnector.cs
│   │   └── Engine/
│   │       ├── ClashApiCredentials.cs
│   │       ├── ClashApiPortConflictException.cs
│   │       ├── PortAllocator.cs
│   │       ├── VpnConnectionState.cs
│   │       └── VpnEngineService.cs
│   └── AeroUS.App/
│       ├── AeroUS.App.csproj            # net8.0-windows, WPF + Windows Forms, EnableWindowsTargeting=true
│       ├── app.manifest                 # requireAdministrator for Wintun
│       ├── App.xaml / App.xaml.cs       # Named Mutex + activation IPC; owns tray/profile startup
│       ├── MainWindow.xaml / .xaml.cs   # 360x520 dark Mica shell; setup/validation notice panel
│       ├── TrayIconManager.cs           # State-colored NotifyIcon + Connect/Disconnect/Exit menu
│       ├── Configuration/
│       │   └── ProfileStartupService.cs # Ensures example profile and validates user profile
│       └── Platform/
│           ├── WindowsJobObject.cs
│           └── WindowsLifecycleMonitor.cs
└── tests/
    └── AeroUS.Tests/
        ├── AeroUS.Tests.csproj          # <TargetFramework>net8.0</TargetFramework>
        ├── SmokeTests.cs
        ├── Config/
        │   ├── ProfileValidatorTests.cs
        │   └── RuntimeConfigBuilderTests.cs
        ├── Clash/
        │   └── ClashApiClientTests.cs
        └── Engine/
            ├── PortAllocatorTests.cs
            └── VpnEngineServiceTests.cs
```
