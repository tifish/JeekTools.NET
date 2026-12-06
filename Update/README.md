# JeekTools.Update — 统一版本管理、发布与自动更新标准

`JeekTools.Update` 是支持 `net10.0` 与 Native AOT（`<IsAotCompatible>true</IsAotCompatible>`）的公共更新与配套扫码下载库（仅内置纯托管 `Net.Codecrete.QrCodeGenerator` 用于生成二维码 PNG），同时提供标准的发布脚本与 GitHub Actions 模板，供所有桌面/移动端项目统一参考与复用。

---

## 一、核心规范

### 1. 版本号规范
- **单一递增正整数**：版本号等于主干（`main`）的 Git 提交总数（`git rev-list --count HEAD`）。
- **固定写入 `Major` 段**：.NET 项目的 `<Version>` 统一使用 `<N>.0.0`（即 `AssemblyVersion.Major == N`）；本地开发构建默认为 `0.0.0`（`Major == 0`），自动更新会默认跳过开发版。
- **单主干发布**：只从 `main` 分支发布，且不在 `main` 上做会减少提交数的历史改写（`squash` / `reset` + 强推）；CI 检出必须配置 `fetch-depth: 0`。
- **比较值与展示名 / Tag 解耦**：程序内部比较更新永远只比较正整数 `version`；对外展示名（如 `v308`）与发行版标签（固定 `latest`）独立配置。

### 2. 固定最新发行版（不堆积历史）
- 每个项目在 **GitHub** 和 **腾讯 CNB** 上只维护一个固定标签的 Release（推荐 `latest`），每次发布直接覆盖安装包和清单文件，不堆积大量历史 Release。
- 固定下载直链永久有效，同时天然绕开 GitHub API 匿名限流和 CNB OpenAPI 匿名鉴权限制：
  - **CNB**：`https://cnb.cool/<cnb-org>/<repo>/-/releases/download/latest/<file>`
  - **GitHub**：`https://github.com/<gh-owner>/<repo>/releases/download/latest/<file>`
- **上传顺序约定**：CI 始终**先上传安装包，再上传清单 JSON**，避免客户端读到新清单时下载到旧安装包。
- **多端同仓约定**：若一个仓库同时发布桌面端和移动端，共用固定标签 `latest`，使用不同文件名区分（如 `desktop-latest.json` + `<App>-desktop-win-x64.zip`，`android-latest.json` + `<App>-android.apk`）。

### 3. 版本清单 JSON Schema（`latest.json` / `<channel>-latest.json`）
由 [scripts/write-update-manifest.py](scripts/write-update-manifest.py) 自动生成：

```json
{
  "version": 308,
  "displayVersion": "v308",
  "tag": "latest",
  "file": "MyApp-win-x64.zip",
  "size": 42859928,
  "sha256": "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
  "notes": "- feat: ...",
  "commit": "0123456789abcdef..."
}
```

| 字段 | 必填 | 说明 |
|---|---|---|
| `version` | 是 | 单一递增正整数（Git 提交数），唯一用于新旧版本比较 |
| `displayVersion` | 否 | 对外展示名（缺省回退为 `version` 字符串） |
| `tag` | 否 | 固定 Release 标签（默认 `latest`） |
| `file` | 是 | 同 Release 下对应的固定安装包文件名 |
| `size` | 建议 | 安装包精确字节数，用于下载完整性校验 |
| `sha256` | 建议 | 小写十六进制 SHA-256，校验不通过时自动切换另一源重试 |
| `notes` | 否 | 本次发布更新说明（从上次清单记录的 `commit` 到当前 `HEAD` 自动生成） |
| `commit` | 建议 | 本次发布对应的 Git 提交 SHA，供下次 CI 自动计算变更范围 |

### 4. 双源镜像与选快策略（仅保留 CNB + GitHub）
- **检查版本（小文件）**：并行请求 CNB 与 GitHub 的清单 URL（超时 5 秒）。拿到第一个合法清单后给另一源短暂宽限窗口（默认 400ms），若另一源返回更高 `version` 则以更高版本为准（消除刚发版同步中的短暂延迟）；单源失败自动兜底。
- **下载安装包（大文件）**：
  - 首次下载并行对 CNB 与 GitHub 做短时吞吐探测（最多采样 1 MB 或限时 3 秒），按实测速率（KB/s）选更快源，并持久化缓存（默认 7 天）。
  - 下载过程遇到空闲超时（25 秒）、持续低速（连续 10 秒低于 256 KB/s）、断流或 SHA-256 校验失败，自动无缝切换到另一源重下。
  - 若两源均低于速度阈值，则对实测较快的源取消速度下限完成完整下载。

### 5. 自升级文件替换（新版 EXE 自替换）
- 彻底淘汰外部 `AutoUpdate.ps1` PowerShell 脚本，统一由解压后的**新版 EXE** 以 `--apply-update <appDir> <oldPid>` 静默完成替换与重启。
- 优势：无控制台黑框闪烁、减少杀软/安全策略拦截、替换逻辑随新版本即时生效、纯 C# 可单元测试、发布包不暴露外部脚本。

---

## 二、.NET 客户端接入步骤

### 1. 引用工程与版本号配置
在应用的 `.csproj` 中：

