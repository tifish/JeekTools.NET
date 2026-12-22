# JeekTools.NET

English | [简体中文](README.zh.md)

Native AOT-friendly modular .NET utility libraries shared across desktop, sync, MCP, and agent host applications.

## Modules (`src/`)

| Project | TFM | Dependencies | Purpose |
|---|---|---|---|
| `JeekTools.Core` | `net10.0` | None | `AppPaths`, `SettingsStorage`, `ConfigDirectoryWatcher`, `JsonSettingsFile`, `SharedDataFile`, `Hash`, `TabFile`, `FastObservableCollection`, `HttpClientExtensions`, `StreamExtensions`, `EnumerableExtension`, `AsyncHelper` |
| `JeekTools.Logging` | `net10.0` | `Core`, `ZLogger` | `LogManager` (rolling plain-text logs, hot reload, auto retention purge) |
| `JeekTools.Windows` | `net10.0-windows` | `Core`, `Logging` | `SingleInstance`, `Admin`, `Executor`, `ShellLinkHelper`, `WindowHelper`, `UserActivityDetector`, `Disk`, `JunctionPoint`, `LockFile`, `EnvironmentHelper` |
| `JeekTools.Mcp` | `net10.0-windows` | `Core`, `Logging` | `McpProtocol`, `McpApplicationIdentity`, `McpHost`, `McpPipeServer`, `ObjectGraph` |
| `JeekTools.Mcp.Adapter` | `net10.0-windows` | `Mcp` | `McpStdioAdapter`, `McpAdapterInstaller`, `McpAdapterRegistry`, `McpAdapterOptions` |
| `JeekTools.Sync` | `net10.0` | None | Syncthing-compatible `FileSyncEngine`, `SyncDirectoryWatcher`, `SyncUploadStore`, `SyncFileTrash`, `StIgnoreMatcher`, `MeshTrust`, `MeshChallengeStore`, `LanDiscoveryBeacon` (`probe` + `discover`), `LanPairingManager`, `LanNetworkGuard`, `SelfSignedTlsCertificate`, `TlsPinning` |
| `JeekTools.Update` | `net10.0` | None | `AppUpdateClient`, `ManifestClient`, `PackageDownloader`, `SourceSpeedSelector`, `SelfUpdateApplier`, `UpdateVersion` |
| `JeekTools.Update.Companion` | `net10.0` | `Update`, `QrCodeGenerator` | `CompanionDownloadResolver`, `CompanionPackageSync` |
| `JeekTools.Agents` | `net10.0` | `YamlDotNet` | Agent catalog/runtime/session controller, `McpConfigManager`, `McpConfigCatalog`, `AnsiTextStripper`, `RecentOutputBuffer` |
| `JeekTools.Agents.Windows` | `net10.0-windows` | `Agents` | `ConPtySession`, `WindowsAgents`, `WindowsAgentLauncher`, `AgentCliLocator`, `AgentCliInstaller`, `T3CodeDesktop` |

## Release Tools (`tools/release/`)

- `tools/release/scripts/write-update-manifest.py`
- `tools/release/scripts/sync-cnb-release.py`
- `tools/release/templates/desktop-release.yml`
- `tools/release/templates/multi-platform-release.yml`

## Build & Test

```bash
dotnet test JeekTools.NET.sln
```

## License

[MIT](LICENSE)
