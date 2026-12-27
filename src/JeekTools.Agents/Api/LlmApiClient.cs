using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using JeekTools.Agents.Acp;

namespace JeekTools.Agents.Api;

internal sealed record LlmToolCall(string Id, string Name, string ArgumentsJson);

internal sealed record LlmTurnOutput(
    string Text,
    string Thought,
    IReadOnlyList<LlmToolCall> ToolCalls,
    long InputTokens,
    long OutputTokens);

internal sealed record LlmToolResultMessage(string ToolCallId, string Name, string Content, bool IsError);

internal sealed record LlmConversationMessage(
    string Role,
    IReadOnlyList<AcpPromptContent>? Contents = null,
    string? Text = null,
    IReadOnlyList<LlmToolCall>? ToolCalls = null,
    IReadOnlyList<LlmToolResultMessage>? ToolResults = null);

/// <summary>
/// Zero-reflection, Native-AOT-safe SSE streaming HTTP client for OpenAI-compatible
/// (<c>/chat/completions</c>) and Anthropic (<c>/v1/messages</c>) APIs.
/// </summary>
public sealed class LlmApiClient(HttpClient http)
{
    public const string DefaultOpenAiBaseUrl = "https://api.openai.com/v1";
    public const string DefaultAnthropicBaseUrl = "https://api.anthropic.com";
    private const int DefaultAnthropicMaxTokens = 8192;