```xml
<PropertyGroup>
  <!-- 版本号 = Git 提交数，统一放 Major 段；开发版默认为 0 -->
  <AppVersion Condition="'$(AppVersion)' == ''">0.0.0</AppVersion>
  <Version>$(AppVersion)</Version>
</PropertyGroup>

<ItemGroup>
  <!-- 注入编译时间元数据，供开发版在关于页与托盘提示中展示 -->
  <AssemblyMetadata Include="BuildTimeUtc" Value="$([System.DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ'))" />
  <ProjectReference Include="path\to\JeekTools.NET\Update\JeekTools.Update.csproj" />
</ItemGroup>
```

### 2. `Program.cs` 顶部注册自替换钩子
必须在单实例锁（`SingleInstance`）、日志锁定或 UI 初始化**之前**调用：

```csharp
using JeekTools.Update;

static int Main(string[] args)
{
    if (SelfUpdateApplier.TryHandleApplyUpdate(args, out var exitCode))
        return exitCode;

    // 后续正常启动逻辑...
}
```

> 默认过滤规则 `SelfUpdateApplier.IsDefaultPayloadFile` 会保留 `data/` 目录不被覆盖；如需自定义保留文件，传入 `isPayloadFile` 委托即可。

### 3. 检查更新、下载与启动安装
```csharp
using JeekTools.Update;

var client = new AppUpdateClient(new UpdateOptions
{
    Sources = UpdateSources.ForGitHubAndCnb(
        githubRepo: "owner/MyApp",
        cnbRepo: "cnb-org/MyApp",
        releaseTag: "latest",
        manifestFileName: "latest.json",
        packageFileName: "MyApp-win-x64.zip"),
    AppExeName = "MyApp.exe",
    StagingRoot = Path.Combine(appDataDir, "update"),
    PreferredSourceCachePath = Path.Combine(appDataDir, "update-source.json"),
    UserAgent = $"MyApp/{UpdateVersion.ReadEntryAssemblyMajor()}",
});

// 启动时清理上次升级残留
client.CleanUp(AppContext.BaseDirectory);

// 检查更新（自动检查时开发版返回 null；手动检查可传 allowDevCheck: true）
var check = await client.CheckAsync(allowDevCheck: manual, ct);
if (check is not null)
{
    var (stagedExe, winner) = await client.DownloadAndStageAsync(check, progress, ct);
    client.LaunchApplyUpdate(stagedExe, AppContext.BaseDirectory);
    Environment.Exit(0);
}
```

### 4. 配套手机端（Android）测速选源与扫码下载二维码
桌面端如需提供“扫码下载手机端”按钮，可直接使用 `CompanionDownloadResolver`：

```csharp
using JeekTools.Update;

var resolver = new CompanionDownloadResolver(
    UpdateSources.ForGitHubAndCnb(
        githubRepo: "owner/MyApp",
        cnbRepo: "cnb-org/MyApp",
        releaseTag: "latest",
        manifestFileName: "android-latest.json",
        packageFileName: "MyApp-android.apk"),
    userAgent: "MyApp-Desktop/1");

// 实时上报 CNB / GitHub 测速进展，测完自动返回更快源和二维码 PNG
var resolution = await resolver.ResolveAsync(progress, probe: true, ct);
byte[] qrPng = resolution.EncodeRecommendedQrPng();
```

---

## 三、CNB 镜像仓库与 GitHub Actions 接入步骤

### 1. 初始化 CNB 镜像库（仅用于存 Release，不同步源码）
1. 在腾讯 CNB 组织下新建同名**公开仓库**，并在 `main` 分支初始化一个 `README.md`（参考模板 [templates/cnb-mirror-README.md](templates/cnb-mirror-README.md)）。
2. 在 `https://cnb.cool/profile/token/create` 生成访问令牌，仅需勾选 **`repo-release:rw`**（如果也要自动建仓/初始化则临时加 `group-resource:rw` 和 `repo-code:rw`）。
3. 在 GitHub 仓库 **Settings → Secrets and variables → Actions** 中新增 Secret：`CNB_TOKEN`。

### 2. 接入发布脚本与 Workflow 模板
- 公共脚本目录：[scripts/](scripts/)
  - [scripts/write-update-manifest.py](scripts/write-update-manifest.py)：生成标准清单 JSON，或从线上清单读取上次发布 `commit` SHA。
  - [scripts/sync-cnb-release.py](scripts/sync-cnb-release.py)：通过 CNB OpenAPI 同步 Release 及附件（自动流式上传、重试、覆盖与并发保护）。
- 标准 Workflow 模板：[templates/](templates/)
  - [templates/desktop-release.yml](templates/desktop-release.yml)：单端 Windows 桌面端完整模板。
  - [templates/multi-platform-release.yml](templates/multi-platform-release.yml)：多端同仓共用 `latest` 标签模板。

---

## 四、旧项目迁移清单（从旧 `AutoUpdater.cs` / `GitHubMirrors.cs` 迁移）

1. 移除项目对旧 `JeekTools.AutoUpdater` / `JeekTools.GitHubMirrors` 的引用，改为引用 `JeekTools.Update`。
2. 删除发布包与仓库中的 `AutoUpdate.ps1`，在 `Program.cs` 顶部加入 `SelfUpdateApplier.TryHandleApplyUpdate(args, out var exitCode)`。
3. CI 改用 `scripts/write-update-manifest.py` + `scripts/sync-cnb-release.py` 发布固定 `latest` Release（覆盖安装包与 `latest.json`）。
4. 客户端配置 `UpdateSources.ForGitHubAndCnb(...)`，即可同时获得 CNB + GitHub 双源测速、自动回退与 SHA-256 校验。
