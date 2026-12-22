# JeekTools.NET

[English](README.md) | 简体中文

面向桌面应用、局域网同步、MCP 与 Agent 宿主的模块化 .NET 公共基础库，全面兼容 Native AOT。

## 模块列表（`src/`）

| 工程 | 目标框架 | 依赖 | 说明 |
|---|---|---|---|
| `JeekTools.Core` | `net10.0` | 无 | `AppPaths`、`SettingsStorage`、`ConfigDirectoryWatcher`、`JsonSettingsFile`、`SharedDataFile`、`Hash`、`TabFile`、`FastObservableCollection`、`HttpClientExtensions`、`StreamExtensions`、`EnumerableExtension`、`AsyncHelper` |
| `JeekTools.Logging` | `net10.0` | `Core`、`ZLogger` | `LogManager`（滚动纯文本日志、热重载、自动过期清理） |
| `JeekTools.Windows` | `net10.0-windows` | `Core`、`Logging` | `SingleInstance`、`Admin`、`Executor`、`ShellLinkHelper`、`WindowHelper`、`UserActivityDetector`、`Disk`、`JunctionPoint`、`LockFile`、`EnvironmentHelper` |
| `JeekTools.Mcp` | `net10.0-windows` | `Core`、`Logging` | `McpProtocol`、`McpApplicationIdentity`、`McpHost`、`McpPipeServer`、`ObjectGraph` |
| `JeekTools.Mcp.Adapter` | `net10.0-windows` | `Mcp` | `McpStdioAdapter`、`McpAdapterInstaller`、`McpAdapterRegistry`、`McpAdapterOptions` |
| `JeekTools.Sync` | `net10.0` | 无 | 兼容 Syncthing 的 `FileSyncEngine`、`SyncDirectoryWatcher`、`SyncUploadStore`、`SyncFileTrash`、`StIgnoreMatcher`、`MeshTrust`、`MeshChallengeStore`、`LanDiscoveryBeacon`（`probe` + `discover`）、`LanPairingManager`、`LanNetworkGuard`、`SelfSignedTlsCertificate`、`TlsPinning` |
| `JeekTools.Update` | `net10.0` | 无 | `AppUpdateClient`、`ManifestClient`、`PackageDownloader`、`SourceSpeedSelector`、`SelfUpdateApplier`、`UpdateVersion` |
| `JeekTools.Update.Companion` | `net10.0` | `Update`、`QrCodeGenerator` | `CompanionDownloadResolver`、`CompanionPackageSync` |
| `JeekTools.Agents` | `net10.0` | `YamlDotNet` | Agent 目录/运行时/会话控制器、`McpConfigManager`、`McpConfigCatalog`、`AnsiTextStripper`、`RecentOutputBuffer` |
| `JeekTools.Agents.Windows` | `net10.0-windows` | `Agents` | `ConPtySession`、`WindowsAgents`、`WindowsAgentLauncher`、`AgentCliLocator`、`AgentCliInstaller`、`T3CodeDesktop` |

## 发布工具（`tools/release/`）

- `tools/release/scripts/write-update-manifest.py`
- `tools/release/scripts/sync-cnb-release.py`
- `tools/release/templates/desktop-release.yml`
- `tools/release/templates/multi-platform-release.yml`

## 构建与测试

```bash
dotnet test JeekTools.NET.sln
```

## 许可证

[MIT](LICENSE)
