using System.Text;
using System.Text.Json.Nodes;
using JeekTools.Agents.Acp;

namespace JeekTools.Agents.Api;

/// <summary>
/// Direct API-key LLM session implementing <see cref="IAgentAcpSession"/> so host apps can reuse
/// <c>AcpChatView</c> without any external CLI or ACP server. Supports OpenAI-compatible and
/// Anthropic streaming APIs, workspace <c>AGENTS.md</c> context injection, model switching,
/// permission approval, and multi-round MCP tool execution via <see cref="McpStdioClient"/>.
/// </summary>
public sealed class ApiAgentSession : IAgentAcpSession
{
    private const int MaxToolRounds = 25;

    private readonly AgentApiConfig _apiConfig;
    private readonly AcpSessionOptions _options;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Func<AcpMcpServer, string, CancellationToken, Task<IMcpToolExecutor>>? _mcpFactory;
    private readonly Lock _gate = new();

    private readonly List<LlmConversationMessage> _history = [];
    private readonly List<AcpTimelineItem> _items = [];
    private readonly List<AcpConfigOption> _configOptions = [];

    private IMcpToolExecutor? _mcp;
    private string _activeModel = "";
    private string? _systemPrompt;
    private string? _sessionId;
    private bool _isConnected;
    private bool _isBusy;
    private bool _autoApproveAll;
    private AcpUsageInfo? _usage;
    private AcpPermissionRequest? _pendingPermission;
    private TaskCompletionSource<string?>? _pendingPermissionTcs;
    private CancellationTokenSource? _activeTurnCts;
    private string? _errorMessage;
    private int _itemSeq;
    private int _disposed;
    private AcpSessionSnapshot _snapshot;

    public event Action<AcpSessionSnapshot>? StateChanged;
    public event Action<int>? Exited;

    public AcpSessionSnapshot Snapshot
    {
        get { lock (_gate) return _snapshot; }
    }

    public bool AutoApproveAll
    {
        get { lock (_gate) return _autoApproveAll; }
        set
        {
            TaskCompletionSource<string?>? pendingToApprove = null;
            string? allowOption = null;
            AcpSessionSnapshot? nextSnapshot = null;
            lock (_gate)
            {
                if (_autoApproveAll == value)
                    return;
                _autoApproveAll = value;
                if (value && _pendingPermission is { } pending && _pendingPermissionTcs is { } tcs)
                {
                    allowOption = AcpPermissionPolicies.SelectAllowOption(pending);
                    if (allowOption != null)
                    {
                        pendingToApprove = tcs;
                        _pendingPermission = null;
                        _pendingPermissionTcs = null;
                    }
                }
                _snapshot = BuildSnapshotLocked();
                nextSnapshot = _snapshot;
            }
            pendingToApprove?.TrySetResult(allowOption);
            if (nextSnapshot != null)
                StateChanged?.Invoke(nextSnapshot);
        }
    }

