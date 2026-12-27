using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using JeekTools.Agents.Acp;

namespace JeekTools.Agents.Avalonia;

/// <summary>
/// Reusable Avalonia chat control for any <see cref="IAgentAcpSession"/>.
/// Renders streaming Markdown, collapsible thought/tool cards, plan progress, dynamic
/// model/mode selectors, slash command completion, and interactive permission prompts.
/// </summary>
public partial class AcpChatView : UserControl
{
    private sealed record RenderedEntry(
        AcpTimelineItem Item,
        Border Container,
        ContentControl BodyHost,
        Expander? Expander,
        TextBlock? StatusLabel,
        Border? StatusDot);

    private readonly DispatcherTimer _renderTimer;
    private readonly Dictionary<string, RenderedEntry> _renderedById = new(StringComparer.Ordinal);
    private readonly List<AcpPromptContent> _pendingAttachments = [];
    private readonly List<AcpSlashCommand> _filteredCommands = [];

    private IAgentAcpSession? _session;
    private AcpSessionSnapshot? _pendingSnapshot;
    private AcpSessionSnapshot? _lastRendered;
    private string _renderedConfigKey = "";
    private string? _renderedPermissionId;
    private string _renderedPlanKey = "";
    private bool _followBottom = true;
    private bool _suppressConfigSelection;
    private bool _autoExpandThoughts = true;
    private AcpChatStrings _strings = AcpChatStrings.English;
    private double _chatFontSize = 13;
    private FontFamily _monoFont = new("Cascadia Mono, Consolas, monospace");

    public AcpChatView()
    {
        AgentThemeDefaults.EnsureFallbacks(this);
        InitializeComponent();

        _renderTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Render, OnRenderTick);
        PromptBox.AddHandler(KeyDownEvent, OnPromptKeyDown, RoutingStrategies.Tunnel);

