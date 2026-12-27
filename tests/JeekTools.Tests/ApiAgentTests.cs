using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using JeekTools.Agents;
using JeekTools.Agents.Acp;
using JeekTools.Agents.Api;
using JeekTools.Agents.Windows;
using Xunit;

namespace JeekTools.Tests;

public class ApiAgentTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("jeek-api-agent-");
    public void Dispose() => _root.Delete(true);

    private sealed class StubHttpHandler(Func<HttpRequestMessage, string, int, HttpResponseMessage> responder) : HttpMessageHandler
    {
        private int _callIndex;
        public List<(HttpRequestMessage Request, string Body)> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content != null
                ? await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
                : "";
            Calls.Add((request, body));
            var idx = Interlocked.Increment(ref _callIndex) - 1;
            return responder(request, body, idx);
        }
    }

    private sealed class StubMcpExecutor(IReadOnlyList<McpToolDescriptor> tools, Func<string, JsonObject, McpToolCallResult> onCall)
        : IMcpToolExecutor
    {
        public IReadOnlyList<McpToolDescriptor> Tools { get; } = tools;
        public List<(string Name, JsonObject Args)> Calls { get; } = [];

        public Task<McpToolCallResult> CallToolAsync(string name, JsonObject arguments, CancellationToken cancellationToken = default)
        {
            Calls.Add((name, arguments));
            return Task.FromResult(onCall(name, arguments));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task OpenAiCompatibleStreamsThoughtExecutesMcpToolAndInjectsAgentsMd()
    {
        File.WriteAllText(Path.Combine(_root.FullName, "AGENTS.md"), "Server context: prod-web-01");

        var handler = new StubHttpHandler((_, _, callIdx) =>
        {
            if (callIdx == 0)
            {
                var sse = string.Join("\n",
                [
                    "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"Need to check uptime.\"}}]}",
                    "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"type\":\"function\",\"function\":{\"name\":\"terminal_run\",\"arguments\":\"{\\\"cmd\\\":\"}}]}}]}",
                    "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"\\\"uptime\\\"}\"}}]}}]}",
                    "data: [DONE]",
                    ""
                ]);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                };
            }

            var sse2 = string.Join("\n",
            [
                "data: {\"choices\":[{\"delta\":{\"content\":\"Server is \"}}]}",
                "data: {\"choices\":[{\"delta\":{\"content\":\"healthy.\"}}]}",
                "data: {\"usage\":{\"prompt_tokens\":120,\"completion_tokens\":18}}",
                "data: [DONE]",
                ""
            ]);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse2, Encoding.UTF8, "text/event-stream")
            };
        });

        var mcp = new StubMcpExecutor(
            [new McpToolDescriptor("terminal_run", "Run remote command", new JsonObject { ["type"] = "object" })],
            (name, args) => new McpToolCallResult($"ran {args["cmd"]}: up 10 days", false));

        var apiConfig = new AgentApiConfig(
            Protocol: AgentApiProtocol.OpenAiCompatible,
            BaseUrl: "https://api.example.invalid/v1",
            ApiKey: "sk-test-123",
            Model: "deepseek-chat",
            Models: ["deepseek-chat", "deepseek-reasoner"]);

        using var http = new HttpClient(handler);
        await using var session = new ApiAgentSession(
            apiConfig,
            new AcpSessionOptions(_root.FullName, "DeepSeek API",
                McpServers: [new AcpMcpServer("jrm", "fake", [])]),
            http,
            (_, _, _) => Task.FromResult<IMcpToolExecutor>(mcp));

        await session.StartAsync();
        Assert.True(session.Snapshot.IsConnected);
        Assert.Single(session.Snapshot.ConfigOptions);
        Assert.Equal("deepseek-chat", session.Snapshot.ConfigOptions[0].CurrentValue);

        await session.SetConfigOptionAsync("model", "deepseek-reasoner");
        Assert.Equal("deepseek-reasoner", session.Snapshot.ConfigOptions[0].CurrentValue);

        var turn = await session.SendPromptAsync([AcpPromptContent.FromText("Check server")]);
        Assert.Equal("end_turn", turn.StopReason);
        Assert.Equal(2, handler.Calls.Count);
        Assert.Equal("Bearer", handler.Calls[0].Request.Headers.Authorization?.Scheme);
        Assert.Equal("sk-test-123", handler.Calls[0].Request.Headers.Authorization?.Parameter);
        Assert.Contains("prod-web-01", handler.Calls[0].Body);
        Assert.Contains("deepseek-reasoner", handler.Calls[0].Body);
        Assert.Contains("up 10 days", handler.Calls[1].Body);
        Assert.Single(mcp.Calls);
        Assert.Equal("terminal_run", mcp.Calls[0].Name);

        var snap = session.Snapshot;
        Assert.Contains(snap.Items, i => i.Kind == AcpTimelineItemKind.Thought && i.Text.Contains("Need to check uptime"));
        Assert.Contains(snap.Items, i => i.Kind == AcpTimelineItemKind.ToolCall && i.Title == "terminal_run" && i.ToolStatus == "completed");
        Assert.Contains(snap.Items, i => i.Kind == AcpTimelineItemKind.AssistantMessage && i.Text == "Server is healthy.");
        Assert.Equal(138, snap.Usage?.Used);

        await session.NewConversationAsync();
        Assert.Empty(session.Snapshot.Items);
    }

    [Fact]
    public async Task AnthropicStreamsThinkingRequiresPermissionWhenManualAndCompletesToolLoop()
    {
        var handler = new StubHttpHandler((_, _, callIdx) =>
        {
            if (callIdx == 0)
            {
                var sse = string.Join("\n",
                [
                    "data: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":80}}}",
                    "data: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"thinking\",\"thinking\":\"\"}}",
                    "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"thinking_delta\",\"thinking\":\"Planning tool call\"}}",
                    "data: {\"type\":\"content_block_start\",\"index\":1,\"content_block\":{\"type\":\"tool_use\",\"id\":\"toolu_1\",\"name\":\"list_items\",\"input\":{}}}",
                    "data: {\"type\":\"content_block_delta\",\"index\":1,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"{\\\"scope\\\":\\\"all\\\"}\"}}",
                    "data: {\"type\":\"message_delta\",\"usage\":{\"output_tokens\":25}}",
                    ""
                ]);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                };
            }

            var sse2 = string.Join("\n",
            [
                "data: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}",
                "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"Found 3 items.\"}}",
                "data: {\"type\":\"message_delta\",\"usage\":{\"output_tokens\":10}}",
                ""
            ]);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse2, Encoding.UTF8, "text/event-stream")
            };
        });

        var mcp = new StubMcpExecutor(
            [new McpToolDescriptor("list_items", "List items", new JsonObject { ["type"] = "object" })],
            (_, _) => new McpToolCallResult("item1, item2, item3", false));

        var apiConfig = new AgentApiConfig(
            Protocol: AgentApiProtocol.Anthropic,
            BaseUrl: "https://anthropic.example.invalid",
            ApiKey: "sk-ant-test",
            Model: "claude-sonnet-4-5",
            MaxTokens: 4096);

        using var http = new HttpClient(handler);
        await using var session = new ApiAgentSession(
            apiConfig,
            new AcpSessionOptions(_root.FullName, "Claude API",
                McpServers: [new AcpMcpServer("app", "fake", [])],
                AutoApproveAll: false),
            http,
            (_, _, _) => Task.FromResult<IMcpToolExecutor>(mcp));

        var permSeen = new TaskCompletionSource<AcpPermissionRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.StateChanged += snap =>
        {
            if (snap.PendingPermission is { } p)
                permSeen.TrySetResult(p);
        };

        await session.StartAsync();
        var turnTask = session.SendPromptAsync([AcpPromptContent.FromText("List all")]);
        var permReq = await permSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("list_items", permReq.Title);
        session.RespondPermission(permReq.RequestId, "allow");

        var turn = await turnTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("end_turn", turn.StopReason);
        Assert.Equal("sk-ant-test", handler.Calls[0].Request.Headers.GetValues("x-api-key").Single());
        Assert.Equal("2023-06-01", handler.Calls[0].Request.Headers.GetValues("anthropic-version").Single());
        Assert.EndsWith("/v1/messages", handler.Calls[0].Request.RequestUri!.AbsolutePath);
        Assert.Contains("item1, item2, item3", handler.Calls[1].Body);
        Assert.Contains(session.Snapshot.Items, i => i.Kind == AcpTimelineItemKind.Thought && i.Text == "Planning tool call");
        Assert.Contains(session.Snapshot.Items, i => i.Kind == AcpTimelineItemKind.AssistantMessage && i.Text == "Found 3 items.");
    }

    private sealed class EnvOnlyProbe(Dictionary<string, string> env) : AgentProbeEnvironment
    {
        public override string Folder(Environment.SpecialFolder folder) => @"C:\Demo";
        public override string? Variable(string name) => env.GetValueOrDefault(name);
        public override bool Exists(string path) => false;
        public override IEnumerable<string> Files(string directory, string pattern) => [];
        public override string? LinkTarget(string path, bool directory) => null;
        public override string? FindProtocolHandler(string scheme) => null;
        public override bool IsUriSchemeRegistered(string scheme) => false;
    }

    [Fact]
    public async Task ApiConfigEditorValidationAndWindowsAgentsProbeHandleEnvAndLoopback()
    {
        var state = AgentConfigEditorState.Load(AgentRegistryConfig.Defaults, new AgentRegistryConfig());
        var api = state.AddCustomApi("My DeepSeek");
        api.Id = "my-deepseek";

        var missingErrors = state.Validate();
        Assert.Contains(missingErrors, e => e.Kind == AgentConfigValidationErrorKind.MissingApiModel);
        Assert.Contains(missingErrors, e => e.Kind == AgentConfigValidationErrorKind.MissingApiCredentials);

        api.Surfaces[0].Api!.BaseUrl = "https://api.deepseek.com/v1";
        api.Surfaces[0].Api!.ApiKeyEnv = "MY_DS_KEY";
        api.Surfaces[0].Api!.Model = "deepseek-chat";

        // Local Ollama requires no API key
        var ollama = state.AddCustomApi("Local Ollama");
        ollama.Id = "local-ollama";
        ollama.Surfaces[0].Api!.BaseUrl = "http://localhost:11434/v1";
        ollama.Surfaces[0].Api!.Model = "qwen2.5:14b";

        Assert.Empty(state.Validate());
        var overlay = state.BuildOverlay();

        // When MY_DS_KEY is absent, my-deepseek is Missing while local-ollama is Installed.
        var runtimeMissing = WindowsAgents.Create(new EnvOnlyProbe([]), config: overlay);
        var discoveredMissing = await runtimeMissing.DiscoverAsync();
        Assert.Equal(AgentAvailability.Missing, discoveredMissing.Single(i => i.Provider.Id == "my-deepseek").Availability);
        Assert.Equal(AgentAvailability.Installed, discoveredMissing.Single(i => i.Provider.Id == "local-ollama").Availability);

        // When MY_DS_KEY is present, my-deepseek is Installed and PlanAsync resolves the key.
        var runtimeReady = WindowsAgents.Create(new EnvOnlyProbe(new() { ["MY_DS_KEY"] = "sk-live-env" }), config: overlay);
        var plan = await runtimeReady.PlanAsync(new AgentLaunchRequest("my-deepseek", AgentLaunchMode.Api, _root.FullName));
        Assert.NotNull(plan?.ApiConfig);
        Assert.Equal("sk-live-env", plan!.ApiConfig!.ApiKey);
        Assert.Equal("deepseek-chat", plan.ApiConfig.Model);
    }
}