    public ApiAgentSession(
        AgentApiConfig apiConfig,
        AcpSessionOptions options,
        HttpClient? httpClient = null,
        Func<AcpMcpServer, string, CancellationToken, Task<IMcpToolExecutor>>? mcpFactory = null)
    {
        _apiConfig = apiConfig;
        _options = options;
        _autoApproveAll = options.AutoApproveAll;
        _mcpFactory = mcpFactory;
        if (httpClient != null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else
        {
            _http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            _ownsHttp = true;
        }

        _activeModel = ResolveModels(apiConfig).FirstOrDefault() ?? "";
        _configOptions.AddRange(BuildConfigOptions(apiConfig, _activeModel));
        _snapshot = BuildSnapshotLocked();
    }

    public string GetRecentStderr(int maxChars = 1200) =>
        (_mcp as McpStdioClient)?.GetRecentStderr(maxChars) ?? "";

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_activeModel))
            throw new InvalidOperationException("No model configured for API agent.");

        var apiKey = LlmApiClient.ResolveApiKey(_apiConfig);
        if (string.IsNullOrWhiteSpace(apiKey) && !LlmApiClient.IsLoopbackBaseUrl(_apiConfig.BaseUrl))
        {
            var envHint = !string.IsNullOrWhiteSpace(_apiConfig.ApiKeyEnv)
                ? $" (environment variable '{_apiConfig.ApiKeyEnv}' is not set)"
                : "";
            throw new InvalidOperationException($"API key is missing{envHint}.");
        }

        _systemPrompt = BuildSystemPrompt(_options.WorkingDirectory, _apiConfig.SystemPrompt);

        string? mcpWarning = null;
        if (_options.McpServers is { Count: > 0 } servers)
        {
            try
            {
                var server = servers[0];
                _mcp = _mcpFactory != null
                    ? await _mcpFactory(server, _options.WorkingDirectory, cancellationToken).ConfigureAwait(false)
                    : await McpStdioClient.ConnectAsync(server, _options.WorkingDirectory, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                mcpWarning = $"MCP unavailable (chat-only mode): {ex.Message}";
            }
        }

        Mutate(() =>
        {
            _sessionId = "api-" + Guid.NewGuid().ToString("N")[..12];
            _isConnected = true;
            _errorMessage = null;
            if (!string.IsNullOrWhiteSpace(mcpWarning))
            {
                _items.Add(new AcpTimelineItem(
                    NextId("sys"),
                    AcpTimelineItemKind.SystemNotice,
                    mcpWarning,
                    IsError: false,
                    Timestamp: DateTimeOffset.Now));
            }
        });
    }

    public Task NewConversationAsync(CancellationToken cancellationToken = default)
    {
        CancellationTokenSource? activeCts;
        lock (_gate) activeCts = _activeTurnCts;
        try { activeCts?.Cancel(); } catch (ObjectDisposedException) { }

        Mutate(() =>
        {
            _history.Clear();
            _items.Clear();
            _usage = null;
            _errorMessage = null;
            _isBusy = false;
            CancelPendingPermissionLocked();
            _sessionId = "api-" + Guid.NewGuid().ToString("N")[..12];
        });
        return Task.CompletedTask;
    }

    public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default)
    {
        if (configId.Equals("model", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(value))
        {
            Mutate(() =>
            {
                _activeModel = value.Trim();
                _configOptions.Clear();
                _configOptions.AddRange(BuildConfigOptions(_apiConfig, _activeModel));
            });
        }
        return Task.CompletedTask;
    }

    public async Task<AcpTurnResult> SendPromptAsync(
        IReadOnlyList<AcpPromptContent> contents,
        CancellationToken cancellationToken = default)
    {
        if (contents.Count == 0)
            return new("end_turn");

        using var turnCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var userText = string.Join("\n", contents.Where(c => c.Kind == "text").Select(c => c.Text ?? "")).Trim();
        var imageCount = contents.Count(c => c.Kind == "image");

        lock (_gate)
        {
            if (!_isConnected)
                throw new InvalidOperationException("API session has not been started.");
            if (_isBusy)
                throw new InvalidOperationException("Another prompt turn is already running.");
            _isBusy = true;
            _errorMessage = null;
            _activeTurnCts = turnCts;
            _items.Add(new AcpTimelineItem(
                NextId("user"),
                AcpTimelineItemKind.UserMessage,
                userText,
                ImageCount: imageCount,
                Timestamp: DateTimeOffset.Now));
            _history.Add(new LlmConversationMessage("user", Contents: contents.ToArray(), Text: userText));
            _snapshot = BuildSnapshotLocked();
        }
        StateChanged?.Invoke(Snapshot);

        var client = new LlmApiClient(_http);
        try
        {
            var tools = _mcp?.Tools ?? [];
            for (var round = 0; round < MaxToolRounds; round++)
            {
                turnCts.Token.ThrowIfCancellationRequested();

                string currentModel;
                LlmConversationMessage[] historySnapshot;
                lock (_gate)
                {
                    currentModel = _activeModel;
                    historySnapshot = _history.ToArray();
                }

                var output = await client.StreamTurnAsync(
                    _apiConfig,
                    currentModel,
                    _systemPrompt,
                    historySnapshot,
                    tools,
                    onTextDelta: delta => Mutate(() => AppendStreamingTextLocked(AcpTimelineItemKind.AssistantMessage, delta)),
                    onThoughtDelta: delta => Mutate(() => AppendStreamingTextLocked(AcpTimelineItemKind.Thought, delta)),
                    turnCts.Token).ConfigureAwait(false);

                Mutate(() =>
                {
                    FinishStreamingLocked();
                    if (output.InputTokens > 0 || output.OutputTokens > 0)
                    {
                        var prev = _usage?.Used ?? 0;
                        var total = output.InputTokens + output.OutputTokens;
                        _usage = new AcpUsageInfo(Math.Max(total, prev + output.OutputTokens), 0);
                    }
                    _history.Add(new LlmConversationMessage(
                        "assistant",
                        Text: output.Text,
                        ToolCalls: output.ToolCalls.Count > 0 ? output.ToolCalls : null));
                });

                if (output.ToolCalls.Count == 0)
                    return new("end_turn");

                var toolResults = new List<LlmToolResultMessage>();
                foreach (var call in output.ToolCalls)
                {
                    turnCts.Token.ThrowIfCancellationRequested();
                    var result = await ExecuteToolCallAsync(call, turnCts.Token).ConfigureAwait(false);
                    toolResults.Add(result);
                }

                lock (_gate)
                    _history.Add(new LlmConversationMessage("tool", ToolResults: toolResults));
            }

            Mutate(() =>
            {
                _items.Add(new AcpTimelineItem(
                    NextId("sys"),
                    AcpTimelineItemKind.SystemNotice,
                    $"Stopped after {MaxToolRounds} tool rounds.",
                    IsError: false,
                    Timestamp: DateTimeOffset.Now));
            });
            return new("max_turns");
        }
        catch (OperationCanceledException)
        {
            Mutate(FinishStreamingLocked);
            return new("cancelled");
        }
        catch (Exception ex)
        {
            Mutate(() =>
            {
                FinishStreamingLocked();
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
        finally
        {
            Mutate(() =>
            {
                FinishStreamingLocked();
                CancelPendingPermissionLocked();
                _isBusy = false;
                if (ReferenceEquals(_activeTurnCts, turnCts))
                    _activeTurnCts = null;
            });
        }
    }

    private async Task<LlmToolResultMessage> ExecuteToolCallAsync(LlmToolCall call, CancellationToken cancellationToken)
    {
        var itemId = $"tool:{call.Id}";
        var argsText = string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson.Trim();

        Mutate(() =>
        {
            FinishStreamingLocked();
            _items.Add(new AcpTimelineItem(
                itemId,
                AcpTimelineItemKind.ToolCall,
                "",
                Title: call.Name,
                ToolKind: "mcp",
                ToolStatus: "in_progress",
                ToolDetail: argsText,
                IsStreaming: true,
                Timestamp: DateTimeOffset.Now));
        });

        var approved = await CheckPermissionAsync(call, argsText, cancellationToken).ConfigureAwait(false);
        if (!approved)
        {
            Mutate(() => UpdateToolItemLocked(itemId, "failed", "Permission denied by user.", isError: true));
            return new(call.Id, call.Name, "Permission denied by user.", true);
        }

        if (_mcp == null)
        {
            Mutate(() => UpdateToolItemLocked(itemId, "failed", "No MCP server attached.", isError: true));
            return new(call.Id, call.Name, "No MCP server attached.", true);
        }

        JsonObject parsedArgs;
        try
        {
            parsedArgs = JsonNode.Parse(argsText) as JsonObject ?? new JsonObject();
        }
        catch (Exception ex)
        {
            var err = $"Invalid JSON arguments for tool '{call.Name}': {ex.Message}";
            Mutate(() => UpdateToolItemLocked(itemId, "failed", err, isError: true));
            return new(call.Id, call.Name, err, true);
        }

        var result = await _mcp.CallToolAsync(call.Name, parsedArgs, cancellationToken).ConfigureAwait(false);
        var detail = string.IsNullOrWhiteSpace(result.Content)
            ? argsText
            : $"{argsText}\n\n{result.Content}";
        Mutate(() => UpdateToolItemLocked(itemId, result.IsError ? "failed" : "completed", detail, result.IsError));
        return new(call.Id, call.Name, result.Content, result.IsError);
    }

    private async Task<bool> CheckPermissionAsync(LlmToolCall call, string argsText, CancellationToken cancellationToken)
    {
        var request = new AcpPermissionRequest(
            RequestId: NextId("perm"),
            SessionId: _sessionId ?? "",
            ToolCallId: call.Id,
            Title: call.Name,
            Kind: "mcp",
            Detail: argsText,
            Options:
            [
                new("allow", "Allow", "allow_once"),
                new("reject", "Reject", "reject_once")
            ]);

        if (AutoApproveAll)
            return true;

        if (_options.AutoApprovePermission?.Invoke(request) is { Length: > 0 } autoOption)
            return autoOption.Equals("allow", StringComparison.OrdinalIgnoreCase);

        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reg = cancellationToken.Register(() => tcs.TrySetResult(null));

        Mutate(() =>
        {
            CancelPendingPermissionLocked();
            _pendingPermission = request;
            _pendingPermissionTcs = tcs;
        });

        var chosen = await tcs.Task.ConfigureAwait(false);
        return chosen != null && chosen.Equals("allow", StringComparison.OrdinalIgnoreCase);
    }

    public Task CancelTurnAsync(CancellationToken cancellationToken = default)
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            cts = _activeTurnCts;
            CancelPendingPermissionLocked();
        }
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        return Task.CompletedTask;
    }

    public void RespondPermission(string requestId, string? optionId)
    {
        TaskCompletionSource<string?>? tcs = null;
        Mutate(() =>
        {
            if (_pendingPermission == null || _pendingPermission.RequestId != requestId)
                return;
            tcs = _pendingPermissionTcs;
            _pendingPermission = null;
            _pendingPermissionTcs = null;
        });
        tcs?.TrySetResult(optionId);
    }

    private void AppendStreamingTextLocked(AcpTimelineItemKind kind, string chunk)
    {
        if (string.IsNullOrEmpty(chunk))
            return;

        if (_items.Count > 0 && _items[^1].Kind == kind && _items[^1].IsStreaming)
        {
            var last = _items[^1];
            _items[^1] = last with { Text = last.Text + chunk };
            return;
        }

        FinishStreamingLocked();
        _items.Add(new AcpTimelineItem(
            NextId(kind == AcpTimelineItemKind.Thought ? "thought" : "msg"),
            kind,
            chunk,
            IsStreaming: true,
            Timestamp: DateTimeOffset.Now));
    }

    private void UpdateToolItemLocked(string itemId, string status, string detail, bool isError)
    {
        var idx = _items.FindLastIndex(i => i.Id == itemId);
        if (idx < 0)
            return;
        var existing = _items[idx];
        _items[idx] = existing with
        {
            ToolStatus = status,
            ToolDetail = detail,
            IsStreaming = false,
            IsError = isError
        };
    }

    private void FinishStreamingLocked()
    {
        for (var i = _items.Count - 1; i >= 0; i--)
        {
            if (_items[i].IsStreaming && _items[i].Kind is AcpTimelineItemKind.AssistantMessage or AcpTimelineItemKind.Thought)
                _items[i] = _items[i] with { IsStreaming = false };
        }
    }

    private void CancelPendingPermissionLocked()
    {
        var tcs = _pendingPermissionTcs;
        _pendingPermission = null;
        _pendingPermissionTcs = null;
        tcs?.TrySetResult(null);
    }

    private void Mutate(Action action)
    {
        AcpSessionSnapshot next;
        lock (_gate)
        {
            action();
            _snapshot = BuildSnapshotLocked();
            next = _snapshot;
        }
        StateChanged?.Invoke(next);
    }

    private AcpSessionSnapshot BuildSnapshotLocked() => new(
        _sessionId,
        _options.DisplayName,
        _isConnected,
        _isBusy,
        new AcpCapabilities(SupportsImage: true),
        _configOptions.ToArray(),
        [],
        [],
        _usage,
        _items.ToArray(),
        _pendingPermission,
        _errorMessage,
        _autoApproveAll);

    private string NextId(string prefix) => $"{prefix}-{Interlocked.Increment(ref _itemSeq)}";

    private static IReadOnlyList<string> ResolveModels(AgentApiConfig config)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(config.Model) && seen.Add(config.Model.Trim()))
            list.Add(config.Model.Trim());
        foreach (var m in config.Models ?? [])
        {
            var trimmed = m?.Trim();
            if (!string.IsNullOrWhiteSpace(trimmed) && seen.Add(trimmed))
                list.Add(trimmed);
        }
        return list;
    }

    private static IReadOnlyList<AcpConfigOption> BuildConfigOptions(AgentApiConfig config, string activeModel)
    {
        var models = ResolveModels(config);
        if (models.Count == 0)
            return [];
        var choices = models.Select(m => new AcpConfigChoice(m, m)).ToArray();
        return [new AcpConfigOption("model", "Model", "model", null, activeModel, choices)];
    }

    private static string? BuildSystemPrompt(string workingDirectory, string? customPrompt)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            var agentsMd = Path.Combine(workingDirectory, "AGENTS.md");
            try
            {
                if (File.Exists(agentsMd))
                {
                    var text = File.ReadAllText(agentsMd).Trim();
                    if (text.Length > 0)
                        sb.Append(text);
                }
            }
            catch
            {
                // Best-effort workspace instructions loading.
            }
        }

        if (!string.IsNullOrWhiteSpace(customPrompt))
        {
            if (sb.Length > 0) sb.AppendLine().AppendLine();
            sb.Append(customPrompt.Trim());
        }

        return sb.Length > 0 ? sb.ToString() : null;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        CancellationTokenSource? cts;
        lock (_gate)
        {
            cts = _activeTurnCts;
            _activeTurnCts = null;
            _isConnected = false;
            _isBusy = false;
            CancelPendingPermissionLocked();
            _snapshot = BuildSnapshotLocked();
        }
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }

        if (_mcp != null)
            await _mcp.DisposeAsync().ConfigureAwait(false);
        if (_ownsHttp)
            _http.Dispose();

        Exited?.Invoke(0);
    }
}
