using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace JeekTools.Agents.Avalonia;

/// <summary>
/// Reusable Avalonia configuration view for editing shared JeekTools ACP and CLI agent
/// settings (stored in <see cref="SharedAgentConfigStore"/> by default).
/// </summary>
public partial class AgentConfigView : UserControl
{
    private static readonly FontFamily DefaultMonoFont = new("Cascadia Mono, Consolas, monospace");

    private AgentConfigStrings _strings = AgentConfigStrings.English;
    private IAgentConfigStore? _store;
    private AgentConfigEditorState? _state;
    private EditableProviderModel? _selectedProvider;
    private Func<string, string, string?>? _resolveDetectedPath;
    private bool _suppressEvents;

    private readonly Dictionary<EditableProviderModel, (Border Card, TextBlock NameText, Border StatusDot)> _sidebarRows = new();

    public AgentConfigView()
    {
        AgentThemeDefaults.EnsureFallbacks(this);
        InitializeComponent();
        ApplyStrings();
    }

    public AgentConfigStrings Strings
    {
        get => _strings;
        set
        {
            _strings = value ?? AgentConfigStrings.English;
            ApplyStrings();
            RebuildSidebar();
            RebuildDetail();
        }
    }

    public string ConfigDirectoryPath => _store switch
    {
        DirectoryAgentConfigStore dir => dir.DirectoryPath,
        JsonFileAgentConfigStore file => Path.GetDirectoryName(file.FilePath) ?? SharedAgentConfigStore.DefaultDirectory,
        _ => SharedAgentConfigStore.DefaultDirectory
    };

    public string ConfigLocationDisplay => _store switch
    {
        DirectoryAgentConfigStore dir => dir.DirectoryPath,
        JsonFileAgentConfigStore file => file.FilePath,
        _ => SharedAgentConfigStore.DefaultDirectory
    };

    public AgentConfigEditorState? State => _state;

    public EditableProviderModel? SelectedProvider => _selectedProvider;

    public event Action? DirtyChanged;

    /// <summary>
    /// Loads the configuration state from <paramref name="store"/> (defaults to <see cref="SharedAgentConfigStore.Open"/>)
    /// overlaid on <paramref name="baseline"/> (defaults to <see cref="AgentRegistryConfig.Defaults"/>).
    /// </summary>
    public void Load(
        IAgentConfigStore? store = null,
        AgentRegistryConfig? baseline = null,
        IReadOnlySet<string>? t3ProviderIds = null,
        bool defaultDiscoverT3Acp = true,
        Func<string, string, string?>? resolveDetectedPath = null,
        string? initialProviderId = null)
    {
        _store = store ?? SharedAgentConfigStore.Open();
        _resolveDetectedPath = resolveDetectedPath;

        var existingOverlay = _store.Load();
        _state = AgentConfigEditorState.Load(
            baseline ?? AgentRegistryConfig.Defaults,
            existingOverlay,
            t3ProviderIds,
            defaultDiscoverT3Acp);

        ConfigPathText.Text = ConfigLocationDisplay;
        ToolTip.SetTip(ConfigPathText, ConfigLocationDisplay);

        _suppressEvents = true;
        try
        {
            DiscoverT3CheckBox.IsChecked = _state.DiscoverT3Acp;
        }
        finally
        {
            _suppressEvents = false;
        }

        _selectedProvider = (!string.IsNullOrWhiteSpace(initialProviderId)
                ? _state.Providers.FirstOrDefault(p => p.Id.Equals(initialProviderId, StringComparison.OrdinalIgnoreCase))
                : null)
            ?? _state.Providers.FirstOrDefault();

        RebuildSidebar();
        RebuildDetail();
    }

    /// <summary>Validates current edits and returns a localized error message, or null when valid.</summary>
    public string? Validate()
    {
        if (_state == null)
            return null;

        var errors = _state.Validate();
        if (errors.Count == 0)
            return null;

        var first = errors[0];
        return first.Kind switch
        {
            AgentConfigValidationErrorKind.EmptyProviderId => _strings.ValidationEmptyId,
            AgentConfigValidationErrorKind.InvalidProviderId => string.Format(_strings.ValidationInvalidId, first.ProviderId),
            AgentConfigValidationErrorKind.DuplicateProviderId => string.Format(_strings.ValidationDuplicateId, first.ProviderId),
            AgentConfigValidationErrorKind.EmptyDisplayName => string.Format(_strings.ValidationEmptyName, first.ProviderId),
            AgentConfigValidationErrorKind.MissingCustomCommand => string.Format(_strings.ValidationMissingCommand, first.ProviderId, first.Detail ?? ""),
            AgentConfigValidationErrorKind.EmptyEnvironmentKey => string.Format(_strings.ValidationEmptyEnvKey, first.ProviderId),
            AgentConfigValidationErrorKind.MissingApiModel => string.Format(_strings.ValidationMissingApiModel, first.ProviderId, first.Detail ?? ""),
            AgentConfigValidationErrorKind.InvalidApiBaseUrl => string.Format(_strings.ValidationInvalidApiBaseUrl, first.ProviderId, first.Detail ?? ""),
            AgentConfigValidationErrorKind.MissingApiCredentials => string.Format(_strings.ValidationMissingApiCredentials, first.ProviderId, first.Detail ?? ""),
            AgentConfigValidationErrorKind.InvalidApiMaxTokens => string.Format(_strings.ValidationInvalidApiMaxTokens, first.ProviderId),
            _ => first.Kind.ToString()
        };
    }

