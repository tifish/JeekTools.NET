using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace JeekTools.Agents.Avalonia;

/// <summary>
/// Reusable modal dialog hosting <see cref="AgentConfigView"/> so any JeekTools Avalonia app
/// can open the shared ACP and CLI configuration UI in one call.
/// </summary>
public static class AgentConfigDialog
{
    public static async Task<bool> ShowAsync(
        Window owner,
        IAgentConfigStore? store = null,
        AgentRegistryConfig? baseline = null,
        IReadOnlySet<string>? t3ProviderIds = null,
        bool defaultDiscoverT3Acp = true,
        Func<string, string, string?>? resolveDetectedPath = null,
        AgentConfigStrings? strings = null,
        string? initialProviderId = null)
    {
        var uiStrings = strings ?? AgentConfigStrings.English;
        var view = new AgentConfigView { Strings = uiStrings };
        view.Load(store, baseline, t3ProviderIds, defaultDiscoverT3Acp, resolveDetectedPath, initialProviderId);

        var errorText = new TextBlock
        {
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        errorText[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("DangerBrush");

        var saveBtn = new Button
        {
            Content = uiStrings.Save,
            MinWidth = 88,
            Padding = new Thickness(16, 6),
            IsDefault = true
        };
        saveBtn.Classes.Add("accent");

        var cancelBtn = new Button
        {
            Content = uiStrings.Cancel,
            MinWidth = 88,
            Padding = new Thickness(16, 6),
            IsCancel = true
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { saveBtn, cancelBtn }
        };

        var footerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 12,
            Children = { errorText, buttons }
        };
        Grid.SetColumn(buttons, 1);

        var footer = new Border
        {
            Padding = new Thickness(16, 12),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = footerGrid
        };
        footer[!Border.BackgroundProperty] = new DynamicResourceExtension("SurfaceBrush");
        footer[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderBrushSoft");

        var layout = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);
        layout.Children.Add(view);

        var dialog = new Window
        {
            Name = "AgentConfigDialog",
            Title = uiStrings.DialogTitle,
            Width = 920,
            Height = 640,
            MinWidth = 700,
            MinHeight = 480,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = true,
            Content = layout
        };
        AgentThemeDefaults.EnsureFallbacks(dialog);

        saveBtn.Click += (_, _) =>
        {
            if (view.TrySave(out var error))
            {
                dialog.Close(true);
            }
            else
            {
                errorText.Text = error ?? "";
            }
        };

        cancelBtn.Click += (_, _) => dialog.Close(false);

        return await dialog.ShowDialog<bool>(owner);
    }
}
