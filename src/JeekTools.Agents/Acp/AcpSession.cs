using System.Text;
using System.Text.Json.Nodes;

namespace JeekTools.Agents.Acp;

/// <summary>
/// Stateful ACP session controller that aggregates streaming <c>session/update</c> notifications,
/// config options, plans, and permission requests into an immutable UI-friendly snapshot.
/// </summary>
public sealed class AcpSession : IAgentAcpSession
{
    private readonly AcpClient _client;
    private readonly AcpSessionOptions _options;
    private readonly Lock _stateGate = new();
    private readonly List<AcpTimelineItem> _items = [];
    private readonly Dictionary<string, int> _toolIndexById = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _turnGate = new(1, 1);

    private string? _sessionId;
    private string _agentTitle;
    private bool _isConnected;
    private bool _isBusy;
    private AcpCapabilities _capabilities = new();
    private List<AcpConfigOption> _configOptions = [];
    private List<AcpSlashCommand> _availableCommands = [];
    private List<AcpPlanEntry> _plan = [];
    private AcpUsageInfo? _usage;
    private AcpPermissionRequest? _pendingPermission;
    private TaskCompletionSource<string?>? _pendingPermissionTcs;
    private string? _errorMessage;
    private bool _autoApproveAll;
    private long _itemSeq;
    private int _disposed;

    public AcpSessionSnapshot Snapshot { get; private set; }
    public event Action<AcpSessionSnapshot>? StateChanged;
    public event Action<int>? Exited;

    public bool AutoApproveAll
    {
        get
        {
            lock (_stateGate) return _autoApproveAll;
        }
        set
        {
            TaskCompletionSource<string?>? pendingTcs = null;
            string? approveOption = null;
            Mutate(() =>
            {
                _autoApproveAll = value;
                if (value && _pendingPermission is { } pending
                    && AcpPermissionPolicies.SelectAllowOption(pending) is { Length: > 0 } opt)
                {
                    pendingTcs = _pendingPermissionTcs;
                    approveOption = opt;
                    _pendingPermission = null;
                    _pendingPermissionTcs = null;
                }
            });
            pendingTcs?.TrySetResult(approveOption);
        }
    }

    public AcpSession(IAcpTransport transport, AcpSessionOptions options)
    {
        _options = options;
        _agentTitle = options.DisplayName;
        _autoApproveAll = options.AutoApproveAll;
        _client = new AcpClient(transport)
        {
            RequestHandler = HandleClientRequestAsync
        };
        _client.NotificationReceived += OnNotification;
        _client.Exited += OnClientExited;
        Snapshot = BuildSnapshotLocked();
    }

    public string GetRecentStderr(int maxChars = 1200) => _client.GetRecentStderr(maxChars);

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        var initResult = await _client.InitializeAsync(
            _options.ClientName,
            _options.ClientVersion,
            supportFs: false,
            supportTerminal: false,
            cancellationToken).ConfigureAwait(false);

        var capabilities = ParseCapabilities(initResult["agentCapabilities"] as JsonObject);
        var title = initResult["agentInfo"]?["title"]?.GetValue<string>()
            ?? initResult["agentInfo"]?["name"]?.GetValue<string>()
            ?? _options.DisplayName;

        var sessionResult = await _client.NewSessionAsync(
            _options.WorkingDirectory,
            _options.McpServers,
            cancellationToken).ConfigureAwait(false);