    /// <summary>Validates and saves the minimal overlay to the configured store.</summary>
    public bool TrySave(out string? errorMessage)
    {
        errorMessage = Validate();
        if (errorMessage != null)
            return false;

        if (_store == null || _state == null)
            return true;

        try
        {
            var overlay = _state.BuildOverlay();
            _store.Save(overlay);
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = string.Format(_strings.SaveFailedFormat, ex.Message);
            return false;
        }
    }

    public void SelectProvider(EditableProviderModel? provider)
    {
        _selectedProvider = provider;
        UpdateSidebarSelectionVisuals();
        RebuildDetail();
    }

    private void ApplyStrings()
    {
        SharedLocationLabel.Text = _strings.SharedLocationLabel;
        OpenFolderButton.Content = _strings.OpenFolder;
        DiscoverT3CheckBox.Content = _strings.DiscoverT3Acp;
        ToolTip.SetTip(DiscoverT3CheckBox, _strings.DiscoverT3AcpToolTip);
        AddApiButton.Content = _strings.AddApi;
        AddAcpButton.Content = _strings.AddAcp;
        AddCliButton.Content = _strings.AddCli;
    }

    private void OnAddApiClick(object? sender, RoutedEventArgs e)
    {
        if (_state == null)
            return;
        var added = _state.AddCustomApi(_strings.NewApiDefaultName);
        _selectedProvider = added;
        RebuildSidebar();
        RebuildDetail();
        DirtyChanged?.Invoke();
    }

