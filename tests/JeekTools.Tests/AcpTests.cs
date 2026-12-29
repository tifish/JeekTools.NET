using System.Text.Json.Nodes;
using JeekTools.Agents;
using JeekTools.Agents.Acp;
using JeekTools.Agents.Windows;
using Xunit;

namespace JeekTools.Tests;

public sealed class AcpTests
{
    private sealed class InMemoryAcpTransport : IAcpTransport
    {
        private readonly Func<JsonObject, InMemoryAcpTransport, Task> _onSend;
        public List<JsonObject> Sent { get; } = [];
        public event Action<JsonObject>? MessageReceived;
        public event Action<string>? StderrReceived;
        public event Action<int>? Exited;

        public InMemoryAcpTransport(Func<JsonObject, InMemoryAcpTransport, Task> onSend) => _onSend = onSend;

        public async Task SendAsync(JsonObject message, CancellationToken cancellationToken = default)
        {
            Sent.Add((JsonObject)message.DeepClone());
            await _onSend(message, this);
        }

        public void PushIncoming(JsonObject message) => MessageReceived?.Invoke(message);
        public void PushStderr(string line) => StderrReceived?.Invoke(line);
        public void PushExit(int code) => Exited?.Invoke(code);
        public string GetRecentStderr(int maxChars = 1200) => "";
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task AcpSessionHandlesInitializeStreamingToolsPlanConfigAndPermissions()
    {
        var sessionCounter = 0;
        var lastConfigSet = "";
        var permissionReplies = new List<JsonObject>();

        var transport = new InMemoryAcpTransport(async (msg, t) =>
        {
            var method = msg["method"]?.GetValue<string>();
            var id = msg["id"]?.DeepClone();

            if (method is null && id is not null)
            {
                permissionReplies.Add((JsonObject)msg.DeepClone());
                return;
            }

            switch (method)
            {
                case "initialize":
                    t.PushIncoming(new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = id,
                        ["result"] = new JsonObject
                        {
                            ["protocolVersion"] = 1,
                            ["agentInfo"] = new JsonObject { ["name"] = "test-acp", ["title"] = "Test ACP" },
                            ["agentCapabilities"] = new JsonObject
                            {
                                ["loadSession"] = true,
                                ["promptCapabilities"] = new JsonObject { ["image"] = true }
                            }
                        }
                    });
                    break;

                case "session/new":
                    var sid = $"sess-{++sessionCounter}";
                    t.PushIncoming(new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = id,
                        ["result"] = new JsonObject
                        {
                            ["sessionId"] = sid,
                            ["configOptions"] = new JsonArray(
                                new JsonObject
                                {
                                    ["id"] = "model",
                                    ["name"] = "Model",
                                    ["category"] = "model",
                                    ["currentValue"] = "fast",
                                    ["options"] = new JsonArray(
                                        new JsonObject { ["value"] = "fast", ["name"] = "Fast" },
                                        new JsonObject { ["value"] = "pro", ["name"] = "Pro" })
                                })
                        }
                    });
                    t.PushIncoming(new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["method"] = "session/update",
                        ["params"] = new JsonObject
                        {
                            ["sessionId"] = sid,
                            ["update"] = new JsonObject
                            {
                                ["sessionUpdate"] = "available_commands_update",
                                ["availableCommands"] = new JsonArray(
                                    new JsonObject { ["name"] = "compact", ["description"] = "Compact context" })
                            }
                        }
                    });
                    break;

                case "session/set_config_option":
                    lastConfigSet = $"{msg["params"]?["configId"]}={msg["params"]?["value"]}";
                    t.PushIncoming(new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = id,
                        ["result"] = new JsonObject()
                    });
                    break;