    public static string ResolveEndpoint(AgentApiProtocol protocol, string? baseUrl)
    {
        var raw = string.IsNullOrWhiteSpace(baseUrl)
            ? (protocol == AgentApiProtocol.Anthropic ? DefaultAnthropicBaseUrl : DefaultOpenAiBaseUrl)
            : baseUrl.Trim().TrimEnd('/');

        if (protocol == AgentApiProtocol.Anthropic)
        {
            if (raw.EndsWith("/messages", StringComparison.OrdinalIgnoreCase))
                return raw;
            if (raw.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
                return raw + "/messages";
            return raw + "/v1/messages";
        }

        if (raw.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            return raw;
        return raw + "/chat/completions";
    }

    public static string? ResolveApiKey(AgentApiConfig config, Func<string, string?>? getEnv = null)
    {
        if (!string.IsNullOrWhiteSpace(config.ApiKey))
            return config.ApiKey.Trim();
        if (!string.IsNullOrWhiteSpace(config.ApiKeyEnv))
        {
            var value = (getEnv ?? Environment.GetEnvironmentVariable)(config.ApiKeyEnv.Trim());
            if (!string.IsNullOrWhiteSpace(value))
                return value.Trim();
        }
        return null;
    }

    public static bool IsLoopbackBaseUrl(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) || !Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri))
            return false;
        return uri.IsLoopback;
    }

    internal Task<LlmTurnOutput> StreamTurnAsync(
        AgentApiConfig config,
        string model,
        string? systemPrompt,
        IReadOnlyList<LlmConversationMessage> history,
        IReadOnlyList<McpToolDescriptor> tools,
        Action<string> onTextDelta,
        Action<string> onThoughtDelta,
        CancellationToken cancellationToken)
    {
        return config.Protocol == AgentApiProtocol.Anthropic
            ? StreamAnthropicAsync(config, model, systemPrompt, history, tools, onTextDelta, onThoughtDelta, cancellationToken)
            : StreamOpenAiAsync(config, model, systemPrompt, history, tools, onTextDelta, onThoughtDelta, cancellationToken);
    }

    private async Task<LlmTurnOutput> StreamOpenAiAsync(
        AgentApiConfig config,
        string model,
        string? systemPrompt,
        IReadOnlyList<LlmConversationMessage> history,
        IReadOnlyList<McpToolDescriptor> tools,
        Action<string> onTextDelta,
        Action<string> onThoughtDelta,
        CancellationToken cancellationToken)
    {
        var endpoint = ResolveEndpoint(AgentApiProtocol.OpenAiCompatible, config.BaseUrl);
        var apiKey = ResolveApiKey(config);

        var body = BuildOpenAiRequestBody(model, systemPrompt, history, tools, config.MaxTokens, includeStreamOptions: true);
        using var response = await SendOpenAiRequestAsync(endpoint, apiKey, config.Headers, body, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var errText = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            // Some OpenAI-compatible gateways reject stream_options; retry once without it.
            if ((int)response.StatusCode == 400 && errText.Contains("stream_options", StringComparison.OrdinalIgnoreCase))
            {
                var fallbackBody = BuildOpenAiRequestBody(model, systemPrompt, history, tools, config.MaxTokens, includeStreamOptions: false);
                using var retry = await SendOpenAiRequestAsync(endpoint, apiKey, config.Headers, fallbackBody, cancellationToken).ConfigureAwait(false);
                if (!retry.IsSuccessStatusCode)
                {
                    var retryErr = await retry.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    throw new HttpRequestException($"HTTP {(int)retry.StatusCode}: {TrimError(retryErr)}");
                }
                return await ReadOpenAiStreamAsync(retry, onTextDelta, onThoughtDelta, cancellationToken).ConfigureAwait(false);
            }
            throw new HttpRequestException($"HTTP {(int)response.StatusCode}: {TrimError(errText)}");
        }

        return await ReadOpenAiStreamAsync(response, onTextDelta, onThoughtDelta, cancellationToken).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendOpenAiRequestAsync(
        string endpoint,
        string? apiKey,
        IReadOnlyDictionary<string, string>? headers,
        JsonObject body,
        CancellationToken cancellationToken)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        ApplyCustomHeaders(req, headers);
        return await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
    }

    private static JsonObject BuildOpenAiRequestBody(
        string model,
        string? systemPrompt,
        IReadOnlyList<LlmConversationMessage> history,
        IReadOnlyList<McpToolDescriptor> tools,
        int? maxTokens,
        bool includeStreamOptions)
    {
        var messages = new JsonArray();
        if (!string.IsNullOrWhiteSpace(systemPrompt))
        {
            messages.Add((JsonNode)new JsonObject
            {
                ["role"] = "system",
                ["content"] = systemPrompt
            });
        }

        foreach (var msg in history)
        {
            if (msg.Role == "user")
            {
                if (msg.Contents is { Count: > 0 } && msg.Contents.Any(c => c.Kind == "image"))
                {
                    var parts = new JsonArray();
                    foreach (var part in msg.Contents)
                    {
                        if (part.Kind == "text" && !string.IsNullOrEmpty(part.Text))
                            parts.Add((JsonNode)new JsonObject { ["type"] = "text", ["text"] = part.Text });
                        else if (part.Kind == "image" && !string.IsNullOrEmpty(part.ImageBase64))
                        {
                            var mime = string.IsNullOrWhiteSpace(part.MimeType) ? "image/png" : part.MimeType;
                            parts.Add((JsonNode)new JsonObject
                            {
                                ["type"] = "image_url",
                                ["image_url"] = new JsonObject { ["url"] = $"data:{mime};base64,{part.ImageBase64}" }
                            });
                        }
                    }
                    messages.Add((JsonNode)new JsonObject { ["role"] = "user", ["content"] = parts });
                }
                else
                {
                    var text = msg.Text ?? string.Join("\n", (msg.Contents ?? []).Where(c => c.Kind == "text").Select(c => c.Text ?? ""));
                    messages.Add((JsonNode)new JsonObject { ["role"] = "user", ["content"] = text });
                }
            }
            else if (msg.Role == "assistant")
            {
                var obj = new JsonObject { ["role"] = "assistant" };
                if (!string.IsNullOrEmpty(msg.Text))
                    obj["content"] = msg.Text;
                else if (msg.ToolCalls is not { Count: > 0 })
                    obj["content"] = "";

                if (msg.ToolCalls is { Count: > 0 })
                {
                    var tcArray = new JsonArray();
                    foreach (var tc in msg.ToolCalls)
                    {
                        tcArray.Add((JsonNode)new JsonObject
                        {
                            ["id"] = tc.Id,
                            ["type"] = "function",
                            ["function"] = new JsonObject
                            {
                                ["name"] = tc.Name,
                                ["arguments"] = string.IsNullOrWhiteSpace(tc.ArgumentsJson) ? "{}" : tc.ArgumentsJson
                            }
                        });
                    }
                    obj["tool_calls"] = tcArray;
                }
                messages.Add((JsonNode)obj);
            }
            else if (msg.Role == "tool" && msg.ToolResults is { Count: > 0 })
            {
                foreach (var tr in msg.ToolResults)
                {
                    messages.Add((JsonNode)new JsonObject
                    {
                        ["role"] = "tool",
                        ["tool_call_id"] = tr.ToolCallId,
                        ["content"] = tr.Content
                    });
                }
            }
        }

        var body = new JsonObject
        {
            ["model"] = model,
            ["stream"] = true,
            ["messages"] = messages
        };
        if (includeStreamOptions)
            body["stream_options"] = new JsonObject { ["include_usage"] = true };
        if (maxTokens is > 0)
            body["max_tokens"] = maxTokens.Value;

        if (tools.Count > 0)
        {
            var toolArr = new JsonArray();
            foreach (var tool in tools)
            {
                toolArr.Add((JsonNode)new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = tool.Name,
                        ["description"] = tool.Description,
                        ["parameters"] = tool.InputSchema.DeepClone()
                    }
                });
            }
            body["tools"] = toolArr;
        }

        return body;
    }

    private static async Task<LlmTurnOutput> ReadOpenAiStreamAsync(
        HttpResponseMessage response,
        Action<string> onTextDelta,
        Action<string> onThoughtDelta,
        CancellationToken cancellationToken)
    {
        var textSb = new StringBuilder();
        var thoughtSb = new StringBuilder();
        var toolBuilders = new SortedDictionary<int, (string Id, string Name, StringBuilder Args)>();
        long inputTokens = 0;
        long outputTokens = 0;

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line == null)
                break;
            if (!line.StartsWith("data:", StringComparison.Ordinal))
                continue;

            var payload = line[5..].Trim();
            if (payload.Length == 0 || payload == "[DONE]")
                continue;

            JsonObject? chunk;
            try { chunk = JsonNode.Parse(payload) as JsonObject; }
            catch { continue; }
            if (chunk == null)
                continue;

            if (chunk["usage"] is JsonObject usage)
            {
                inputTokens = GetInt64(usage["prompt_tokens"]);
                outputTokens = GetInt64(usage["completion_tokens"]);
            }

            if (chunk["choices"] is not JsonArray choices || choices.Count == 0 || choices[0] is not JsonObject choice)
                continue;
            if (choice["delta"] is not JsonObject delta)
                continue;

            var reasoning = delta["reasoning_content"]?.GetValue<string>()
                ?? delta["reasoning"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(reasoning))
            {
                thoughtSb.Append(reasoning);
                onThoughtDelta(reasoning);
            }

            var content = delta["content"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(content))
            {
                textSb.Append(content);
                onTextDelta(content);
            }

            if (delta["tool_calls"] is JsonArray tcDeltas)
            {
                foreach (var node in tcDeltas)
                {
                    if (node is not JsonObject tcObj)
                        continue;
                    var index = tcObj["index"] is JsonValue idxVal && idxVal.TryGetValue<int>(out var i) ? i : toolBuilders.Count;
                    if (!toolBuilders.TryGetValue(index, out var builder))
                        builder = ($"call_{index}", "", new StringBuilder());

                    var id = tcObj["id"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(id))
                        builder.Id = id;

                    if (tcObj["function"] is JsonObject fn)
                    {
                        var name = fn["name"]?.GetValue<string>();
                        if (!string.IsNullOrEmpty(name))
                            builder.Name += name;
                        var argChunk = fn["arguments"]?.GetValue<string>();
                        if (!string.IsNullOrEmpty(argChunk))
                            builder.Args.Append(argChunk);
                    }
                    toolBuilders[index] = builder;
                }
            }
        }

        var toolCalls = toolBuilders.Values
            .Where(t => !string.IsNullOrWhiteSpace(t.Name))
            .Select(t => new LlmToolCall(t.Id, t.Name, t.Args.ToString()))
            .ToArray();

        return new LlmTurnOutput(textSb.ToString(), thoughtSb.ToString(), toolCalls, inputTokens, outputTokens);
    }

    private async Task<LlmTurnOutput> StreamAnthropicAsync(
        AgentApiConfig config,
        string model,
        string? systemPrompt,
        IReadOnlyList<LlmConversationMessage> history,
        IReadOnlyList<McpToolDescriptor> tools,
        Action<string> onTextDelta,
        Action<string> onThoughtDelta,
        CancellationToken cancellationToken)
    {
        var endpoint = ResolveEndpoint(AgentApiProtocol.Anthropic, config.BaseUrl);
        var apiKey = ResolveApiKey(config);

        var body = BuildAnthropicRequestBody(model, systemPrompt, history, tools, config.MaxTokens);
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.TryAddWithoutValidation("x-api-key", apiKey);
        req.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
        ApplyCustomHeaders(req, config.Headers);

        using var response = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var errText = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw new HttpRequestException($"HTTP {(int)response.StatusCode}: {TrimError(errText)}");
        }

        var textSb = new StringBuilder();
        var thoughtSb = new StringBuilder();
        var toolBuilders = new SortedDictionary<int, (string Id, string Name, StringBuilder Args)>();
        long inputTokens = 0;
        long outputTokens = 0;

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line == null)
                break;
            if (!line.StartsWith("data:", StringComparison.Ordinal))
                continue;

            var payload = line[5..].Trim();
            if (payload.Length == 0)
                continue;

            JsonObject? evt;
            try { evt = JsonNode.Parse(payload) as JsonObject; }
            catch { continue; }
            if (evt == null)
                continue;

            var type = evt["type"]?.GetValue<string>();
            switch (type)
            {
                case "message_start":
                    if (evt["message"]?["usage"] is JsonObject startUsage)
                        inputTokens = GetInt64(startUsage["input_tokens"]);
                    break;
                case "content_block_start":
                    if (evt["content_block"] is JsonObject block
                        && block["type"]?.GetValue<string>() == "tool_use")
                    {
                        var idx = evt["index"] is JsonValue iv && iv.TryGetValue<int>(out var i) ? i : toolBuilders.Count;
                        var id = block["id"]?.GetValue<string>() ?? $"toolu_{idx}";
                        var name = block["name"]?.GetValue<string>() ?? "";
                        toolBuilders[idx] = (id, name, new StringBuilder());
                    }
                    break;
                case "content_block_delta":
                    if (evt["delta"] is JsonObject delta)
                    {
                        var deltaType = delta["type"]?.GetValue<string>();
                        if (deltaType == "text_delta" && delta["text"]?.GetValue<string>() is { Length: > 0 } t)
                        {
                            textSb.Append(t);
                            onTextDelta(t);
                        }
                        else if (deltaType == "thinking_delta" && delta["thinking"]?.GetValue<string>() is { Length: > 0 } th)
                        {
                            thoughtSb.Append(th);
                            onThoughtDelta(th);
                        }
                        else if (deltaType == "input_json_delta" && delta["partial_json"]?.GetValue<string>() is { Length: > 0 } pj)
                        {
                            var idx = evt["index"] is JsonValue iv && iv.TryGetValue<int>(out var i) ? i : -1;
                            if (toolBuilders.TryGetValue(idx, out var builder))
                                builder.Args.Append(pj);
                        }
                    }
                    break;
                case "message_delta":
                    if (evt["usage"] is JsonObject deltaUsage)
                        outputTokens = GetInt64(deltaUsage["output_tokens"]);
                    break;
                case "error":
                    var msg = evt["error"]?["message"]?.GetValue<string>() ?? evt.ToJsonString();
                    throw new InvalidOperationException(msg);
            }
        }

        var toolCalls = toolBuilders.Values
            .Where(t => !string.IsNullOrWhiteSpace(t.Name))
            .Select(t => new LlmToolCall(t.Id, t.Name, t.Args.ToString()))
            .ToArray();

        return new LlmTurnOutput(textSb.ToString(), thoughtSb.ToString(), toolCalls, inputTokens, outputTokens);
    }

    private static JsonObject BuildAnthropicRequestBody(
        string model,
        string? systemPrompt,
        IReadOnlyList<LlmConversationMessage> history,
        IReadOnlyList<McpToolDescriptor> tools,
        int? maxTokens)
    {
        var messages = new JsonArray();
        foreach (var msg in history)
        {
            if (msg.Role == "user")
            {
                if (msg.Contents is { Count: > 0 } && msg.Contents.Any(c => c.Kind == "image"))
                {
                    var blocks = new JsonArray();
                    foreach (var part in msg.Contents)
                    {
                        if (part.Kind == "text" && !string.IsNullOrEmpty(part.Text))
                            blocks.Add((JsonNode)new JsonObject { ["type"] = "text", ["text"] = part.Text });
                        else if (part.Kind == "image" && !string.IsNullOrEmpty(part.ImageBase64))
                        {
                            blocks.Add((JsonNode)new JsonObject
                            {
                                ["type"] = "image",
                                ["source"] = new JsonObject
                                {
                                    ["type"] = "base64",
                                    ["media_type"] = string.IsNullOrWhiteSpace(part.MimeType) ? "image/png" : part.MimeType,
                                    ["data"] = part.ImageBase64
                                }
                            });
                        }
                    }
                    messages.Add((JsonNode)new JsonObject { ["role"] = "user", ["content"] = blocks });
                }
                else
                {
                    var text = msg.Text ?? string.Join("\n", (msg.Contents ?? []).Where(c => c.Kind == "text").Select(c => c.Text ?? ""));
                    messages.Add((JsonNode)new JsonObject { ["role"] = "user", ["content"] = text });
                }
            }
            else if (msg.Role == "assistant")
            {
                var blocks = new JsonArray();
                if (!string.IsNullOrEmpty(msg.Text))
                    blocks.Add((JsonNode)new JsonObject { ["type"] = "text", ["text"] = msg.Text });
                if (msg.ToolCalls is { Count: > 0 })
                {
                    foreach (var tc in msg.ToolCalls)
                    {
                        JsonNode inputObj;
                        try { inputObj = JsonNode.Parse(string.IsNullOrWhiteSpace(tc.ArgumentsJson) ? "{}" : tc.ArgumentsJson) as JsonObject ?? new JsonObject(); }
                        catch { inputObj = new JsonObject(); }
                        blocks.Add((JsonNode)new JsonObject
                        {
                            ["type"] = "tool_use",
                            ["id"] = tc.Id,
                            ["name"] = tc.Name,
                            ["input"] = inputObj
                        });
                    }
                }
                if (blocks.Count == 0)
                    blocks.Add((JsonNode)new JsonObject { ["type"] = "text", ["text"] = "" });
                messages.Add((JsonNode)new JsonObject { ["role"] = "assistant", ["content"] = blocks });
            }
            else if (msg.Role == "tool" && msg.ToolResults is { Count: > 0 })
            {
                var blocks = new JsonArray();
                foreach (var tr in msg.ToolResults)
                {
                    var block = new JsonObject
                    {
                        ["type"] = "tool_result",
                        ["tool_use_id"] = tr.ToolCallId,
                        ["content"] = tr.Content
                    };
                    if (tr.IsError)
                        block["is_error"] = true;
                    blocks.Add((JsonNode)block);
                }
                messages.Add((JsonNode)new JsonObject { ["role"] = "user", ["content"] = blocks });
            }
        }

        var body = new JsonObject
        {
            ["model"] = model,
            ["max_tokens"] = maxTokens is > 0 ? maxTokens.Value : DefaultAnthropicMaxTokens,
            ["stream"] = true,
            ["messages"] = messages
        };
        if (!string.IsNullOrWhiteSpace(systemPrompt))
            body["system"] = systemPrompt;

        if (tools.Count > 0)
        {
            var toolArr = new JsonArray();
            foreach (var tool in tools)
            {
                toolArr.Add((JsonNode)new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["input_schema"] = tool.InputSchema.DeepClone()
                });
            }
            body["tools"] = toolArr;
        }

        return body;
    }

    private static void ApplyCustomHeaders(HttpRequestMessage req, IReadOnlyDictionary<string, string>? headers)
    {
        if (headers == null)
            return;
        foreach (var (key, value) in headers)
        {
            if (!string.IsNullOrWhiteSpace(key))
                req.Headers.TryAddWithoutValidation(key.Trim(), value);
        }
    }

    private static long GetInt64(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<long>(out var n) ? n : 0;

    private static string TrimError(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= 500 ? trimmed : trimmed[..497] + "...";
    }
}