    private void OnDiscoverT3CheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _state == null)
            return;
        _state.DiscoverT3Acp = DiscoverT3CheckBox.IsChecked == true;
        DirtyChanged?.Invoke();
    }

    private void OnOpenFolderClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var dir = ConfigDirectoryPath;
            if (string.IsNullOrWhiteSpace(dir))
                return;
            Directory.CreateDirectory(dir);
            using var _ = Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch
        {
            // Ignore shell launch failures.
        }
    }

    private void OnAddAcpClick(object? sender, RoutedEventArgs e)
    {
        if (_state == null)
            return;
        var added = _state.AddCustomAcp(_strings.NewAcpDefaultName);
        _selectedProvider = added;
        RebuildSidebar();
        RebuildDetail();
        DirtyChanged?.Invoke();
    }

    private void OnAddCliClick(object? sender, RoutedEventArgs e)
    {
        if (_state == null)
            return;
        var added = _state.AddCustomCli(_strings.NewCliDefaultName);
        _selectedProvider = added;
        RebuildSidebar();
        RebuildDetail();
        DirtyChanged?.Invoke();
    }

    private void RebuildSidebar()
    {
        ProviderListHost.Children.Clear();
        _sidebarRows.Clear();
        if (_state == null)
            return;

        foreach (var provider in _state.Providers)
        {
            var row = BuildSidebarRow(provider);
            ProviderListHost.Children.Add(row);
        }

        UpdateSidebarSelectionVisuals();
    }

    private Border BuildSidebarRow(EditableProviderModel provider)
    {
        var statusDot = new Border
        {
            Width = 7,
            Height = 7,
            CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center
        };
        statusDot[!Border.BackgroundProperty] = new DynamicResourceExtension(
            provider.Enabled ? "SuccessBrush" : "TextMutedBrush");

        var nameText = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(provider.DisplayName) ? provider.Id : provider.DisplayName,
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };

        var titleRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 7,
            Children = { statusDot, nameText }
        };
        Grid.SetColumn(nameText, 1);

        var badges = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(14, 3, 0, 0)
        };

        foreach (var surface in provider.Surfaces)
        {
            var label = surface.Surface switch
            {
                AgentSurface.Acp => "ACP",
                AgentSurface.Api => "API",
                AgentSurface.Terminal => "CLI",
                AgentSurface.Desktop => "Desktop",
                AgentSurface.Ide => "IDE",
                _ => surface.DisplayName
            };
            badges.Children.Add(BuildMiniTag(label, surface.Surface is AgentSurface.Acp or AgentSurface.Api));
        }

        if (provider.Source != AgentProviderSource.BuiltIn)
        {
            var sourceLabel = provider.Source == AgentProviderSource.T3Code
                ? _strings.SourceT3Code
                : _strings.SourceCustom;
            badges.Children.Add(BuildMiniTag(sourceLabel, accent: false));
        }

        var card = new Border
        {
            Padding = new Thickness(10, 7),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = new StackPanel { Children = { titleRow, badges } }
        };

        card.PointerPressed += (_, _) => SelectProvider(provider);
        _sidebarRows[provider] = (card, nameText, statusDot);
        return card;
    }

    private void UpdateSidebarSelectionVisuals()
    {
        foreach (var (provider, entry) in _sidebarRows)
        {
            var selected = ReferenceEquals(provider, _selectedProvider);
            entry.Card[!Border.BackgroundProperty] = selected
                ? new DynamicResourceExtension("SubtleSurfaceBrush")
                : new DynamicResourceExtension("SurfaceBrush");
            entry.Card[!Border.BorderBrushProperty] = selected
                ? new DynamicResourceExtension("AccentBrush")
                : new DynamicResourceExtension("SurfaceBrush");
            entry.StatusDot[!Border.BackgroundProperty] = new DynamicResourceExtension(
                provider.Enabled ? "SuccessBrush" : "TextMutedBrush");
            entry.NameText.Text = string.IsNullOrWhiteSpace(provider.DisplayName) ? provider.Id : provider.DisplayName;
            if (selected)
                entry.Card.BringIntoView();
        }
    }

    private void RebuildDetail()
    {
        DetailHost.Children.Clear();
        if (_selectedProvider == null || _state == null)
            return;

        var provider = _selectedProvider;
        DetailHost.Children.Add(BuildBasicInfoCard(provider));
        if (!provider.IsPureApi)
            DetailHost.Children.Add(BuildEnvironmentCard(provider));

        foreach (var surface in provider.Surfaces)
            DetailHost.Children.Add(BuildSurfaceCard(provider, surface));

        var extraModesRow = new WrapPanel { Orientation = Orientation.Horizontal };
        if (!provider.HasAcpSurface)
        {
            var addAcpBtn = new Button
            {
                Content = _strings.AddAcpSurface,
                Padding = new Thickness(12, 6),
                Margin = new Thickness(0, 0, 8, 4),
                FontSize = 12
            };
            addAcpBtn.Click += (_, _) =>
            {
                _state.AddAcpSurface(provider);
                RebuildSidebar();
                RebuildDetail();
                DirtyChanged?.Invoke();
            };
            extraModesRow.Children.Add(addAcpBtn);
        }
        if (!provider.HasApiSurface)
        {
            var addApiBtn = new Button
            {
                Content = _strings.AddApiSurface,
                Padding = new Thickness(12, 6),
                Margin = new Thickness(0, 0, 8, 4),
                FontSize = 12
            };
            addApiBtn.Click += (_, _) =>
            {
                _state.AddApiSurface(provider);
                RebuildSidebar();
                RebuildDetail();
                DirtyChanged?.Invoke();
            };
            extraModesRow.Children.Add(addApiBtn);
        }
        if (extraModesRow.Children.Count > 0)
            DetailHost.Children.Add(extraModesRow);
    }

    private Border BuildBasicInfoCard(EditableProviderModel provider)
    {
        var sourceText = provider.Source switch
        {
            AgentProviderSource.T3Code => _strings.SourceT3Code,
            AgentProviderSource.Custom => _strings.SourceCustom,
            _ => _strings.SourceBuiltIn
        };

        var sourceBadge = BuildMiniTag(sourceText, provider.Source == AgentProviderSource.Custom);

        TextBlock? fileHintText = null;
        if (_store is DirectoryAgentConfigStore && !string.IsNullOrWhiteSpace(provider.Id))
        {
            fileHintText = new TextBlock
            {
                Text = DirectoryAgentConfigStore.GetProviderFileName(provider.Id),
                FontSize = 11.5,
                FontFamily = DefaultMonoFont,
                VerticalAlignment = VerticalAlignment.Center
            };
            fileHintText[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextMutedBrush");
        }

        var enabledCheck = new CheckBox
        {
            Content = _strings.Enabled,
            IsChecked = provider.Enabled,
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        enabledCheck.IsCheckedChanged += (_, _) =>
        {
            provider.Enabled = enabledCheck.IsChecked == true;
            UpdateSidebarSelectionVisuals();
            DirtyChanged?.Invoke();
        };

        var headerRight = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };

        if (provider.Source == AgentProviderSource.Custom)
        {
            var deleteBtn = new Button
            {
                Content = _strings.Delete,
                Padding = new Thickness(10, 4),
                MinHeight = 28,
                FontSize = 12
            };
            deleteBtn[!Button.ForegroundProperty] = new DynamicResourceExtension("DangerBrush");
            deleteBtn.Click += (_, _) =>
            {
                if (_state == null) return;
                var idx = _state.Providers.IndexOf(provider);
                if (_state.RemoveProvider(provider))
                {
                    _selectedProvider = _state.Providers.Count > 0
                        ? _state.Providers[Math.Clamp(idx, 0, _state.Providers.Count - 1)]
                        : null;
                    RebuildSidebar();
                    RebuildDetail();
                    DirtyChanged?.Invoke();
                }
            };
            headerRight.Children.Add(deleteBtn);
        }
        else
        {
            var resetBtn = new Button
            {
                Content = _strings.ResetToDefault,
                Padding = new Thickness(10, 4),
                MinHeight = 28,
                FontSize = 12
            };
            resetBtn.Click += (_, _) =>
            {
                if (_state == null) return;
                var idx = _state.Providers.IndexOf(provider);
                if (_state.ResetProvider(provider))
                {
                    _selectedProvider = _state.Providers[idx];
                    RebuildSidebar();
                    RebuildDetail();
                    DirtyChanged?.Invoke();
                }
            };
            headerRight.Children.Add(resetBtn);
        }

        var headerLeft = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { sourceBadge, enabledCheck }
        };
        if (fileHintText != null)
            headerLeft.Children.Add(fileHintText);

        var headerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 10,
            Children = { headerLeft, headerRight }
        };
        Grid.SetColumn(headerRight, 1);

        var nameBox = new TextBox
        {
            Text = provider.DisplayName,
            MinHeight = 32,
            FontSize = 13
        };
        nameBox.TextChanged += (_, _) =>
        {
            provider.DisplayName = nameBox.Text ?? "";
            UpdateSidebarSelectionVisuals();
            DirtyChanged?.Invoke();
        };

        var idBox = new TextBox
        {
            Text = provider.Id,
            MinHeight = 32,
            FontSize = 12.5,
            FontFamily = DefaultMonoFont,
            IsReadOnly = !(provider.Source == AgentProviderSource.Custom && provider.IsNew)
        };
        idBox.TextChanged += (_, _) =>
        {
            if (provider.Source == AgentProviderSource.Custom && provider.IsNew)
            {
                provider.Id = idBox.Text ?? "";
                if (fileHintText != null)
                    fileHintText.Text = string.IsNullOrWhiteSpace(provider.Id) ? "" : DirectoryAgentConfigStore.GetProviderFileName(provider.Id);
                DirtyChanged?.Invoke();
            }
        };

        var fieldsGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            ColumnSpacing = 12,
            Children =
            {
                BuildField(_strings.DisplayName, nameBox),
                BuildField(_strings.ProviderId, idBox)
            }
        };
        Grid.SetColumn(fieldsGrid.Children[1], 1);

        return WrapCard(new StackPanel
        {
            Spacing = 12,
            Children = { headerGrid, fieldsGrid }
        });
    }

    private Border BuildEnvironmentCard(EditableProviderModel provider)
    {
        var title = new TextBlock
        {
            Text = _strings.EnvironmentTitle,
            FontSize = 13,
            FontWeight = FontWeight.SemiBold
        };
        var hint = new TextBlock
        {
            Text = provider.IsPureAcp ? _strings.EnvironmentHintAcp : _strings.EnvironmentHintShared,
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap
        };
        hint[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextMutedBrush");

        var rowsHost = new StackPanel { Spacing = 6 };
        var wellKnown = AgentConfigEditorState.WellKnownEnvironmentVariables(provider.Id);
        var chipsPanel = new WrapPanel { Orientation = Orientation.Horizontal };

        foreach (var suggestion in wellKnown)
        {
            var chip = new Button
            {
                // Use TextBlock rather than raw string Content so Avalonia AccessText does not swallow '_'.
                Content = new TextBlock
                {
                    Text = $"+ {suggestion.Name}",
                    FontSize = 11.5,
                    FontFamily = DefaultMonoFont
                },
                Padding = new Thickness(8, 2),
                MinHeight = 24,
                Margin = new Thickness(0, 0, 6, 4)
            };
            chip.Click += (_, _) =>
            {
                var existing = provider.Environment.FirstOrDefault(e =>
                    e.Key.Equals(suggestion.Name, StringComparison.OrdinalIgnoreCase));
                if (existing == null)
                {
                    existing = new EditableEnvironmentEntry { Key = suggestion.Name, Value = "" };
                    provider.Environment.Add(existing);
                    RebuildEnvRows(rowsHost, provider.Environment, focusEntry: existing);
                    DirtyChanged?.Invoke();
                }
            };
            chipsPanel.Children.Add(chip);
        }

        RebuildEnvRows(rowsHost, provider.Environment);

        var addBtn = new Button
        {
            Content = _strings.AddVariable,
            Padding = new Thickness(10, 4),
            MinHeight = 28,
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        addBtn.Click += (_, _) =>
        {
            var entry = new EditableEnvironmentEntry();
            provider.Environment.Add(entry);
            RebuildEnvRows(rowsHost, provider.Environment, focusEntry: entry, focusKey: true);
            DirtyChanged?.Invoke();
        };

        return WrapCard(new StackPanel
        {
            Spacing = 8,
            Children = { title, hint, chipsPanel, rowsHost, addBtn }
        });
    }

    private Border BuildSurfaceCard(EditableProviderModel provider, EditableSurfaceModel surface)
    {
        if (surface.Surface == AgentSurface.Api)
            return BuildApiSurfaceCard(provider, surface);

        var surfaceTitle = surface.Surface switch
        {
            AgentSurface.Acp => "ACP",
            AgentSurface.Api => "API",
            AgentSurface.Terminal => "CLI",
            AgentSurface.Desktop => "Desktop",
            AgentSurface.Ide => "IDE",
            _ => surface.DisplayName
        };

        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"),
            ColumnSpacing = 10
        };
        header.Children.Add(new TextBlock
        {
            Text = surfaceTitle,
            FontSize = 13.5,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });

        if (provider.Surfaces.Count > 1)
        {
            var surfEnabled = new CheckBox
            {
                Content = _strings.Enabled,
                IsChecked = surface.Enabled,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            };
            surfEnabled.IsCheckedChanged += (_, _) =>
            {
                surface.Enabled = surfEnabled.IsChecked == true;
                DirtyChanged?.Invoke();
            };
            Grid.SetColumn(surfEnabled, 1);
            header.Children.Add(surfEnabled);
        }

        if (!surface.IsBaseline && provider.Surfaces.Count > 1)
        {
            var removeSurfBtn = new Button
            {
                Content = _strings.RemoveSurface,
                Padding = new Thickness(8, 2),
                MinHeight = 26,
                FontSize = 11.5
            };
            removeSurfBtn[!Button.ForegroundProperty] = new DynamicResourceExtension("DangerBrush");
            removeSurfBtn.Click += (_, _) =>
            {
                if (_state?.RemoveSurface(provider, surface) == true)
                {
                    RebuildSidebar();
                    RebuildDetail();
                    DirtyChanged?.Invoke();
                }
            };
            Grid.SetColumn(removeSurfBtn, 3);
            header.Children.Add(removeSurfBtn);
        }

        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(header);

        // Command / Executable path
        var detected = _resolveDetectedPath?.Invoke(provider.Id, surface.Id);
        var commandPlaceholder = !surface.IsBaseline
            ? _strings.CommandPlaceholderCustom
            : !string.IsNullOrWhiteSpace(detected)
                ? string.Format(_strings.CommandPlaceholderDetectedFormat, detected)
                : _strings.CommandPlaceholderAuto;

        var commandBox = new TextBox
        {
            Text = surface.Command,
            PlaceholderText = commandPlaceholder,
            FontFamily = DefaultMonoFont,
            FontSize = 12,
            MinHeight = 32
        };
        commandBox.TextChanged += (_, _) =>
        {
            surface.Command = commandBox.Text ?? "";
            DirtyChanged?.Invoke();
        };

        var browseFileBtn = new Button
        {
            Content = "…",
            MinWidth = 34,
            MinHeight = 32,
            Padding = new Thickness(8, 0)
        };
        ToolTip.SetTip(browseFileBtn, _strings.BrowseFile);
        browseFileBtn.Click += async (_, _) =>
        {
            var picked = await PickFileAsync(commandBox.Text);
            if (!string.IsNullOrWhiteSpace(picked))
                commandBox.Text = picked;
        };

        var commandRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 6,
            Children = { commandBox, browseFileBtn }
        };
        Grid.SetColumn(browseFileBtn, 1);

        content.Children.Add(BuildField(
            !surface.IsBaseline ? _strings.CommandLabelRequired : _strings.CommandLabelOptional,
            commandRow));

        // Arguments or Extra Arguments
        if (surface.EditsFullArguments)
        {
            var argsBox = new TextBox
            {
                Text = string.Join(Environment.NewLine, surface.Arguments),
                PlaceholderText = surface.Surface == AgentSurface.Acp
                    ? _strings.ArgumentsPlaceholderAcp
                    : _strings.ArgumentsPlaceholderCli,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.NoWrap,
                FontFamily = DefaultMonoFont,
                FontSize = 12,
                MinHeight = 72,
                MaxHeight = 148
            };
            argsBox.TextChanged += (_, _) =>
            {
                surface.Arguments = SplitLines(argsBox.Text);
                DirtyChanged?.Invoke();
            };
            content.Children.Add(BuildField(_strings.ArgumentsLabel, argsBox));
        }
        else if (surface.Surface == AgentSurface.Terminal)
        {
            var extraBox = new TextBox
            {
                Text = string.Join(Environment.NewLine, surface.ExtraArguments),
                PlaceholderText = _strings.ExtraArgumentsPlaceholder,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.NoWrap,
                FontFamily = DefaultMonoFont,
                FontSize = 12,
                MinHeight = 62,
                MaxHeight = 128
            };
            extraBox.TextChanged += (_, _) =>
            {
                surface.ExtraArguments = SplitLines(extraBox.Text);
                DirtyChanged?.Invoke();
            };
            content.Children.Add(BuildField(_strings.ExtraArgumentsLabel, extraBox));
        }

        // Surface-specific environment (only for multi-surface providers so single-surface providers stay clean)
        if (!provider.IsPureAcp && provider.Surfaces.Count > 1)
        {
            var surfEnvHost = new StackPanel { Spacing = 6, Margin = new Thickness(0, 6, 0, 0) };
            RebuildEnvRows(surfEnvHost, surface.Environment);

            var addSurfEnvBtn = new Button
            {
                Content = _strings.AddVariable,
                Padding = new Thickness(8, 3),
                MinHeight = 26,
                FontSize = 11.5,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            addSurfEnvBtn.Click += (_, _) =>
            {
                var entry = new EditableEnvironmentEntry();
                surface.Environment.Add(entry);
                RebuildEnvRows(surfEnvHost, surface.Environment, focusEntry: entry, focusKey: true);
                DirtyChanged?.Invoke();
            };

            var expander = new Expander
            {
                Header = _strings.SurfaceEnvironmentTitle,
                IsExpanded = surface.Environment.Count > 0,
                Padding = new Thickness(0),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Content = new StackPanel
                {
                    Spacing = 6,
                    Children = { surfEnvHost, addSurfEnvBtn }
                }
            };
            content.Children.Add(expander);
        }

        return WrapCard(content);
    }

    private Border BuildApiSurfaceCard(EditableProviderModel provider, EditableSurfaceModel surface)
    {
        var api = surface.Api ??= new EditableApiModel();

        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"),
            ColumnSpacing = 10
        };
        header.Children.Add(new TextBlock
        {
            Text = "API",
            FontSize = 13.5,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });

        if (provider.Surfaces.Count > 1)
        {
            var surfEnabled = new CheckBox
            {
                Content = _strings.Enabled,
                IsChecked = surface.Enabled,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            };
            surfEnabled.IsCheckedChanged += (_, _) =>
            {
                surface.Enabled = surfEnabled.IsChecked == true;
                DirtyChanged?.Invoke();
            };
            Grid.SetColumn(surfEnabled, 1);
            header.Children.Add(surfEnabled);
        }

        if (!surface.IsBaseline && provider.Surfaces.Count > 1)
        {
            var removeSurfBtn = new Button
            {
                Content = _strings.RemoveSurface,
                Padding = new Thickness(8, 2),
                MinHeight = 26,
                FontSize = 11.5
            };
            removeSurfBtn[!Button.ForegroundProperty] = new DynamicResourceExtension("DangerBrush");
            removeSurfBtn.Click += (_, _) =>
            {
                if (_state?.RemoveSurface(provider, surface) == true)
                {
                    RebuildSidebar();
                    RebuildDetail();
                    DirtyChanged?.Invoke();
                }
            };
            Grid.SetColumn(removeSurfBtn, 3);
            header.Children.Add(removeSurfBtn);
        }

        var protocolOptions = new[]
        {
            new KeyValuePair<AgentApiProtocol, string>(AgentApiProtocol.OpenAiCompatible, _strings.ApiProtocolOpenAi),
            new KeyValuePair<AgentApiProtocol, string>(AgentApiProtocol.Anthropic, _strings.ApiProtocolAnthropic)
        };
        var protocolBox = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinHeight = 32,
            FontSize = 12.5,
            ItemsSource = protocolOptions.Select(p => p.Value).ToArray(),
            SelectedIndex = api.Protocol == AgentApiProtocol.Anthropic ? 1 : 0
        };

        var baseUrlBox = new TextBox
        {
            Text = api.BaseUrl,
            PlaceholderText = api.Protocol == AgentApiProtocol.Anthropic
                ? "https://api.anthropic.com"
                : "https://api.openai.com/v1",
            FontFamily = DefaultMonoFont,
            FontSize = 12,
            MinHeight = 32
        };

        var apiKeyBox = new TextBox
        {
            Text = api.ApiKey,
            PlaceholderText = _strings.ApiKeyPlaceholder,
            PasswordChar = '•',
            RevealPassword = false,
            FontFamily = DefaultMonoFont,
            FontSize = 12,
            MinHeight = 32
        };
        var toggleKeyBtn = new Button
        {
            Content = _strings.ApiShowKey,
            MinHeight = 32,
            Padding = new Thickness(8, 0),
            FontSize = 11.5
        };
        toggleKeyBtn.Click += (_, _) =>
        {
            apiKeyBox.RevealPassword = !apiKeyBox.RevealPassword;
            toggleKeyBtn.Content = apiKeyBox.RevealPassword ? _strings.ApiHideKey : _strings.ApiShowKey;
        };
        var apiKeyRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 6,
            Children = { apiKeyBox, toggleKeyBtn }
        };
        Grid.SetColumn(toggleKeyBtn, 1);

        var apiKeyEnvBox = new TextBox
        {
            Text = api.ApiKeyEnv,
            PlaceholderText = api.Protocol == AgentApiProtocol.Anthropic ? "ANTHROPIC_API_KEY" : _strings.ApiKeyEnvPlaceholder,
            FontFamily = DefaultMonoFont,
            FontSize = 12,
            MinHeight = 32
        };

        var modelBox = new TextBox
        {
            Text = api.Model,
            PlaceholderText = _strings.ApiModelPlaceholder,
            FontFamily = DefaultMonoFont,
            FontSize = 12,
            MinHeight = 32
        };

        var maxTokensBox = new TextBox
        {
            Text = api.MaxTokens,
            PlaceholderText = _strings.ApiMaxTokensPlaceholder,
            FontFamily = DefaultMonoFont,
            FontSize = 12,
            MinHeight = 32
        };

        var modelsBox = new TextBox
        {
            Text = string.Join(Environment.NewLine, api.Models),
            PlaceholderText = _strings.ApiModelsPlaceholder,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            FontFamily = DefaultMonoFont,
            FontSize = 12,
            MinHeight = 58,
            MaxHeight = 120
        };

        var systemPromptBox = new TextBox
        {
            Text = api.SystemPrompt,
            PlaceholderText = _strings.ApiSystemPromptPlaceholder,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            MinHeight = 58,
            MaxHeight = 120
        };

        protocolBox.SelectionChanged += (_, _) =>
        {
            api.Protocol = protocolBox.SelectedIndex == 1 ? AgentApiProtocol.Anthropic : AgentApiProtocol.OpenAiCompatible;
            baseUrlBox.PlaceholderText = api.Protocol == AgentApiProtocol.Anthropic
                ? "https://api.anthropic.com"
                : "https://api.openai.com/v1";
            apiKeyEnvBox.PlaceholderText = api.Protocol == AgentApiProtocol.Anthropic
                ? "ANTHROPIC_API_KEY"
                : _strings.ApiKeyEnvPlaceholder;
            DirtyChanged?.Invoke();
        };
        baseUrlBox.TextChanged += (_, _) => { api.BaseUrl = baseUrlBox.Text ?? ""; DirtyChanged?.Invoke(); };
        apiKeyBox.TextChanged += (_, _) => { api.ApiKey = apiKeyBox.Text ?? ""; DirtyChanged?.Invoke(); };
        apiKeyEnvBox.TextChanged += (_, _) => { api.ApiKeyEnv = apiKeyEnvBox.Text ?? ""; DirtyChanged?.Invoke(); };
        modelBox.TextChanged += (_, _) => { api.Model = modelBox.Text ?? ""; DirtyChanged?.Invoke(); };
        maxTokensBox.TextChanged += (_, _) => { api.MaxTokens = maxTokensBox.Text ?? ""; DirtyChanged?.Invoke(); };
        modelsBox.TextChanged += (_, _) => { api.Models = SplitLines(modelsBox.Text); DirtyChanged?.Invoke(); };
        systemPromptBox.TextChanged += (_, _) => { api.SystemPrompt = systemPromptBox.Text ?? ""; DirtyChanged?.Invoke(); };

        // Quick preset chips for common API providers
        var presets = new (string Label, AgentApiProtocol Protocol, string BaseUrl, string KeyEnv, string Model)[]
        {
            ("OpenAI", AgentApiProtocol.OpenAiCompatible, "https://api.openai.com/v1", "OPENAI_API_KEY", "gpt-4o"),
            ("DeepSeek", AgentApiProtocol.OpenAiCompatible, "https://api.deepseek.com/v1", "DEEPSEEK_API_KEY", "deepseek-chat"),
            ("Anthropic", AgentApiProtocol.Anthropic, "https://api.anthropic.com", "ANTHROPIC_API_KEY", "claude-sonnet-4-5"),
            ("Ollama", AgentApiProtocol.OpenAiCompatible, "http://localhost:11434/v1", "", "qwen2.5:14b")
        };
        var presetRow = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var preset in presets)
        {
            var btn = new Button
            {
                Content = new TextBlock { Text = preset.Label, FontSize = 11.5 },
                Padding = new Thickness(9, 2),
                MinHeight = 24,
                Margin = new Thickness(0, 0, 6, 4)
            };
            btn.Click += (_, _) =>
            {
                protocolBox.SelectedIndex = preset.Protocol == AgentApiProtocol.Anthropic ? 1 : 0;
                baseUrlBox.Text = preset.BaseUrl;
                apiKeyEnvBox.Text = preset.KeyEnv;
                modelBox.Text = preset.Model;
            };
            presetRow.Children.Add(btn);
        }

        var credGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            ColumnSpacing = 12,
            Children =
            {
                BuildField(_strings.ApiKeyLabel, apiKeyRow),
                BuildField(_strings.ApiKeyEnvLabel, apiKeyEnvBox)
            }
        };
        Grid.SetColumn(credGrid.Children[1], 1);

        var modelGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("2*,*"),
            ColumnSpacing = 12,
            Children =
            {
                BuildField(_strings.ApiModelLabel, modelBox),
                BuildField(_strings.ApiMaxTokensLabel, maxTokensBox)
            }
        };
        Grid.SetColumn(modelGrid.Children[1], 1);

        return WrapCard(new StackPanel
        {
            Spacing = 10,
            Children =
            {
                header,
                presetRow,
                BuildField(_strings.ApiProtocolLabel, protocolBox),
                BuildField(_strings.ApiBaseUrlLabel, baseUrlBox),
                credGrid,
                modelGrid,
                BuildField(_strings.ApiModelsLabel, modelsBox),
                BuildField(_strings.ApiSystemPromptLabel, systemPromptBox)
            }
        });
    }

    private void RebuildEnvRows(
        StackPanel host,
        List<EditableEnvironmentEntry> entries,
        EditableEnvironmentEntry? focusEntry = null,
        bool focusKey = false)
    {
        host.Children.Clear();
        foreach (var entry in entries)
        {
            var keyBox = new TextBox
            {
                Text = entry.Key,
                PlaceholderText = _strings.EnvKeyPlaceholder,
                FontFamily = DefaultMonoFont,
                FontSize = 12,
                MinHeight = 30
            };

            var valueBox = new TextBox
            {
                Text = entry.Value,
                PlaceholderText = _strings.EnvValuePlaceholder,
                FontFamily = DefaultMonoFont,
                FontSize = 12,
                MinHeight = 30
            };

            var folderBtn = new Button
            {
                Content = "…",
                MinWidth = 32,
                MinHeight = 30,
                Padding = new Thickness(6, 0),
                IsVisible = AgentConfigEditorState.IsDirectoryEnvVar(entry.Key)
            };
            ToolTip.SetTip(folderBtn, _strings.BrowseFolder);
            folderBtn.Click += async (_, _) =>
            {
                var picked = await PickFolderAsync(valueBox.Text);
                if (!string.IsNullOrWhiteSpace(picked))
                    valueBox.Text = picked;
            };

            var removeBtn = new Button
            {
                Content = "×",
                MinWidth = 30,
                MinHeight = 30,
                Padding = new Thickness(6, 0),
                FontSize = 14
            };
            ToolTip.SetTip(removeBtn, _strings.Remove);
            removeBtn.Click += (_, _) =>
            {
                entries.Remove(entry);
                RebuildEnvRows(host, entries);
                DirtyChanged?.Invoke();
            };

            keyBox.TextChanged += (_, _) =>
            {
                entry.Key = keyBox.Text ?? "";
                folderBtn.IsVisible = AgentConfigEditorState.IsDirectoryEnvVar(entry.Key);
                DirtyChanged?.Invoke();
            };
            valueBox.TextChanged += (_, _) =>
            {
                entry.Value = valueBox.Text ?? "";
                DirtyChanged?.Invoke();
            };

            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("185,*,Auto,Auto"),
                ColumnSpacing = 6,
                Children = { keyBox, valueBox, folderBtn, removeBtn }
            };
            Grid.SetColumn(valueBox, 1);
            Grid.SetColumn(folderBtn, 2);
            Grid.SetColumn(removeBtn, 3);
            host.Children.Add(row);

            if (ReferenceEquals(entry, focusEntry))
            {
                var target = focusKey ? keyBox : valueBox;
                target.AttachedToVisualTree += (_, _) => target.Focus();
            }
        }
    }

    private async Task<string?> PickFolderAsync(string? currentPath)
    {
        var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (provider == null)
            return null;

        IStorageFolder? startFolder = null;
        if (!string.IsNullOrWhiteSpace(currentPath) && Directory.Exists(currentPath))
            startFolder = await provider.TryGetFolderFromPathAsync(currentPath);

        var folders = await provider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = _strings.BrowseFolder,
            AllowMultiple = false,
            SuggestedStartLocation = startFolder
        });

        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    private async Task<string?> PickFileAsync(string? currentPath)
    {
        var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (provider == null)
            return null;

        IStorageFolder? startFolder = null;
        var dir = !string.IsNullOrWhiteSpace(currentPath) ? Path.GetDirectoryName(currentPath) : null;
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            startFolder = await provider.TryGetFolderFromPathAsync(dir);

        var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = _strings.BrowseFile,
            AllowMultiple = false,
            SuggestedStartLocation = startFolder
        });

        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    private static List<string> SplitLines(string? text) =>
        string.IsNullOrEmpty(text)
            ? []
            : text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').ToList();

    private static Border WrapCard(Control child)
    {
        var card = new Border
        {
            Padding = new Thickness(16, 14),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Child = child
        };
        card[!Border.BackgroundProperty] = new DynamicResourceExtension("SurfaceBrush");
        card[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderBrushSoft");
        return card;
    }

    private static StackPanel BuildField(string label, Control control)
    {
        var text = new TextBlock
        {
            Text = label,
            FontSize = 12,
            FontWeight = FontWeight.Medium
        };
        text[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextMutedBrush");
        return new StackPanel
        {
            Spacing = 4,
            Children = { text, control }
        };
    }

    private static Border BuildMiniTag(string text, bool accent)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = 10.5,
            FontWeight = FontWeight.Medium
        };
        label[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(accent ? "AccentBrush" : "TextMutedBrush");

        var badge = new Border
        {
            Padding = new Thickness(6, 2),
            Margin = new Thickness(0, 0, 4, 2),
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = label
        };
        badge[!Border.BackgroundProperty] = new DynamicResourceExtension("SubtleSurfaceBrush");
        badge[!Border.BorderBrushProperty] = new DynamicResourceExtension(accent ? "AccentBrush" : "BorderBrushSoft");
        return badge;
    }
}