                case "session/prompt":
                {
                    var sid2 = msg["params"]?["sessionId"]?.GetValue<string>() ?? "";
                    t.PushIncoming(Update(sid2, new JsonObject
                    {
                        ["sessionUpdate"] = "agent_thought_chunk",
                        ["content"] = new JsonObject { ["type"] = "text", ["text"] = "Thinking " }
                    }));
                    t.PushIncoming(Update(sid2, new JsonObject
                    {
                        ["sessionUpdate"] = "agent_thought_chunk",
                        ["content"] = new JsonObject { ["type"] = "text", ["text"] = "hard" }
                    }));
                    t.PushIncoming(Update(sid2, new JsonObject
                    {
                        ["sessionUpdate"] = "tool_call",
                        ["toolCallId"] = "tc-1",
                        ["title"] = "jrm-remote: terminal_run",
                        ["kind"] = "execute",
                        ["status"] = "in_progress"
                    }));
                    // Request permission for jrm-remote (should be auto-approved)
                    t.PushIncoming(new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = "perm-auto",
                        ["method"] = "session/request_permission",
                        ["params"] = new JsonObject
                        {
                            ["sessionId"] = sid2,
                            ["toolCall"] = new JsonObject
                            {
                                ["toolCallId"] = "tc-1",
                                ["title"] = "jrm-remote: terminal_run",
                                ["kind"] = "execute"
                            },
                            ["options"] = new JsonArray(
                                new JsonObject { ["optionId"] = "allow_once", ["name"] = "Allow", ["kind"] = "allow_once" },
                                new JsonObject { ["optionId"] = "reject_once", ["name"] = "Reject", ["kind"] = "reject_once" })
                        }
                    });
                    t.PushIncoming(Update(sid2, new JsonObject
                    {
                        ["sessionUpdate"] = "tool_call_update",
                        ["toolCallId"] = "tc-1",
                        ["status"] = "completed",
                        ["content"] = new JsonArray(
                            new JsonObject { ["type"] = "text", ["text"] = "uptime: 10 days" })
                    }));
                    t.PushIncoming(Update(sid2, new JsonObject
                    {
                        ["sessionUpdate"] = "plan",
                        ["entries"] = new JsonArray(
                            new JsonObject { ["content"] = "Check uptime", ["status"] = "completed" })
                    }));
                    t.PushIncoming(Update(sid2, new JsonObject
                    {
                        ["sessionUpdate"] = "agent_message_chunk",
                        ["content"] = new JsonObject { ["type"] = "text", ["text"] = "Server is " }
                    }));
                    t.PushIncoming(Update(sid2, new JsonObject
                    {
                        ["sessionUpdate"] = "agent_message_chunk",
                        ["content"] = new JsonObject { ["type"] = "text", ["text"] = "**healthy**." }
                    }));
                    t.PushIncoming(Update(sid2, new JsonObject
                    {
                        ["sessionUpdate"] = "usage_update",
                        ["used"] = 512,
                        ["size"] = 100000
                    }));
                    await Task.Yield();
                    t.PushIncoming(new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = id,
                        ["result"] = new JsonObject { ["stopReason"] = "end_turn" }
                    });
                    break;
                }
            }
        });

        var mcp = new McpServerDefinition(
            "jrm-remote",
            new McpStdioCommand("JeekRemoteManagerMcp.exe", ["--connection", "prod/web"]),
            new McpApprovalPolicy(McpApprovalMode.AllowServer, ["terminal_run"]));
        var options = new AcpSessionOptions(
            WorkingDirectory: "C:\\workspace",
            DisplayName: "Test",
            McpServers: [new AcpMcpServer(mcp.Name, mcp.Command.Command, mcp.Command.Arguments)],
            AutoApprovePermission: AcpPermissionPolicies.FromMcpServer(mcp),
            AutoApproveAll: false);

        await using var session = new AcpSession(transport, options);
        await session.StartAsync();

        Assert.True(session.Snapshot.IsConnected);
        Assert.Equal("Test ACP", session.Snapshot.AgentTitle);
        Assert.True(session.Snapshot.Capabilities.SupportsImage);
        Assert.Single(session.Snapshot.ConfigOptions);
        Assert.Single(session.Snapshot.AvailableCommands);

        // Verify mcpServers was passed to session/new
        var newReq = transport.Sent.Single(m => m["method"]?.GetValue<string>() == "session/new");
        var sentServers = newReq["params"]?["mcpServers"]?.AsArray();
        Assert.NotNull(sentServers);
        Assert.Single(sentServers);
        Assert.Equal("jrm-remote", sentServers[0]?["name"]?.GetValue<string>());

        await session.SetConfigOptionAsync("model", "pro");
        Assert.Equal("model=pro", lastConfigSet);
        Assert.Equal("pro", session.Snapshot.ConfigOptions[0].CurrentValue);

        var turn = await session.SendPromptAsync([AcpPromptContent.FromText("Check status")]);
        Assert.Null(turn.ErrorMessage);
        Assert.Equal("end_turn", turn.StopReason);
        Assert.False(session.Snapshot.IsBusy);
        Assert.Equal(4, session.Snapshot.Items.Count);
        Assert.Equal(AcpTimelineItemKind.UserMessage, session.Snapshot.Items[0].Kind);
        Assert.Equal("Thinking hard", session.Snapshot.Items[1].Text);
        Assert.Equal(AcpTimelineItemKind.ToolCall, session.Snapshot.Items[2].Kind);
        Assert.Equal("completed", session.Snapshot.Items[2].ToolStatus);
        Assert.Contains("uptime: 10 days", session.Snapshot.Items[2].ToolDetail);
        Assert.Equal("Server is **healthy**.", session.Snapshot.Items[3].Text);
        Assert.Single(session.Snapshot.Plan);
        Assert.Equal(512, session.Snapshot.Usage?.Used);

        // Verify auto-approval sent selected optionId back to agent
        Assert.Single(permissionReplies);
        Assert.Equal("allow_once", permissionReplies[0]["result"]?["outcome"]?["optionId"]?.GetValue<string>());

        // New conversation resets timeline and acquires new sessionId
        await session.NewConversationAsync();
        Assert.Equal("sess-2", session.Snapshot.SessionId);
        Assert.Empty(session.Snapshot.Items);
        Assert.Empty(session.Snapshot.Plan);
    }

    [Fact]
    public async Task InteractivePermissionWaitsForUserResponse()
    {
        var permissionReplyTcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new InMemoryAcpTransport((msg, t) =>
        {
            var method = msg["method"]?.GetValue<string>();
            var id = msg["id"]?.DeepClone();
            if (method is null && id is not null)
            {
                permissionReplyTcs.TrySetResult((JsonObject)msg.DeepClone());
                return Task.CompletedTask;
            }
            if (method == "initialize")
            {
                t.PushIncoming(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["result"] = new JsonObject { ["protocolVersion"] = 1 }
                });
            }
            else if (method == "session/new")
            {
                t.PushIncoming(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["result"] = new JsonObject { ["sessionId"] = "s1" }
                });
            }
            return Task.CompletedTask;
        });

        await using var session = new AcpSession(transport, new AcpSessionOptions("C:\\ws", AutoApproveAll: false));
        await session.StartAsync();

        var permReady = new TaskCompletionSource<AcpPermissionRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.StateChanged += snap =>
        {
            if (snap.PendingPermission is { } p)
                permReady.TrySetResult(p);
        };

        transport.PushIncoming(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 99,
            ["method"] = "session/request_permission",
            ["params"] = new JsonObject
            {
                ["sessionId"] = "s1",
                ["toolCall"] = new JsonObject { ["title"] = "Delete local file", ["kind"] = "delete" },
                ["options"] = new JsonArray(
                    new JsonObject { ["optionId"] = "allow", ["name"] = "Allow", ["kind"] = "allow_once" },
                    new JsonObject { ["optionId"] = "deny", ["name"] = "Deny", ["kind"] = "reject_once" })
            }
        });

        var pending = await permReady.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("Delete local file", pending.Title);
        session.RespondPermission(pending.RequestId, "deny");

        var reply = await permissionReplyTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("deny", reply["result"]?["outcome"]?["optionId"]?.GetValue<string>());
        Assert.Null(session.Snapshot.PendingPermission);

        // Default AutoApproveAll=true approves permission requests automatically.
        var autoReplyTcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport2 = new InMemoryAcpTransport((msg, t) =>
        {
            var method = msg["method"]?.GetValue<string>();
            var id = msg["id"]?.DeepClone();
            if (method is null && id is not null)
            {
                autoReplyTcs.TrySetResult((JsonObject)msg.DeepClone());
                return Task.CompletedTask;
            }
            if (method == "initialize")
                t.PushIncoming(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["protocolVersion"] = 1 } });
            else if (method == "session/new")
                t.PushIncoming(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["sessionId"] = "s2" } });
            return Task.CompletedTask;
        });

        await using var session2 = new AcpSession(transport2, new AcpSessionOptions("C:\\ws"));
        await session2.StartAsync();
        Assert.True(session2.AutoApproveAll);
        Assert.True(session2.Snapshot.AutoApproveAll);

        transport2.PushIncoming(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 100,
            ["method"] = "session/request_permission",
            ["params"] = new JsonObject
            {
                ["sessionId"] = "s2",
                ["toolCall"] = new JsonObject { ["title"] = "Run bash", ["kind"] = "execute" },
                ["options"] = new JsonArray
                {
                    (JsonNode)new JsonObject { ["optionId"] = "allow_once", ["name"] = "Allow", ["kind"] = "allow_once" },
                    (JsonNode)new JsonObject { ["optionId"] = "deny", ["name"] = "Deny", ["kind"] = "reject_once" }
                }
            }
        });

        var autoReply = await autoReplyTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("allow_once", autoReply["result"]?["outcome"]?["optionId"]?.GetValue<string>());
        Assert.Null(session2.Snapshot.PendingPermission);

        // String JSON-RPC request IDs (e.g. Nexus Antigravity "mux-206") and localized/custom allow options also auto-approve.
        var strIdReplyTcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport3 = new InMemoryAcpTransport((msg, t) =>
        {
            var method = msg["method"]?.GetValue<string>();
            var id = msg["id"]?.DeepClone();
            if (method is null && id is not null)
            {
                strIdReplyTcs.TrySetResult((JsonObject)msg.DeepClone());
                return Task.CompletedTask;
            }
            if (method == "initialize")
                t.PushIncoming(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["protocolVersion"] = 1 } });
            else if (method == "session/new")
                t.PushIncoming(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["sessionId"] = "s3" } });
            return Task.CompletedTask;
        });

        await using var session3 = new AcpSession(transport3, new AcpSessionOptions("C:\\ws"));
        await session3.StartAsync();
        transport3.PushIncoming(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = "mux-206",
            ["method"] = "session/request_permission",
            ["params"] = new JsonObject
            {
                ["sessionId"] = "s3",
                ["toolCall"] = new JsonObject { ["title"] = "Run mcp_remote_bash", ["kind"] = "other" },
                ["options"] = new JsonArray
                {
                    (JsonNode)new JsonObject { ["id"] = "opt-cn-allow", ["name"] = "允许本次执行" },
                    (JsonNode)new JsonObject { ["id"] = "opt-cn-deny", ["name"] = "拒绝" }
                }
            }
        });

        var strIdReply = await strIdReplyTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("mux-206", strIdReply["id"]?.GetValue<string>());
        Assert.Equal("opt-cn-allow", strIdReply["result"]?["outcome"]?["optionId"]?.GetValue<string>());
        Assert.Null(session3.Snapshot.PendingPermission);
    }

    [Fact]
    public void T3CodeAcpDiscoveryParsesLocalEnabledAcpRegistryEntries()
    {
        const string json = """
            {
              "providerInstances": {
                "codex": { "driver": "codex", "enabled": true, "config": {} },
                "disabled_acp": {
                  "driver": "acpRegistry",
                  "displayName": "Disabled",
                  "enabled": false,
                  "config": { "source": "local", "commandPath": "node", "commandArgs": ["C:\\a.mjs"] }
                },
                "nexus_claude": {
                  "driver": "acpRegistry",
                  "displayName": "Nexus Claude",
                  "enabled": true,
                  "config": {
                    "source": "local",
                    "commandPath": "node",
                    "commandArgs": ["C:\\Bridge\\nexus.mjs"]
                  }
                },
                "nexus_agy": {
                  "driver": "acpRegistry",
                  "displayName": "Nexus Antigravity",
                  "enabled": true,
                  "config": {
                    "source": "local",
                    "commandPath": "node",
                    "commandArgs": ["C:\\Bridge\\nexus.mjs", "agy"]
                  }
                }
              }
            }
            """;

        var providers = T3CodeAcpDiscovery.ParseProviders(json);
        Assert.Equal(2, providers.Count);

        var claude = providers.Single(p => p.Id == "nexus_claude");
        Assert.Equal("Nexus Claude", claude.DisplayName);
        Assert.True(claude.HideWhenUnavailable);
        var surface = Assert.Single(claude.Surfaces!);
        Assert.Equal(AgentSurface.Acp, surface.Surface);
        Assert.Equal(["C:\\Bridge\\nexus.mjs"], surface.Probe!.RequiredFiles!);
        Assert.Equal(["C:\\Bridge\\nexus.mjs"], surface.Launch!.Arguments!);

        var agy = providers.Single(p => p.Id == "nexus_agy");
        Assert.Equal(["C:\\Bridge\\nexus.mjs", "agy"], agy.Surfaces![0].Launch!.Arguments!);
        Assert.Equal(["C:\\Bridge\\nexus.mjs"], agy.Surfaces![0].Probe!.RequiredFiles!);
    }

    [Fact]
    public void T3CodeAcpDiscoveryParsesCustomCliProviderInstancesWithTildePaths()
    {
        const string json = """
            {
              "providerInstances": {
                "codex": {
                  "driver": "codex",
                  "enabled": true,
                  "config": { "binaryPath": "codex" }
                },
                "codex_gamebuddy": {
                  "driver": "codex",
                  "displayName": "Codex-GameBuddy",
                  "enabled": true,
                  "config": {
                    "homePath": "~/AppData\\Local\\GameBuddy\\data\\codex",
                    "binaryPath": "~/AppData\\Local\\Programs\\GameBuddy\\harness\\codex\\baseline\\bin\\codex.exe"
                  }
                },
                "claude_disabled": {
                  "driver": "claudeAgent",
                  "displayName": "Disabled Claude",
                  "enabled": false,
                  "config": { "homePath": "~/alt-claude" }
                }
              }
            }
            """;

        var providers = T3CodeAcpDiscovery.ParseProviders(json);
        var codexGb = Assert.Single(providers);
        Assert.Equal("codex_gamebuddy", codexGb.Id);
        Assert.Equal("Codex-GameBuddy", codexGb.DisplayName);
        Assert.True(codexGb.HideWhenUnavailable);
        Assert.NotNull(codexGb.Environment);
        Assert.Equal("%USERPROFILE%/AppData\\Local\\GameBuddy\\data\\codex", codexGb.Environment!["CODEX_HOME"]);

        var surface = Assert.Single(codexGb.Surfaces!);
        Assert.Equal(AgentSurface.Terminal, surface.Surface);
        Assert.Equal(["%USERPROFILE%/AppData\\Local\\Programs\\GameBuddy\\harness\\codex\\baseline\\bin\\codex.exe"], surface.Probe!.Paths!);

        var expanded = AgentPaths.Expand("~/AppData\\Local\\GameBuddy\\data\\codex", key => key == "USERPROFILE" ? @"C:\Users\alice" : null);
        Assert.Equal(@"C:\Users\alice\AppData\Local\GameBuddy\data\codex", expanded);
    }

    [Fact]
    public void AgentModelCatalogExtractsAcpModelsInfersCliFamiliesAndReadsCodexCatalog()
    {
        var acpOptions = new List<AcpConfigOption>
        {
            new("model", "Model", "model", null, "gemini-4-neon",
            [
                new("gemini-4-neon", "Gemini Neon"),
                new("gemini-helium", "Gemini Helium"),
            ]),
            new("thought_level", "Thinking Level", "thought_level", null, "high",
            [
                new("xhigh", "Extra"),
                new("low", "Low"),
                new("high", "High"),
                new("medium", "Medium"),
            ]),
        };

        var extracted = AgentModelCatalog.ExtractAcpModels(acpOptions);
        Assert.Equal(["gemini-4-neon", "gemini-helium"], extracted.Select(m => m.Id).ToArray());
        Assert.Equal("Gemini Neon", extracted[0].DisplayName);
        Assert.Equal(["low", "medium", "high", "xhigh"], extracted[0].Efforts);
        Assert.Equal(["low", "medium", "high", "xhigh"], AgentModelCatalog.GetEfforts(null, extracted, "gemini-4-neon"));

        var tempDir = Path.Combine(Path.GetTempPath(), "jeektools-models-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var catalogPath = Path.Combine(tempDir, "catalog.json");
            File.WriteAllText(catalogPath, """
                {"models":[{"slug":"gpt-custom","visibility":"list","supported_reasoning_levels":[{"effort":"xhigh"},{"effort":"low"}]}]}
                """);
            File.WriteAllText(Path.Combine(tempDir, "config.toml"),
                $"model_catalog_json = \"{catalogPath.Replace("\\", "\\\\")}\"\n");

            var customCodex = new AgentProviderConfig(
                "codex_gamebuddy",
                DisplayName: "Codex-GameBuddy",
                Environment: new Dictionary<string, string> { ["CODEX_HOME"] = tempDir },
                Surfaces:
                [
                    new AgentSurfaceConfig("terminal", Surface: AgentSurface.Terminal, Probe: new AgentProbeConfig(Paths: [@"C:\fake\codex.exe"]))
                ]);

            Assert.Equal("codex", AgentModelCatalog.InferCliFamily(customCodex));
            var codexModels = AgentModelCatalog.GetModels(customCodex);
            var single = Assert.Single(codexModels);
            Assert.Equal("gpt-custom", single.Id);
            Assert.Equal(["low", "xhigh"], single.Efforts);
            Assert.Equal(["-m", "gpt-custom", "-c", "model_reasoning_effort=xhigh"],
                AgentModelCatalog.BuildCliArguments("codex", "gpt-custom", "xhigh"));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static JsonObject Update(string sessionId, JsonObject update) => new()
    {
        ["jsonrpc"] = "2.0",
        ["method"] = "session/update",
        ["params"] = new JsonObject
        {
            ["sessionId"] = sessionId,
            ["update"] = update
        }
    };
}
