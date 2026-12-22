using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using JeekTools.Agents;
using JeekTools.Agents.Windows;
using JeekTools.Update;
using Xunit;

namespace JeekTools.Tests;

public sealed class UpdateAndAgentsTests
{
    [Fact]
    public async Task ManifestClient_UsesDefaultSharedClientWithoutDisposing()
    {
        var json = """{"version":42,"displayVersion":"v42","tag":"latest","file":"app.zip","size":10,"sha256":"abc"}""";
        var source = new UpdateSource("Test", "https://example.test/latest.json", "https://example.test/app.zip");

        var (manifest, _) = await ManifestClient.FetchLatestAsync(
            [source],
            () => new HttpClient(new JsonHandler(json)),
            "JeekTools.Tests/1",
            TimeSpan.FromSeconds(3),
            TimeSpan.Zero);

        Assert.Equal(42, manifest.Version);
        Assert.Equal("abc", manifest.Sha256);
    }

    [Fact]
    public async Task CompanionPackageSync_DefaultSharedClient_SurvivesRepeatedCallsWithoutDisposal()
    {
        var dir = Path.Combine(Path.GetTempPath(), "JeekCompanionSync_" + Guid.NewGuid().ToString("N"));
        var source = new UpdateSource("Local", "http://127.0.0.1:1/latest.json", "http://127.0.0.1:1/app.apk");
        var sync = new CompanionPackageSync(new CompanionPackageSyncOptions
        {
            Sources = [source],
            Directory = dir,
            ApplicationId = "com.example.test",
            ApkFileName = "app.apk",
            ManifestTimeout = TimeSpan.FromMilliseconds(500),
        });

        try
        {
            var first = await Assert.ThrowsAsync<HttpRequestException>(() => sync.SyncLatestAsync());
            var second = await Assert.ThrowsAsync<HttpRequestException>(() => sync.SyncLatestAsync());
            Assert.DoesNotContain("ObjectDisposedException", first.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("ObjectDisposedException", second.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task CompanionDownloadResolver_DefaultSharedClient_SurvivesRepeatedProbesWithoutDisposal()
    {
        var source = new UpdateSource("Local", "http://127.0.0.1:1/latest.json", "http://127.0.0.1:1/app.apk");
        var resolver = new CompanionDownloadResolver([source], probeTimeout: TimeSpan.FromMilliseconds(500));

        var first = await resolver.ResolveAsync(probe: true);
        var second = await resolver.ResolveAsync(probe: true);

        Assert.All(first.Probes, p => Assert.DoesNotContain("ObjectDisposedException", p.Error ?? "", StringComparison.Ordinal));
        Assert.All(second.Probes, p => Assert.DoesNotContain("ObjectDisposedException", p.Error ?? "", StringComparison.Ordinal));
    }

    [Fact]
    public void SelfUpdateApplier_IsDirectoryWritable_ConcurrentSafe()
    {
        var dir = Path.Combine(Path.GetTempPath(), "JeekUpdateWrite_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var results = new bool[8];
            Parallel.For(0, results.Length, i => results[i] = SelfUpdateApplier.IsDirectoryWritable(dir));
            Assert.All(results, Assert.True);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void AgentWorkspace_MergeModeDoesNotDeleteVsCodeDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "JeekAgentWs_" + Guid.NewGuid().ToString("N"));
        var ws = Path.Combine(root, "sub");
        var vscode = Path.Combine(ws, ".vscode");
        Directory.CreateDirectory(vscode);
        var settingsPath = Path.Combine(vscode, "settings.json");
        File.WriteAllText(settingsPath, """{"editor.tabSize":4}""");

        try
        {
            var manager = new McpConfigManager("TestApp");
            var server = new McpServerDefinition("demo", new("demo.exe", []), new(McpApprovalMode.Ask));
            manager.EnsureWorkspace(root, new AgentWorkspaceContent("sub", "# Rules", server, MergeMarker: "demo-marker"));

            Assert.True(File.Exists(settingsPath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void McpConfigCatalog_SerializesEnvironmentVariables()
    {
        var cmd = new McpStdioCommand("demo.exe", ["--run"], Environment: new Dictionary<string, string> { ["FOO"] = "bar" });
        var entry = McpConfigCatalog.BuildStdioEntry(cmd);
        Assert.Equal("bar", entry["env"]!["FOO"]!.GetValue<string>());

        var toml = McpConfigCatalog.BuildTomlEntry(
            McpConfigCatalog.BuiltIn.Projects.First(t => t.Format == McpConfigCatalog.ConfigFormat.Toml),
            new McpServerDefinition("demo", cmd, new(McpApprovalMode.Ask)));
        Assert.Contains("""env = { "FOO" = "bar" }""", toml);
    }

    [Fact]
    public void McpConfigManager_TomlUpsertAndRemoveDeduplicateUnmarkedTables()
    {
        var root = Path.Combine(Path.GetTempPath(), "JeekTomlDedup_" + Guid.NewGuid().ToString("N"));
        var grokDir = Path.Combine(root, ".grok");
        Directory.CreateDirectory(grokDir);
        var configPath = Path.Combine(grokDir, "config.toml");

        try
        {
            // Simulate a TOML file re-serialized by Grok CLI (comment markers stripped,
            // single-quoted paths, sub-table present, plus a similarly prefixed sibling
            // server and a multiline string mentioning the table header).
            var initial = """
                [ui]
                note = '''
                [mcp_servers.demo]
                command = "not-a-real-table"
                '''

                [mcp_servers.playwright]
                command = "npx"

                [mcp_servers.demo]
                command = 'C:\old\demo.exe'

                [mcp_servers.demo.env]
                OLD_VAR = "1"

                # Model settings must survive
                [models]
                default = "grok-4.7"

                [mcp_servers.demo-sibling]
                command = "sibling.exe"
                """;
            File.WriteAllText(configPath, initial);

            var env = McpConfigCatalog.GlobalConfigEnvironment.Isolated(root);
            var manager = new McpConfigManager("TestApp");
            var server = new McpServerDefinition("demo", new(@"C:\new\demo.exe", []), new(McpApprovalMode.Ask));

            Assert.Equal(["grok"], McpConfigManager.ListGlobalTargets("demo", env));

            manager.WriteGlobal(server, ["grok"], env, marker: "application");
            var updated = File.ReadAllText(configPath);

            // Exactly one real [mcp_servers.demo] table outside the multiline string.
            Assert.Equal(2, updated.Split("[mcp_servers.demo]").Length - 1);
            Assert.DoesNotContain(@"C:\old\demo.exe", updated, StringComparison.Ordinal);
            Assert.DoesNotContain("[mcp_servers.demo.env]", updated, StringComparison.Ordinal);
            Assert.DoesNotContain("OLD_VAR", updated, StringComparison.Ordinal);
            Assert.Contains(@"command = ""C:\\new\\demo.exe""", updated, StringComparison.Ordinal);
            Assert.Contains("# Model settings must survive", updated, StringComparison.Ordinal);
            Assert.Contains("[models]", updated, StringComparison.Ordinal);
            Assert.Contains("[mcp_servers.playwright]", updated, StringComparison.Ordinal);
            Assert.Contains("[mcp_servers.demo-sibling]", updated, StringComparison.Ordinal);
            Assert.Contains("not-a-real-table", updated, StringComparison.Ordinal);

            // Strip markers again and quote the key to verify RemoveGlobal still cleans it up.
            File.WriteAllText(
                configPath,
                """
                [models]
                default = "grok-4.7"

                [mcp_servers."demo"] # trailing comment
                command = 'C:\new\demo.exe'

                [mcp_servers.demo.env]
                EXTRA = "2"
                """);

            Assert.Equal(["grok"], McpConfigManager.ListGlobalTargets("demo", env));

            manager.RemoveGlobal(server, env, marker: "application");
            var removed = File.ReadAllText(configPath);
            Assert.DoesNotContain("mcp_servers.\"demo\"", removed, StringComparison.Ordinal);
            Assert.DoesNotContain("[mcp_servers.demo.env]", removed, StringComparison.Ordinal);
            Assert.Contains("[models]", removed, StringComparison.Ordinal);
            Assert.Empty(McpConfigManager.ListGlobalTargets("demo", env));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void WindowsAgents_AllowServerWithoutExplicitToolsGeneratesClaudeAndGrokFlags()
    {
        var server = new McpServerDefinition("demo", new("demo.exe", []), new(McpApprovalMode.AllowServer));
        var req = new AgentLaunchRequest("claude", AgentLaunchMode.EmbeddedTerminal, "C:\\tmp", server);

        var claudeSurface = AgentRegistryConfig.Defaults.Providers
            .First(p => p.Id == "claude").Surfaces!.First(s => s.Surface == AgentSurface.Terminal);
        var claudeArgs = WindowsAgents.Arguments(claudeSurface.Launch!, req, null, () => false);
        Assert.Contains("--allowedTools", claudeArgs);
        Assert.Contains("mcp__demo", claudeArgs);

        var grokSurface = AgentRegistryConfig.Defaults.Providers
            .First(p => p.Id == "grok").Surfaces!.First(s => s.Surface == AgentSurface.Terminal);
        var grokArgs = WindowsAgents.Arguments(grokSurface.Launch!, req, null, () => false);
        Assert.Contains("--allow", grokArgs);
        Assert.Contains("MCPTool(demo__*)", grokArgs);
    }

    [Fact]
    public async Task WindowsAgentLauncher_BlocksUnsafeFileScheme()
    {
        var launcher = new WindowsAgentLauncher(new AgentCliLocator(new AgentProbeEnvironment()));
        var provider = new AgentProviderInfo(
            new AgentDescriptor("test", "Test", []),
            new AgentSurfaceDescriptor("desktop", "Test", AgentSurface.Desktop, [AgentLaunchMode.Desktop], new()),
            AgentAvailability.Installed);
        var plan = new AgentLaunchPlan(
            new AgentLaunchRequest("test", AgentLaunchMode.Desktop, Path.GetTempPath(), SurfaceId: "desktop"),
            provider,
            LauncherUri: new Uri("file:///C:/Windows/System32/calc.exe"));

        var result = await launcher.LaunchAsync(plan);
        Assert.Equal(AgentLaunchStatus.Failed, result.Status);
    }

    [Fact]
    public async Task AppUpdateClient_RefreshesStaleManifestBeforeDownload()
    {
        var staging = Path.Combine(Path.GetTempPath(), "JeekUpdateStale_" + Guid.NewGuid().ToString("N"));
        try
        {
            var v155Zip = CreateTestAppZip("Demo.exe", "v155-binary-payload");
            var v155Sha = Convert.ToHexStringLower(SHA256.HashData(v155Zip));
            var v155Json = $$"""{"version":155,"displayVersion":"v155","tag":"latest","file":"app.zip","size":{{v155Zip.Length}},"sha256":"{{v155Sha}}"}""";

            var source = new UpdateSource("CNB", "https://example.test/latest.json", "https://example.test/app.zip");
            var staleCheck = new UpdateCheckResult(
                new ReleaseManifest(154, "v154", "latest", "app.zip", v155Zip.Length + 7, "0000", ""),
                source,
                [source]);

            var packageRequests = 0;
            var handler = new DelegateHandler(req =>
            {
                if (req.RequestUri!.AbsoluteUri == source.ManifestUrl)
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(v155Json, Encoding.UTF8, "application/json") };
                if (req.RequestUri.AbsoluteUri == source.PackageUrl)
                {
                    packageRequests++;
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(v155Zip) };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            var client = new AppUpdateClient(
                new UpdateOptions { Sources = [source], AppExeName = "Demo.exe", StagingRoot = staging, CurrentVersion = 150 },
                () => new HttpClient(handler, disposeHandler: false));

            UpdateCheckResult? refreshed = null;
            var (stagedExe, winner) = await client.DownloadAndStageAsync(staleCheck, progress: null, r => refreshed = r);

            Assert.NotNull(refreshed);
            Assert.Equal(155, refreshed!.Manifest.Version);
            Assert.Equal("CNB", winner.Name);
            Assert.Equal(1, packageRequests);
            Assert.True(File.Exists(stagedExe));
            Assert.Equal("v155-binary-payload", File.ReadAllText(stagedExe));
        }
        finally
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }
    }

    [Fact]
    public async Task AppUpdateClient_RetriesWithRefreshedManifestWhenReleaseRollsOverMidDownload()
    {
        var staging = Path.Combine(Path.GetTempPath(), "JeekUpdateRollover_" + Guid.NewGuid().ToString("N"));
        try
        {
            var v154Zip = CreateTestAppZip("Demo.exe", "v154-payload");
            var v154Sha = Convert.ToHexStringLower(SHA256.HashData(v154Zip));
            var v154Json = $$"""{"version":154,"displayVersion":"v154","tag":"latest","file":"app.zip","size":{{v154Zip.Length}},"sha256":"{{v154Sha}}"}""";

            var v155Zip = CreateTestAppZip("Demo.exe", "v155-longer-binary-payload");
            var v155Sha = Convert.ToHexStringLower(SHA256.HashData(v155Zip));
            var v155Json = $$"""{"version":155,"displayVersion":"v155","tag":"latest","file":"app.zip","size":{{v155Zip.Length}},"sha256":"{{v155Sha}}"}""";

            var source = new UpdateSource("GitHub", "https://example.test/latest.json", "https://example.test/app.zip");
            var initialCheck = new UpdateCheckResult(
                ManifestClient.Parse(v154Json),
                source,
                [source]);

            var manifestCalls = 0;
            var handler = new DelegateHandler(req =>
            {
                if (req.RequestUri!.AbsoluteUri == source.ManifestUrl)
                {
                    manifestCalls++;
                    // Pre-download check still sees v154; by the time package GET runs, v155 has overwritten latest.
                    var json = manifestCalls == 1 ? v154Json : v155Json;
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
                }
                if (req.RequestUri.AbsoluteUri == source.PackageUrl)
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(v155Zip) };
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            var client = new AppUpdateClient(
                new UpdateOptions { Sources = [source], AppExeName = "Demo.exe", StagingRoot = staging, CurrentVersion = 150 },
                () => new HttpClient(handler, disposeHandler: false));

            UpdateCheckResult? refreshed = null;
            var (stagedExe, winner) = await client.DownloadAndStageAsync(initialCheck, progress: null, r => refreshed = r);

            Assert.Equal(2, manifestCalls);
            Assert.NotNull(refreshed);
            Assert.Equal(155, refreshed!.Manifest.Version);
            Assert.Equal("GitHub", winner.Name);
            Assert.Equal("v155-longer-binary-payload", File.ReadAllText(stagedExe));
        }
        finally
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }
    }

    [Fact]
    public async Task PackageDownloader_SkipsMirrorImmediatelyOnContentLengthMismatchWithoutReadingBody()
    {
        var staging = Path.Combine(Path.GetTempPath(), "JeekUpdateFastFail_" + Guid.NewGuid().ToString("N"));
        try
        {
            var v155Zip = CreateTestAppZip("Demo.exe", "v155-good-payload");
            var v155Sha = Convert.ToHexStringLower(SHA256.HashData(v155Zip));
            var manifest = new ReleaseManifest(155, "v155", "latest", "app.zip", v155Zip.Length, v155Sha, "");

            var staleSource = new UpdateSource("CNB", "https://cnb.test/latest.json", "https://cnb.test/app.zip");
            var freshSource = new UpdateSource("GitHub", "https://gh.test/latest.json", "https://gh.test/app.zip");
            var staleBodyRead = false;

            var handler = new DelegateHandler(req =>
            {
                if (req.RequestUri!.AbsoluteUri == staleSource.PackageUrl)
                {
                    var content = new TrackingContent(v155Zip.Length + 7, () => staleBodyRead = true);
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
                }
                if (req.RequestUri.AbsoluteUri == freshSource.PackageUrl)
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(v155Zip) };
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            var options = new UpdateOptions { Sources = [staleSource, freshSource], AppExeName = "Demo.exe", StagingRoot = staging };
            var selector = new SourceSpeedSelector(
                () => new HttpClient(handler, disposeHandler: false),
                options.UserAgent,
                cachePath: null,
                options.PreferredSourceCacheTtl,
                options.ProbeTimeout,
                options.ProbeBytes,
                options.ProbeMinUsefulBytes,
                logInfo: null);
            selector.RememberPreferred(staleSource.Name);
            var downloader = new PackageDownloader(options, selector, () => new HttpClient(handler, disposeHandler: false));

            var (stagedExe, winner) = await downloader.DownloadAndStageAsync(manifest, [staleSource, freshSource]);

            Assert.False(staleBodyRead);
            Assert.Equal("GitHub", winner.Name);
            Assert.Equal("v155-good-payload", File.ReadAllText(stagedExe));
        }
        finally
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }
    }

    [Fact]
    public async Task AppUpdateClient_DoesNotLoopWhenManifestIsUnchangedAfterMismatch()
    {
        var staging = Path.Combine(Path.GetTempPath(), "JeekUpdateNoLoop_" + Guid.NewGuid().ToString("N"));
        try
        {
            var manifestJson = """{"version":155,"displayVersion":"v155","tag":"latest","file":"app.zip","size":999,"sha256":"deadbeef"}""";
            var source = new UpdateSource("GitHub", "https://example.test/latest.json", "https://example.test/app.zip");
            var check = new UpdateCheckResult(ManifestClient.Parse(manifestJson), source, [source]);

            var packageRequests = 0;
            var handler = new DelegateHandler(req =>
            {
                if (req.RequestUri!.AbsoluteUri == source.ManifestUrl)
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(manifestJson, Encoding.UTF8, "application/json") };
                if (req.RequestUri.AbsoluteUri == source.PackageUrl)
                {
                    packageRequests++;
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3, 4]) };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            var client = new AppUpdateClient(
                new UpdateOptions { Sources = [source], AppExeName = "Demo.exe", StagingRoot = staging, CurrentVersion = 150 },
                () => new HttpClient(handler, disposeHandler: false));

            var ex = await Assert.ThrowsAsync<PackageDownloadFailedException>(() => client.DownloadAndStageAsync(check));
            Assert.True(ex.HasVerificationMismatch);
            Assert.Equal(1, packageRequests);
        }
        finally
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }
    }

    private static byte[] CreateTestAppZip(string exeName, string content)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry(exeName);
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write(content);
        }
        return ms.ToArray();
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class TrackingContent : HttpContent
    {
        private readonly long _announcedLength;
        private readonly Action _onRead;

        public TrackingContent(long announcedLength, Action onRead)
        {
            _announcedLength = announcedLength;
            _onRead = onRead;
            Headers.ContentLength = announcedLength;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            _onRead();
            return stream.WriteAsync(new byte[_announcedLength]).AsTask();
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _announcedLength;
            return true;
        }
    }

    private sealed class JsonHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
    }
}