        ApplyStrings();
        UpdateComposerState();
    }

    public event Action<bool>? AutoExpandThoughtsChanged;

    public bool AutoExpandThoughts
    {
        get => _autoExpandThoughts;
        set
        {
            if (_autoExpandThoughts == value)
                return;
            _autoExpandThoughts = value;
            _suppressConfigSelection = true;
            try
            {
                AutoExpandThoughtsCheckBox.IsChecked = value;
            }
            finally
            {
                _suppressConfigSelection = false;
            }
            ApplyThoughtExpansionToRendered(value);
            AutoExpandThoughtsChanged?.Invoke(value);
        }
    }

    public AcpChatStrings Strings
    {
        get => _strings;
        set
        {
            _strings = value ?? AcpChatStrings.English;
            ApplyStrings();
            if (_lastRendered is not null)
                ApplySnapshot(_lastRendered, forceRebuild: true);
        }
    }

    public double ChatFontSize
    {
        get => _chatFontSize;
        set
        {
            var clamped = Math.Clamp(value, 10, 24);
            if (Math.Abs(_chatFontSize - clamped) < 0.05)
                return;
            _chatFontSize = clamped;
            if (_lastRendered is not null)
                ApplySnapshot(_lastRendered, forceRebuild: true);
        }
    }

    public FontFamily MonoFontFamily
    {
        get => _monoFont;
        set
        {
            _monoFont = value ?? new FontFamily("Cascadia Mono, Consolas, monospace");
            PermissionDetailText.FontFamily = _monoFont;
        }
    }

    public void AttachSession(IAgentAcpSession? session)
    {
        if (ReferenceEquals(_session, session))
            return;

        if (_session is not null)
            _session.StateChanged -= OnSessionStateChanged;

        _session = session;
        _pendingSnapshot = null;
        _lastRendered = null;
        _renderedConfigKey = "";
        _renderedPermissionId = null;
        _renderedPlanKey = "";
        _renderedById.Clear();
        TimelineHost.Children.Clear();
        _followBottom = true;
        ScrollToBottomButton.IsVisible = false;

        if (_session is not null)
        {
            _session.StateChanged += OnSessionStateChanged;
            ApplySnapshot(_session.Snapshot, forceRebuild: true);
        }
        else
        {
            ConfigOptionsHost.Children.Clear();
            UsageText.IsVisible = false;
            PlanBanner.IsVisible = false;
            PermissionBanner.IsVisible = false;
            EmptyStatePanel.IsVisible = true;
            EmptyTitleText.Text = _strings.Connecting;
            EmptyHintText.Text = "";
            UpdateComposerState();
        }
    }

    public void FocusInput()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (IsVisible && PromptBox.IsEnabled)
                PromptBox.Focus();
        }, DispatcherPriority.Input);
    }

    public void AppendContextSnippet(string snippet)
    {
        if (string.IsNullOrWhiteSpace(snippet))
            return;
        var existing = PromptBox.Text ?? "";
        PromptBox.Text = string.IsNullOrWhiteSpace(existing)
            ? snippet
            : $"{existing.TrimEnd()}\n\n{snippet}";
        PromptBox.CaretIndex = PromptBox.Text.Length;
        FocusInput();
    }

    public void ReleaseResources()
    {
        _renderTimer.Stop();
        AttachSession(null);
        _pendingAttachments.Clear();
        RefreshAttachmentsUi();
    }

    private void OnSessionStateChanged(AcpSessionSnapshot snapshot)
    {
        Volatile.Write(ref _pendingSnapshot, snapshot);
        Dispatcher.UIThread.Post(() =>
        {
            if (!_renderTimer.IsEnabled)
                _renderTimer.Start();
        }, DispatcherPriority.Background);
    }

    private void OnRenderTick(object? sender, EventArgs e)
    {
        var snapshot = Interlocked.Exchange(ref _pendingSnapshot, null);
        if (snapshot is null)
        {
            _renderTimer.Stop();
            return;
        }
        ApplySnapshot(snapshot, forceRebuild: false);
    }

    private void ApplySnapshot(AcpSessionSnapshot snapshot, bool forceRebuild)
    {
        _lastRendered = snapshot;

        // 1. Config options bar (only rebuild when option set / values change)
        var configKey = BuildConfigKey(snapshot.ConfigOptions);
        if (forceRebuild || !string.Equals(configKey, _renderedConfigKey, StringComparison.Ordinal))
        {
            _renderedConfigKey = configKey;
            RebuildConfigOptions(snapshot.ConfigOptions, snapshot.IsConnected);
        }

        _suppressConfigSelection = true;
        try
        {
            AutoApproveCheckBox.IsChecked = snapshot.AutoApproveAll;
            AutoApproveCheckBox.IsEnabled = snapshot.IsConnected;
        }
        finally
        {
            _suppressConfigSelection = false;
        }

        // 2. Context usage pill
        if (snapshot.Usage is { Size: > 0 } usage)
        {
            UsageText.Text = $"{FormatTokens(usage.Used)} / {FormatTokens(usage.Size)}";
            UsageText.IsVisible = true;
        }
        else
        {
            UsageText.IsVisible = false;
        }

        // 3. Timeline items (incremental update by Id)
        SyncTimeline(snapshot.Items, forceRebuild);

        // 4. Empty state
        EmptyStatePanel.IsVisible = snapshot.Items.Count == 0;
        if (EmptyStatePanel.IsVisible)
        {
            EmptyTitleText.Text = snapshot.IsConnected
                ? $"{snapshot.AgentTitle} · {_strings.EmptyTitle}"
                : _strings.Disconnected;
            EmptyHintText.Text = !string.IsNullOrWhiteSpace(snapshot.ErrorMessage)
                ? snapshot.ErrorMessage
                : snapshot.IsConnected ? _strings.EmptyHint : "";
        }

        // 5. Plan strip
        var planKey = string.Join("|", snapshot.Plan.Select(p => $"{p.Status}:{p.Content}"));
        if (forceRebuild || !string.Equals(planKey, _renderedPlanKey, StringComparison.Ordinal))
        {
            _renderedPlanKey = planKey;
            RebuildPlan(snapshot.Plan);
        }

        // 6. Permission approval card
        if (forceRebuild || !string.Equals(snapshot.PendingPermission?.RequestId, _renderedPermissionId, StringComparison.Ordinal))
        {
            _renderedPermissionId = snapshot.PendingPermission?.RequestId;
            RebuildPermission(snapshot.PendingPermission);
        }

        // 7. Composer & slash commands
        UpdateComposerState();
        UpdateSlashPopup();

        if (_followBottom)
            ScrollToBottomDeferred();
        else if (snapshot.Items.Count > 0)
            ScrollToBottomButton.IsVisible = true;
    }

    private void SyncTimeline(IReadOnlyList<AcpTimelineItem> items, bool forceRebuild)
    {
        if (forceRebuild || items.Count < _renderedById.Count)
        {
            _renderedById.Clear();
            TimelineHost.Children.Clear();
        }

        var liveIds = new HashSet<string>(items.Select(x => x.Id), StringComparer.Ordinal);
        if (_renderedById.Count > 0)
        {
            foreach (var staleId in _renderedById.Keys.Where(k => !liveIds.Contains(k)).ToArray())
            {
                TimelineHost.Children.Remove(_renderedById[staleId].Container);
                _renderedById.Remove(staleId);
            }
        }

        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (_renderedById.TryGetValue(item.Id, out var existing))
            {
                if (existing.Item != item)
                    UpdateRenderedEntry(existing, item);
            }
            else
            {
                var created = CreateRenderedEntry(item);
                _renderedById[item.Id] = created;
                TimelineHost.Children.Add(created.Container);
            }
        }
    }

    private RenderedEntry CreateRenderedEntry(AcpTimelineItem item)
    {
        switch (item.Kind)
        {
            case AcpTimelineItemKind.UserMessage:
                return CreateUserEntry(item);
            case AcpTimelineItemKind.Thought:
                return CreateThoughtEntry(item);
            case AcpTimelineItemKind.ToolCall:
                return CreateToolCallEntry(item);
            case AcpTimelineItemKind.SystemNotice:
                return CreateNoticeEntry(item);
            default:
                return CreateAssistantEntry(item);
        }
    }

    private RenderedEntry CreateUserEntry(AcpTimelineItem item)
    {
        var bodyHost = new ContentControl();
        var card = new Border
        {
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, 8),
            Margin = new Thickness(48, 8, 0, 6),
            MaxWidth = 640,
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Right
        };
        card[!Border.BackgroundProperty] = new DynamicResourceExtension("SubtleSurfaceBrush");
        card[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderBrushSoft");

        var stack = new StackPanel { Spacing = 4 };
        if (item.ImageCount > 0)
        {
            var imgBadge = new TextBlock
            {
                Text = string.Format(_strings.ImageBadgeFormat, item.ImageCount),
                FontSize = Math.Max(10.5, _chatFontSize - 2),
                Opacity = 0.78
            };
            stack.Children.Add(imgBadge);
        }
        stack.Children.Add(bodyHost);
        card.Child = stack;

        var entry = new RenderedEntry(item, card, bodyHost, null, null, null);
        RenderUserBody(entry, item);
        return entry;
    }

    private RenderedEntry CreateAssistantEntry(AcpTimelineItem item)
    {
        var bodyHost = new ContentControl();
        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(4, 8, 4, 10),
            Margin = new Thickness(0, 6, 0, 4),
            Background = Brushes.Transparent
        };

        var stack = new StackPanel { Spacing = 6 };
        var headerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var role = new TextBlock
        {
            Text = _lastRendered?.AgentTitle ?? _strings.Assistant,
            FontSize = Math.Max(11, _chatFontSize - 2),
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        role[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextMutedBrush");
        headerGrid.Children.Add(role);

        var copyBtn = new Button
        {
            Content = _strings.Copy,
            FontSize = Math.Max(10.5, _chatFontSize - 2),
            Padding = new Thickness(6, 1),
            MinHeight = 20,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Opacity = 0.75
        };
        copyBtn.Click += async (_, _) =>
        {
            if (_renderedById.TryGetValue(item.Id, out var latest))
            {
                await CopyTextAsync(latest.Item.Text);
                copyBtn.Content = _strings.Copied;
                await Task.Delay(1200);
                copyBtn.Content = _strings.Copy;
            }
        };
        Grid.SetColumn(copyBtn, 1);
        headerGrid.Children.Add(copyBtn);

        stack.Children.Add(headerGrid);
        stack.Children.Add(bodyHost);
        card.Child = stack;

        var entry = new RenderedEntry(item, card, bodyHost, null, null, null);
        RenderAssistantBody(entry, item);
        return entry;
    }

    private RenderedEntry CreateThoughtEntry(AcpTimelineItem item)
    {
        var bodyHost = new ContentControl();
        var statusLabel = new TextBlock
        {
            Text = item.IsStreaming ? _strings.Thinking : _strings.Thought,
            FontSize = Math.Max(11, _chatFontSize - 1.5),
            FontStyle = FontStyle.Italic
        };
        statusLabel[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextMutedBrush");

        var expander = new Expander
        {
            Header = statusLabel,
            Content = bodyHost,
            IsExpanded = _autoExpandThoughts,
            Padding = new Thickness(4, 1),
            MinHeight = 26,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        var card = new Border
        {
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 1),
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Child = expander
        };

        var entry = new RenderedEntry(item, card, bodyHost, expander, statusLabel, null);
        RenderThoughtBody(entry, item);
        return entry;
    }

    private RenderedEntry CreateToolCallEntry(AcpTimelineItem item)
    {
        var bodyHost = new ContentControl();
        var dot = new Border
        {
            Width = 7,
            Height = 7,
            CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center
        };
        var statusLabel = new TextBlock
        {
            FontSize = Math.Max(11.5, _chatFontSize - 1.5),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        statusLabel[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextMutedBrush");

        var headerRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 7
        };
        headerRow.Children.Add(dot);
        Grid.SetColumn(statusLabel, 1);
        headerRow.Children.Add(statusLabel);

        var expander = new Expander
        {
            Header = headerRow,
            Content = bodyHost,
            IsExpanded = false,
            Padding = new Thickness(4, 1),
            MinHeight = 26,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        var card = new Border
        {
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 1),
            BorderThickness = new Thickness(1),
            Child = expander
        };
        card[!Border.BackgroundProperty] = new DynamicResourceExtension("SurfaceBrush");
        card[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderBrushSoft");

        var entry = new RenderedEntry(item, card, bodyHost, expander, statusLabel, dot);
        RenderToolBody(entry, item);
        return entry;
    }

    private RenderedEntry CreateNoticeEntry(AcpTimelineItem item)
    {
        var bodyHost = new ContentControl
        {
            Content = new SelectableTextBlock
            {
                Text = item.Text,
                FontSize = Math.Max(11.5, _chatFontSize - 1),
                TextWrapping = TextWrapping.Wrap
            }
        };
        var card = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 6),
            BorderThickness = new Thickness(1),
            Child = bodyHost
        };
        card[!Border.BackgroundProperty] = new DynamicResourceExtension(item.IsError ? "DangerSoftBrush" : "SubtleSurfaceBrush");
        card[!Border.BorderBrushProperty] = new DynamicResourceExtension(item.IsError ? "DangerBrush" : "BorderBrushSoft");
        return new RenderedEntry(item, card, bodyHost, null, null, null);
    }

    private void UpdateRenderedEntry(RenderedEntry entry, AcpTimelineItem updated)
    {
        var next = entry with { Item = updated };
        _renderedById[updated.Id] = next;
        switch (updated.Kind)
        {
            case AcpTimelineItemKind.UserMessage:
                RenderUserBody(next, updated);
                break;
            case AcpTimelineItemKind.Thought:
                RenderThoughtBody(next, updated);
                break;
            case AcpTimelineItemKind.ToolCall:
                RenderToolBody(next, updated);
                break;
            case AcpTimelineItemKind.AssistantMessage:
                RenderAssistantBody(next, updated);
                break;
            case AcpTimelineItemKind.SystemNotice:
                next.BodyHost.Content = new SelectableTextBlock
                {
                    Text = updated.Text,
                    FontSize = Math.Max(11.5, _chatFontSize - 1),
                    TextWrapping = TextWrapping.Wrap
                };
                break;
        }
    }

    private void RenderUserBody(RenderedEntry entry, AcpTimelineItem item)
    {
        entry.BodyHost.Content = new SelectableTextBlock
        {
            Text = item.Text,
            FontSize = _chatFontSize,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = Math.Round(_chatFontSize * 1.45)
        };
    }

    private void RenderAssistantBody(RenderedEntry entry, AcpTimelineItem item)
    {
        entry.BodyHost.Content = AcpMarkdownRenderer.Render(
            item.Text, _chatFontSize, _monoFont, _strings, CopyTextAsync);
    }

    private void RenderThoughtBody(RenderedEntry entry, AcpTimelineItem item)
    {
        if (entry.StatusLabel is not null)
            entry.StatusLabel.Text = item.IsStreaming ? _strings.Thinking : _strings.Thought;

        var tb = new SelectableTextBlock
        {
            Text = item.Text,
            FontSize = Math.Max(11, _chatFontSize - 1.5),
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.85,
            Margin = new Thickness(4, 2, 4, 4)
        };
        entry.BodyHost.Content = tb;
    }

    private void RenderToolBody(RenderedEntry entry, AcpTimelineItem item)
    {
        var status = item.ToolStatus?.ToLowerInvariant();
        var statusText = status switch
        {
            "completed" => _strings.ToolCompleted,
            "failed" => _strings.ToolFailed,
            _ => _strings.ToolRunning
        };
        var brushKey = status switch
        {
            "completed" => "SuccessBrush",
            "failed" => "DangerBrush",
            _ => "WarningBrush"
        };
        if (entry.StatusDot is not null)
            entry.StatusDot[!Border.BackgroundProperty] = new DynamicResourceExtension(brushKey);

        var prefix = string.IsNullOrWhiteSpace(item.ToolKind) ? "" : $"[{item.ToolKind}] ";
        if (entry.StatusLabel is not null)
            entry.StatusLabel.Text = $"{prefix}{item.Title} · {statusText}";

        if (string.IsNullOrWhiteSpace(item.ToolDetail))
        {
            entry.BodyHost.Content = null;
        }
        else
        {
            var detailBox = new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 4),
                Margin = new Thickness(0, 4, 0, 0),
                MaxHeight = 200,
                Child = new ScrollViewer
                {
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Content = new SelectableTextBlock
                    {
                        Text = item.ToolDetail,
                        FontFamily = _monoFont,
                        FontSize = Math.Max(10.5, _chatFontSize - 2),
                        TextWrapping = TextWrapping.Wrap
                    }
                }
            };
            detailBox[!Border.BackgroundProperty] = new DynamicResourceExtension("SubtleSurfaceBrush");
            entry.BodyHost.Content = detailBox;
        }
    }

    private void RebuildConfigOptions(IReadOnlyList<AcpConfigOption> options, bool isConnected)
    {
        _suppressConfigSelection = true;
        try
        {
            ConfigOptionsHost.Children.Clear();
            foreach (var opt in options)
            {
                var combo = new ComboBox
                {
                    ItemsSource = opt.Options,
                    SelectedItem = opt.Options.FirstOrDefault(c =>
                        string.Equals(c.Value, opt.CurrentValue, StringComparison.OrdinalIgnoreCase))
                        ?? opt.Options.FirstOrDefault(),
                    MinWidth = 84,
                    MaxWidth = 152,
                    FontSize = 11.5,
                    Padding = new Thickness(6, 2),
                    MinHeight = 24,
                    Margin = new Thickness(0, 0, 5, 2),
                    IsEnabled = isConnected
                };
                ToolTip.SetTip(combo, string.IsNullOrWhiteSpace(opt.Description) ? opt.Name : $"{opt.Name}: {opt.Description}");
                var configId = opt.Id;
                combo.SelectionChanged += async (_, _) =>
                {
                    if (_suppressConfigSelection || _session is null || combo.SelectedItem is not AcpConfigChoice choice)
                        return;
                    try
                    {
                        await _session.SetConfigOptionAsync(configId, choice.Value);
                    }
                    catch
                    {
                        // Snapshot state will stay consistent with agent state.
                    }
                };
                ConfigOptionsHost.Children.Add(combo);
            }
        }
        finally
        {
            _suppressConfigSelection = false;
        }
    }

    private void RebuildPlan(IReadOnlyList<AcpPlanEntry> plan)
    {
        PlanItemsHost.Children.Clear();
        PlanBanner.IsVisible = plan.Count > 0;
        if (plan.Count == 0)
            return;

        var done = plan.Count(p => string.Equals(p.Status, "completed", StringComparison.OrdinalIgnoreCase));
        PlanExpander.Header = new TextBlock
        {
            Text = $"{_strings.PlanTitle} ({done}/{plan.Count})",
            FontSize = 11.5,
            FontWeight = FontWeight.SemiBold
        };

        foreach (var entry in plan)
        {
            var icon = entry.Status.ToLowerInvariant() switch
            {
                "completed" => "✓",
                "in_progress" => "▸",
                _ => "○"
            };
            var row = new TextBlock
            {
                Text = $"{icon} {entry.Content}",
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Opacity = string.Equals(entry.Status, "completed", StringComparison.OrdinalIgnoreCase) ? 0.65 : 1.0
            };
            PlanItemsHost.Children.Add(row);
        }
    }

    private void RebuildPermission(AcpPermissionRequest? request)
    {
        PermissionButtonsHost.Children.Clear();
        PermissionBanner.IsVisible = request is not null;
        if (request is null)
            return;

        PermissionBadgeText.Text = string.IsNullOrWhiteSpace(request.Kind)
            ? _strings.PermissionRequired
            : $"{_strings.PermissionRequired} · {request.Kind}";
        PermissionTitleText.Text = request.Title;
        PermissionDetailBox.IsVisible = !string.IsNullOrWhiteSpace(request.Detail);
        PermissionDetailText.Text = request.Detail ?? "";
        PermissionDetailText.FontFamily = _monoFont;

        foreach (var option in request.Options)
        {
            var btn = new Button
            {
                Content = option.Name,
                FontSize = 11.5,
                Padding = new Thickness(10, 3),
                MinHeight = 26,
                Margin = new Thickness(0, 0, 6, 4)
            };
            if (option.Kind is not null && option.Kind.StartsWith("allow", StringComparison.OrdinalIgnoreCase))
                btn.Classes.Add("accent");
            var reqId = request.RequestId;
            var optId = option.OptionId;
            btn.Click += (_, _) => _session?.RespondPermission(reqId, optId);
            PermissionButtonsHost.Children.Add(btn);
        }

        var cancelBtn = new Button
        {
            Content = _strings.Cancel,
            FontSize = 11.5,
            Padding = new Thickness(10, 3),
            MinHeight = 26,
            Margin = new Thickness(0, 0, 6, 4)
        };
        var cancelReqId = request.RequestId;
        cancelBtn.Click += (_, _) => _session?.RespondPermission(cancelReqId, null);
        PermissionButtonsHost.Children.Add(cancelBtn);
    }

    private void ApplyStrings()
    {
        PromptBox.PlaceholderText = _strings.PromptPlaceholder;
        NewChatButton.Content = _strings.NewChat;
        ToolTip.SetTip(NewChatButton, _strings.NewChatToolTip);
        AutoApproveCheckBox.Content = _strings.AutoApprove;
        ToolTip.SetTip(AutoApproveCheckBox, _strings.AutoApproveToolTip);
        AutoExpandThoughtsCheckBox.Content = _strings.AutoExpandThoughts;
        ToolTip.SetTip(AutoExpandThoughtsCheckBox, _strings.AutoExpandThoughtsToolTip);
        ScrollToBottomButton.Content = $"↓ {_strings.ScrollToBottom}";
        UpdateComposerState();
    }

    private void OnAutoApproveCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressConfigSelection || _session is null)
            return;
        _session.AutoApproveAll = AutoApproveCheckBox.IsChecked == true;
    }

    private void OnAutoExpandThoughtsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressConfigSelection)
            return;
        var expanded = AutoExpandThoughtsCheckBox.IsChecked == true;
        if (_autoExpandThoughts == expanded)
            return;
        _autoExpandThoughts = expanded;
        ApplyThoughtExpansionToRendered(expanded);
        AutoExpandThoughtsChanged?.Invoke(expanded);
    }

    private void ApplyThoughtExpansionToRendered(bool expanded)
    {
        foreach (var entry in _renderedById.Values)
        {
            if (entry.Item.Kind == AcpTimelineItemKind.Thought && entry.Expander is not null)
                entry.Expander.IsExpanded = expanded;
        }
    }

    private void UpdateComposerState()
    {
        var connected = _lastRendered?.IsConnected == true;
        var busy = _lastRendered?.IsBusy == true;
        PromptBox.IsEnabled = connected;
        NewChatButton.IsEnabled = connected;
        SendStopButton.IsEnabled = connected && (busy || !string.IsNullOrWhiteSpace(PromptBox.Text) || _pendingAttachments.Count > 0);
        SendStopButton.Content = busy ? _strings.Stop : _strings.Send;
    }

    private void OnPromptTextChanged(object? sender, TextChangedEventArgs e)
    {
        UpdateComposerState();
        UpdateSlashPopup();
    }

    private void UpdateSlashPopup()
    {
        var text = PromptBox.Text ?? "";
        var commands = _lastRendered?.AvailableCommands ?? [];
        if (!text.StartsWith('/') || text.Contains('\n') || text.Contains(' ') || commands.Count == 0)
        {
            SlashPopupBorder.IsVisible = false;
            return;
        }

        var query = text[1..];
        _filteredCommands.Clear();
        foreach (var cmd in commands)
        {
            if (string.IsNullOrEmpty(query)
                || cmd.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || cmd.Description.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                _filteredCommands.Add(cmd);
            }
        }

        if (_filteredCommands.Count == 0)
        {
            SlashPopupBorder.IsVisible = false;
            return;
        }

        SlashCommandsList.ItemsSource = _filteredCommands
            .Select(c => string.IsNullOrWhiteSpace(c.Description) ? $"/{c.Name}" : $"/{c.Name} — {c.Description}")
            .ToArray();
        SlashCommandsList.SelectedIndex = 0;
        SlashPopupBorder.IsVisible = true;
    }

    private void OnSlashCommandSelectionChanged(object? sender, SelectionChangedEventArgs e) { }

    private void OnSlashCommandDoubleTapped(object? sender, TappedEventArgs e)
    {
        AcceptSelectedSlashCommand();
    }

    private bool AcceptSelectedSlashCommand()
    {
        if (!SlashPopupBorder.IsVisible)
            return false;
        var idx = SlashCommandsList.SelectedIndex;
        if (idx < 0 || idx >= _filteredCommands.Count)
            return false;
        var cmd = _filteredCommands[idx];
        PromptBox.Text = string.IsNullOrWhiteSpace(cmd.InputHint) ? $"/{cmd.Name}" : $"/{cmd.Name} ";
        PromptBox.CaretIndex = PromptBox.Text.Length;
        SlashPopupBorder.IsVisible = false;
        PromptBox.Focus();
        return true;
    }

    private void OnPromptKeyDown(object? sender, KeyEventArgs e)
    {
        if (SlashPopupBorder.IsVisible)
        {
            if (e.Key == Key.Down && _filteredCommands.Count > 0)
            {
                SlashCommandsList.SelectedIndex = (SlashCommandsList.SelectedIndex + 1) % _filteredCommands.Count;
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Up && _filteredCommands.Count > 0)
            {
                SlashCommandsList.SelectedIndex = (SlashCommandsList.SelectedIndex - 1 + _filteredCommands.Count) % _filteredCommands.Count;
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Tab)
            {
                e.Handled = AcceptSelectedSlashCommand();
                return;
            }
            if (e.Key == Key.Escape)
            {
                SlashPopupBorder.IsVisible = false;
                e.Handled = true;
                return;
            }
        }

        if (e.Key == Key.Escape && _lastRendered?.IsBusy == true)
        {
            _ = _session?.CancelTurnAsync();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter)
        {
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                var caret = PromptBox.CaretIndex;
                var current = PromptBox.Text ?? "";
                PromptBox.Text = current.Insert(caret, Environment.NewLine);
                PromptBox.CaretIndex = caret + Environment.NewLine.Length;
                e.Handled = true;
                return;
            }

            e.Handled = true;
            if (SlashPopupBorder.IsVisible && AcceptSelectedSlashCommand())
                return;
            _ = SendCurrentPromptAsync();
        }
    }

    private void OnSendOrStopClick(object? sender, RoutedEventArgs e)
    {
        if (_lastRendered?.IsBusy == true)
        {
            _ = _session?.CancelTurnAsync();
            return;
        }
        _ = SendCurrentPromptAsync();
    }

    private async Task SendCurrentPromptAsync()
    {
        if (_session is null || _lastRendered?.IsConnected != true || _lastRendered.IsBusy)
            return;

        var text = (PromptBox.Text ?? "").Trim();
        if (text.Length == 0 && _pendingAttachments.Count == 0)
            return;

        var contents = new List<AcpPromptContent>();
        if (text.Length > 0)
            contents.Add(AcpPromptContent.FromText(text));
        contents.AddRange(_pendingAttachments);

        PromptBox.Text = "";
        _pendingAttachments.Clear();
        RefreshAttachmentsUi();
        SlashPopupBorder.IsVisible = false;
        _followBottom = true;
        ScrollToBottomButton.IsVisible = false;

        try
        {
            await _session.SendPromptAsync(contents);
        }
        catch
        {
            // Error is surfaced through the session snapshot.
        }
    }

    private async void OnNewChatClick(object? sender, RoutedEventArgs e)
    {
        if (_session is null)
            return;
        try
        {
            await _session.NewConversationAsync();
            FocusInput();
        }
        catch
        {
            // Ignore errors if session is disconnecting.
        }
    }

    private void OnTimelineScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        var maxY = Math.Max(0, TimelineScroll.Extent.Height - TimelineScroll.Viewport.Height);
        var atBottom = maxY <= 2 || TimelineScroll.Offset.Y >= maxY - 24;
        _followBottom = atBottom;
        if (atBottom)
            ScrollToBottomButton.IsVisible = false;
    }

    private void OnScrollToBottomClick(object? sender, RoutedEventArgs e)
    {
        _followBottom = true;
        ScrollToBottomButton.IsVisible = false;
        ScrollToBottomDeferred();
    }

    private void ScrollToBottomDeferred()
    {
        Dispatcher.UIThread.Post(() =>
        {
            var maxY = Math.Max(0, TimelineScroll.Extent.Height - TimelineScroll.Viewport.Height);
            TimelineScroll.Offset = new Vector(0, maxY);
        }, DispatcherPriority.Background);
    }

    private void RefreshAttachmentsUi()
    {
        AttachmentsHost.Children.Clear();
        AttachmentsHost.IsVisible = _pendingAttachments.Count > 0;
        for (var i = 0; i < _pendingAttachments.Count; i++)
        {
            var index = i;
            var chip = new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 2),
                Margin = new Thickness(0, 0, 4, 2),
                BorderThickness = new Thickness(1)
            };
            chip[!Border.BackgroundProperty] = new DynamicResourceExtension("SubtleSurfaceBrush");
            chip[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderBrushSoft");
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            row.Children.Add(new TextBlock { Text = $"Image {index + 1}", FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
            var remove = new Button
            {
                Content = "×",
                FontSize = 11,
                Padding = new Thickness(3, 0),
                MinHeight = 16,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0)
            };
            remove.Click += (_, _) =>
            {
                if (index < _pendingAttachments.Count)
                {
                    _pendingAttachments.RemoveAt(index);
                    RefreshAttachmentsUi();
                    UpdateComposerState();
                }
            };
            row.Children.Add(remove);
            chip.Child = row;
            AttachmentsHost.Children.Add(chip);
        }
    }

    private async Task CopyTextAsync(string text)
    {
        if (string.IsNullOrEmpty(text))
            return;
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null)
                await clipboard.SetTextAsync(text);
        }
        catch
        {
            // Ignore clipboard contention.
        }
    }

    private static string BuildConfigKey(IReadOnlyList<AcpConfigOption> options) =>
        string.Join(";", options.Select(o => $"{o.Id}={o.CurrentValue}:{string.Join(",", o.Options.Select(c => c.Value))}"));

    private static string FormatTokens(long tokens) => tokens switch
    {
        >= 1_000_000 => $"{tokens / 1_000_000.0:0.#}M",
        >= 1_000 => $"{tokens / 1_000.0:0.#}k",
        _ => tokens.ToString()
    };
}