        ApplyNewSessionResult(sessionResult, title, capabilities);
    }

    public async Task NewConversationAsync(CancellationToken cancellationToken = default)
    {
        if (!_isConnected)
            throw new InvalidOperationException("ACP session is not connected.");

        if (_isBusy && _sessionId is not null)
            await CancelTurnAsync(cancellationToken).ConfigureAwait(false);

        await _turnGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            CancelPendingPermissionLocked();
            var sessionResult = await _client.NewSessionAsync(
                _options.WorkingDirectory,
                _options.McpServers,
                cancellationToken).ConfigureAwait(false);

            lock (_stateGate)
            {
                _items.Clear();
                _toolIndexById.Clear();
                _plan.Clear();
                _usage = null;
                _errorMessage = null;
            }
            ApplyNewSessionResult(sessionResult, _agentTitle, _capabilities);
        }
        finally
        {
            _turnGate.Release();
        }
    }

    public async Task<AcpTurnResult> SendPromptAsync(
        IReadOnlyList<AcpPromptContent> contents,
        CancellationToken cancellationToken = default)
    {
        if (contents.Count == 0)
            return new("empty");

        await _turnGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var sessionId = _sessionId ?? throw new InvalidOperationException("ACP session is not initialized.");
            var displayText = string.Join("\n", contents
                .Where(c => string.Equals(c.Kind, "text", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(c.Text))
                .Select(c => c.Text));
            var imageCount = contents.Count(c => string.Equals(c.Kind, "image", StringComparison.OrdinalIgnoreCase));

            Mutate(() =>
            {
                FinishStreamingLocked();
                _errorMessage = null;
                _isBusy = true;
                _items.Add(new AcpTimelineItem(
                    NextId("user"),
                    AcpTimelineItemKind.UserMessage,
                    displayText,
                    ImageCount: imageCount,
                    Timestamp: DateTimeOffset.Now));
            });

            try
            {
                var result = await _client.PromptAsync(sessionId, contents, cancellationToken).ConfigureAwait(false);
                var stopReason = result["stopReason"]?.GetValue<string>() ?? "end_turn";
                Mutate(() =>
                {
                    FinishStreamingLocked();
                    _isBusy = false;
                });
                return new(stopReason);
            }
            catch (OperationCanceledException)
            {
                Mutate(() =>
                {
                    FinishStreamingLocked();
                    _isBusy = false;
                });
                return new("cancelled");
            }
            catch (Exception ex)
            {
                Mutate(() =>
                {
                    FinishStreamingLocked();
                    _isBusy = false;
                    _errorMessage = ex.Message;
                    _items.Add(new AcpTimelineItem(
                        NextId("err"),
                        AcpTimelineItemKind.SystemNotice,
                        ex.Message,
                        IsError: true,
                        Timestamp: DateTimeOffset.Now));
                });
                return new("error", ex.Message);
            }
        }
        finally
        {
            _turnGate.Release();
        }
    }

    public async Task CancelTurnAsync(CancellationToken cancellationToken = default)
    {
        var sessionId = _sessionId;
        if (string.IsNullOrEmpty(sessionId))
            return;

        Mutate(CancelPendingPermissionLocked);
        try
        {
            await _client.CancelAsync(sessionId, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Ignore cancel races when process is already exiting.
        }
    }

    public async Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default)
    {
        var sessionId = _sessionId ?? throw new InvalidOperationException("ACP session is not initialized.");
        JsonObject? result = null;
        try
        {
            result = await _client.SetConfigOptionAsync(sessionId, configId, value, cancellationToken).ConfigureAwait(false);
        }
        catch (AcpProtocolException ex) when (ex.Code == -32601 && string.Equals(configId, "mode", StringComparison.OrdinalIgnoreCase))
        {
            await _client.SetModeAsync(sessionId, value, cancellationToken).ConfigureAwait(false);
        }

        Mutate(() =>
        {
            if (result?["configOptions"] is JsonArray updated)
            {
                _configOptions = ParseConfigOptions(updated);
                return;
            }

            for (var i = 0; i < _configOptions.Count; i++)
            {
                if (string.Equals(_configOptions[i].Id, configId, StringComparison.OrdinalIgnoreCase))
                {
                    _configOptions[i] = _configOptions[i] with { CurrentValue = value };
                    break;
                }
            }
        });
    }

    public void RespondPermission(string requestId, string? optionId)
    {
        TaskCompletionSource<string?>? tcs = null;
        Mutate(() =>
        {
            if (_pendingPermission is null
                || !string.Equals(_pendingPermission.RequestId, requestId, StringComparison.Ordinal))
            {
                return;
            }

            tcs = _pendingPermissionTcs;
            _pendingPermission = null;
            _pendingPermissionTcs = null;
        });
        tcs?.TrySetResult(optionId);
    }

    private void ApplyNewSessionResult(JsonObject sessionResult, string title, AcpCapabilities capabilities)
    {
        var sessionId = sessionResult["sessionId"]?.GetValue<string>()
            ?? throw new InvalidOperationException("ACP session/new response did not include sessionId.");

        var configOptions = ParseConfigOptions(sessionResult["configOptions"] as JsonArray);
        if (configOptions.Count == 0)
            configOptions = SynthesizeLegacyConfigOptions(sessionResult);

        Mutate(() =>
        {
            _sessionId = sessionId;
            _agentTitle = string.IsNullOrWhiteSpace(title) ? _options.DisplayName : title;
            _capabilities = capabilities;
            _configOptions = configOptions;
            _isConnected = true;
            _isBusy = false;
            _errorMessage = null;
        });
    }

    private void OnNotification(string method, JsonObject? parameters)
    {
        if (!string.Equals(method, "session/update", StringComparison.Ordinal) || parameters is null)
            return;

        var incomingSession = parameters["sessionId"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(incomingSession) && !string.IsNullOrEmpty(_sessionId)
            && !string.Equals(incomingSession, _sessionId, StringComparison.Ordinal))
        {
            return;
        }

        if (parameters["update"] is not JsonObject update)
            return;

        var kind = update["sessionUpdate"]?.GetValue<string>();
        if (string.IsNullOrEmpty(kind))
            return;

        Mutate(() => ApplySessionUpdateLocked(kind, update));
    }

    private void ApplySessionUpdateLocked(string kind, JsonObject update)
    {
        switch (kind)
        {
            case "agent_message_chunk":
            {
                var text = ExtractContentText(update["content"]);
                if (!string.IsNullOrEmpty(text))
                    AppendStreamingTextLocked(AcpTimelineItemKind.AssistantMessage, text);
                break;
            }
            case "agent_thought_chunk":
            {
                var text = ExtractContentText(update["content"]);
                if (!string.IsNullOrEmpty(text))
                    AppendStreamingTextLocked(AcpTimelineItemKind.Thought, text);
                break;
            }
            case "user_message_chunk":
            {
                var text = ExtractContentText(update["content"]);
                if (!string.IsNullOrEmpty(text))
                    AppendStreamingTextLocked(AcpTimelineItemKind.UserMessage, text);
                break;
            }
            case "tool_call":
            case "tool_call_update":
                UpsertToolCallLocked(update);
                break;
            case "plan":
                _plan = ParsePlan(update["entries"] as JsonArray);
                break;
            case "available_commands_update":
                _availableCommands = ParseCommands(update["availableCommands"] as JsonArray);
                break;
            case "config_option_update":
                if (update["configOptions"] is JsonArray opts)
                    _configOptions = ParseConfigOptions(opts);
                break;
            case "current_mode_update":
                if (update["currentModeId"]?.GetValue<string>() is { Length: > 0 } modeId)
                {
                    for (var i = 0; i < _configOptions.Count; i++)
                    {
                        if (string.Equals(_configOptions[i].Category, "mode", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(_configOptions[i].Id, "mode", StringComparison.OrdinalIgnoreCase))
                        {
                            _configOptions[i] = _configOptions[i] with { CurrentValue = modeId };
                            break;
                        }
                    }
                }
                break;
            case "usage_update":
                var used = GetInt64(update["used"]);
                var size = GetInt64(update["size"]);
                if (size > 0 || used > 0)
                    _usage = new AcpUsageInfo(used, size);
                break;
        }
    }

    private void AppendStreamingTextLocked(AcpTimelineItemKind kind, string chunk)
    {
        if (_items.Count > 0 && _items[^1].Kind == kind && _items[^1].IsStreaming)
        {
            var last = _items[^1];
            _items[^1] = last with { Text = last.Text + chunk };
            return;
        }

        FinishStreamingLocked();
        _items.Add(new AcpTimelineItem(
            NextId(kind.ToString().ToLowerInvariant()),
            kind,
            chunk,
            IsStreaming: true,
            Timestamp: DateTimeOffset.Now));
    }

    private void UpsertToolCallLocked(JsonObject update)
    {
        var toolCallId = update["toolCallId"]?.GetValue<string>() ?? NextId("tool");
        var title = update["title"]?.GetValue<string>();
        var toolKind = update["kind"]?.GetValue<string>();
        var status = update["status"]?.GetValue<string>();
        var detail = ExtractToolDetail(update);

        if (_toolIndexById.TryGetValue(toolCallId, out var existingIndex) && existingIndex < _items.Count)
        {
            var current = _items[existingIndex];
            var mergedDetail = string.IsNullOrWhiteSpace(detail)
                ? current.ToolDetail
                : string.IsNullOrWhiteSpace(current.ToolDetail) || detail.Length >= current.ToolDetail.Length
                    ? detail
                    : $"{current.ToolDetail}\n{detail}";
            var resolvedStatus = !string.IsNullOrWhiteSpace(status) ? status : current.ToolStatus;
            _items[existingIndex] = current with
            {
                Title = !string.IsNullOrWhiteSpace(title) ? title : current.Title,
                ToolKind = !string.IsNullOrWhiteSpace(toolKind) ? toolKind : current.ToolKind,
                ToolStatus = resolvedStatus,
                ToolDetail = mergedDetail,
                IsStreaming = string.Equals(resolvedStatus, "in_progress", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(resolvedStatus, "pending", StringComparison.OrdinalIgnoreCase),
                IsError = string.Equals(resolvedStatus, "failed", StringComparison.OrdinalIgnoreCase)
            };
            return;
        }

        FinishStreamingLocked();
        var itemStatus = string.IsNullOrWhiteSpace(status) ? "in_progress" : status;
        var item = new AcpTimelineItem(
            toolCallId,
            AcpTimelineItemKind.ToolCall,
            "",
            Title: string.IsNullOrWhiteSpace(title) ? "Tool call" : title,
            ToolKind: toolKind,
            ToolStatus: itemStatus,
            ToolDetail: detail,
            IsStreaming: string.Equals(itemStatus, "in_progress", StringComparison.OrdinalIgnoreCase)
                || string.Equals(itemStatus, "pending", StringComparison.OrdinalIgnoreCase),
            IsError: string.Equals(itemStatus, "failed", StringComparison.OrdinalIgnoreCase),
            Timestamp: DateTimeOffset.Now);
        _toolIndexById[toolCallId] = _items.Count;
        _items.Add(item);
    }

    private void FinishStreamingLocked()
    {
        for (var i = _items.Count - 1; i >= 0; i--)
        {
            if (_items[i].Kind is AcpTimelineItemKind.AssistantMessage or AcpTimelineItemKind.Thought or AcpTimelineItemKind.UserMessage
                && _items[i].IsStreaming)
            {
                _items[i] = _items[i] with { IsStreaming = false };
            }
        }
    }

    private async Task<JsonNode?> HandleClientRequestAsync(string method, JsonObject? parameters, CancellationToken cancellationToken)
    {
        if (!string.Equals(method, "session/request_permission", StringComparison.Ordinal))
            throw new AcpProtocolException(-32601, $"Client method not supported: {method}");

        var request = ParsePermissionRequest(parameters);
        var autoOptionId = AutoApproveAll
            ? AcpPermissionPolicies.SelectAllowOption(request)
            : _options.AutoApprovePermission?.Invoke(request);
        if (autoOptionId is { Length: > 0 }
            && request.Options.Any(o => string.Equals(o.OptionId, autoOptionId, StringComparison.Ordinal)))
        {
            return new JsonObject
            {
                ["outcome"] = new JsonObject
                {
                    ["outcome"] = "selected",
                    ["optionId"] = autoOptionId
                }
            };
        }

        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Mutate(() =>
        {
            CancelPendingPermissionLocked();
            _pendingPermission = request;
            _pendingPermissionTcs = tcs;
        });

        var chosen = await tcs.Task.ConfigureAwait(false);
        if (string.IsNullOrEmpty(chosen))
        {
            return new JsonObject
            {
                ["outcome"] = new JsonObject { ["outcome"] = "cancelled" }
            };
        }

        return new JsonObject
        {
            ["outcome"] = new JsonObject
            {
                ["outcome"] = "selected",
                ["optionId"] = chosen
            }
        };
    }

    private void CancelPendingPermissionLocked()
    {
        var tcs = _pendingPermissionTcs;
        _pendingPermission = null;
        _pendingPermissionTcs = null;
        tcs?.TrySetResult(null);
    }

    private void OnClientExited(int exitCode)
    {
        Mutate(() =>
        {
            CancelPendingPermissionLocked();
            FinishStreamingLocked();
            _isConnected = false;
            _isBusy = false;
        });
        Exited?.Invoke(exitCode);
    }

    private void Mutate(Action action)
    {
        AcpSessionSnapshot next;
        lock (_stateGate)
        {
            action();
            next = BuildSnapshotLocked();
            Snapshot = next;
        }
        StateChanged?.Invoke(next);
    }

    private AcpSessionSnapshot BuildSnapshotLocked() => new(
        _sessionId,
        _agentTitle,
        _isConnected,
        _isBusy,
        _capabilities,
        _configOptions.ToArray(),
        _availableCommands.ToArray(),
        _plan.ToArray(),
        _usage,
        _items.ToArray(),
        _pendingPermission,
        _errorMessage,
        _autoApproveAll);

    private string NextId(string prefix) => $"{prefix}-{Interlocked.Increment(ref _itemSeq)}";

    private static AcpCapabilities ParseCapabilities(JsonObject? cap)
    {
        if (cap is null)
            return new();

        var prompt = cap["promptCapabilities"] as JsonObject;
        var mcp = cap["mcpCapabilities"] as JsonObject;
        return new(
            LoadSession: GetBool(cap["loadSession"]) || GetBool(cap["load_session"]),
            SupportsImage: GetBool(prompt?["image"]),
            SupportsEmbeddedContext: GetBool(prompt?["embeddedContext"]),
            SupportsHttpMcp: GetBool(mcp?["http"]),
            SupportsSseMcp: GetBool(mcp?["sse"]),
            SupportsAcpMcp: GetBool(mcp?["acp"]));
    }

    private static List<AcpConfigOption> ParseConfigOptions(JsonArray? array)
    {
        var list = new List<AcpConfigOption>();
        if (array is null)
            return list;

        foreach (var node in array)
        {
            if (node is not JsonObject obj)
                continue;
            var id = obj["id"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(id))
                continue;
            var name = obj["name"]?.GetValue<string>() ?? id;
            var category = obj["category"]?.GetValue<string>();
            var description = obj["description"]?.GetValue<string>();
            var currentValue = obj["currentValue"]?.GetValue<string>() ?? "";
            var choices = new List<AcpConfigChoice>();
            if (obj["options"] is JsonArray optArray)
            {
                foreach (var opt in optArray)
                {
                    if (opt is not JsonObject optObj)
                        continue;
                    if (optObj["options"] is JsonArray grouped)
                    {
                        foreach (var sub in grouped)
                            AddChoice(choices, sub as JsonObject);
                    }
                    else
                    {
                        AddChoice(choices, optObj);
                    }
                }
            }
            if (choices.Count > 0)
                list.Add(new AcpConfigOption(id, name, category, description, currentValue, choices));
        }

        return list;
    }

    private static void AddChoice(List<AcpConfigChoice> target, JsonObject? optObj)
    {
        if (optObj is null)
            return;
        var val = optObj["value"]?.GetValue<string>();
        if (string.IsNullOrEmpty(val))
            return;
        var label = optObj["name"]?.GetValue<string>() ?? val;
        var desc = optObj["description"]?.GetValue<string>();
        target.Add(new AcpConfigChoice(val, label, desc));
    }

    private static List<AcpConfigOption> SynthesizeLegacyConfigOptions(JsonObject sessionResult)
    {
        var list = new List<AcpConfigOption>();
        if (sessionResult["models"] is JsonObject models
            && models["availableModels"] is JsonArray availableModels)
        {
            var choices = new List<AcpConfigChoice>();
            foreach (var item in availableModels)
            {
                if (item is not JsonObject m) continue;
                var id = m["modelId"]?.GetValue<string>();
                if (string.IsNullOrEmpty(id)) continue;
                choices.Add(new AcpConfigChoice(id, m["name"]?.GetValue<string>() ?? id, m["description"]?.GetValue<string>()));
            }
            if (choices.Count > 0)
            {
                var current = models["currentModelId"]?.GetValue<string>() ?? choices[0].Value;
                list.Add(new AcpConfigOption("model", "Model", "model", null, current, choices));
            }
        }

        if (sessionResult["modes"] is JsonObject modes
            && modes["availableModes"] is JsonArray availableModes)
        {
            var choices = new List<AcpConfigChoice>();
            foreach (var item in availableModes)
            {
                if (item is not JsonObject m) continue;
                var id = m["id"]?.GetValue<string>();
                if (string.IsNullOrEmpty(id)) continue;
                choices.Add(new AcpConfigChoice(id, m["name"]?.GetValue<string>() ?? id, m["description"]?.GetValue<string>()));
            }
            if (choices.Count > 0)
            {
                var current = modes["currentModeId"]?.GetValue<string>() ?? choices[0].Value;
                list.Add(new AcpConfigOption("mode", "Mode", "mode", null, current, choices));
            }
        }

        return list;
    }

    private static List<AcpPlanEntry> ParsePlan(JsonArray? entries)
    {
        var list = new List<AcpPlanEntry>();
        if (entries is null)
            return list;
        foreach (var node in entries)
        {
            if (node is not JsonObject obj)
                continue;
            var content = obj["content"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(content))
                continue;
            list.Add(new AcpPlanEntry(
                content,
                obj["status"]?.GetValue<string>() ?? "pending",
                obj["priority"]?.GetValue<string>()));
        }
        return list;
    }

    private static List<AcpSlashCommand> ParseCommands(JsonArray? array)
    {
        var list = new List<AcpSlashCommand>();
        if (array is null)
            return list;
        foreach (var node in array)
        {
            if (node is not JsonObject obj)
                continue;
            var name = obj["name"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(name))
                continue;
            var desc = obj["description"]?.GetValue<string>() ?? "";
            var hint = obj["input"]?["hint"]?.GetValue<string>();
            list.Add(new AcpSlashCommand(name, desc, hint));
        }
        return list;
    }

    private AcpPermissionRequest ParsePermissionRequest(JsonObject? parameters)
    {
        var sessionId = parameters?["sessionId"]?.GetValue<string>() ?? _sessionId ?? "";
        var toolCall = parameters?["toolCall"] as JsonObject;
        var toolCallId = toolCall?["toolCallId"]?.GetValue<string>();
        var title = toolCall?["title"]?.GetValue<string>() ?? "Permission required";
        var kind = toolCall?["kind"]?.GetValue<string>();
        var detail = toolCall is not null ? ExtractToolDetail(toolCall) : null;
        var options = new List<AcpPermissionOption>();
        if (parameters?["options"] is JsonArray optArray)
        {
            foreach (var node in optArray)
            {
                if (node is not JsonObject obj)
                    continue;
                var optionId = obj["optionId"]?.GetValue<string>()
                    ?? obj["id"]?.GetValue<string>();
                if (string.IsNullOrEmpty(optionId))
                    continue;
                options.Add(new AcpPermissionOption(
                    optionId,
                    obj["name"]?.GetValue<string>() ?? optionId,
                    obj["kind"]?.GetValue<string>()));
            }
        }
        return new AcpPermissionRequest(NextId("perm"), sessionId, toolCallId, title, kind, detail, options);
    }

    private static string ExtractContentText(JsonNode? node)
    {
        if (node is null)
            return "";
        if (node is JsonValue v && v.TryGetValue<string>(out var plain))
            return plain;
        if (node is JsonObject obj)
        {
            if (obj["text"]?.GetValue<string>() is { } text)
                return text;
            if (obj["content"] is not null)
                return ExtractContentText(obj["content"]);
            if (string.Equals(obj["type"]?.GetValue<string>(), "diff", StringComparison.OrdinalIgnoreCase))
            {
                var path = obj["path"]?.GetValue<string>() ?? "";
                var next = obj["newText"]?.GetValue<string>() ?? "";
                return string.IsNullOrEmpty(path) ? next : $"--- {path}\n{next}";
            }
            return "";
        }
        if (node is JsonArray arr)
        {
            var sb = new StringBuilder();
            foreach (var item in arr)
            {
                var part = ExtractContentText(item);
                if (part.Length == 0) continue;
                if (sb.Length > 0) sb.AppendLine();
                sb.Append(part);
            }
            return sb.ToString();
        }
        return "";
    }

    private static string? ExtractToolDetail(JsonObject obj)
    {
        var sb = new StringBuilder();
        if (obj["rawInput"] is JsonNode rawIn)
        {
            var text = rawIn is JsonValue v && v.TryGetValue<string>(out var s) ? s : rawIn.ToJsonString();
            if (!string.IsNullOrWhiteSpace(text) && text != "{}")
                sb.AppendLine(text.Length > 600 ? text[..600] + "…" : text);
        }
        if (obj["content"] is JsonNode content)
        {
            var text = ExtractContentText(content);
            if (!string.IsNullOrWhiteSpace(text))
                sb.AppendLine(text.Length > 2000 ? text[..2000] + "…" : text);
        }
        if (obj["rawOutput"] is JsonNode rawOut)
        {
            var text = rawOut is JsonValue v && v.TryGetValue<string>(out var s) ? s : rawOut.ToJsonString();
            if (!string.IsNullOrWhiteSpace(text) && text != "{}")
                sb.AppendLine(text.Length > 2000 ? text[..2000] + "…" : text);
        }
        var result = sb.ToString().Trim();
        return result.Length == 0 ? null : result;
    }

    private static bool GetBool(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    private static long GetInt64(JsonNode? node)
    {
        if (node is not JsonValue v)
            return 0;
        if (v.TryGetValue<long>(out var l))
            return l;
        if (v.TryGetValue<int>(out var i))
            return i;
        if (v.TryGetValue<double>(out var d))
            return (long)d;
        return 0;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        Mutate(() =>
        {
            CancelPendingPermissionLocked();
            _isConnected = false;
            _isBusy = false;
        });

        _client.NotificationReceived -= OnNotification;
        _client.Exited -= OnClientExited;
        await _client.DisposeAsync().ConfigureAwait(false);
        _turnGate.Dispose();
    }
}
