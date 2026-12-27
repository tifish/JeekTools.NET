using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace JeekTools.Agents.Avalonia;

/// <summary>
/// Lightweight, AOT-safe Markdown renderer producing selectable Avalonia controls
/// (headings, fenced code cards with copy button, lists, blockquotes, pipe tables, and inline styling).
/// </summary>
internal static class AcpMarkdownRenderer
{
    public static Control Render(
        string markdown,
        double fontSize,
        FontFamily monoFont,
        AcpChatStrings strings,
        Func<string, Task> copyTextAsync)
    {
        var panel = new StackPanel { Spacing = 8 };
        if (string.IsNullOrEmpty(markdown))
            return panel;

        var lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var i = 0;
        var paragraph = new StringBuilder();

        void FlushParagraph()
        {
            if (paragraph.Length == 0)
                return;
            var text = paragraph.ToString().TrimEnd();
            paragraph.Clear();
            if (text.Length > 0)
                panel.Children.Add(BuildInlineTextBlock(text, fontSize, monoFont));
        }

        while (i < lines.Length)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();

            // Fenced code block ```lang
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                FlushParagraph();
                var lang = trimmed[3..].Trim();
                var code = new StringBuilder();
                i++;
                while (i < lines.Length && !lines[i].TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    if (code.Length > 0) code.Append('\n');
                    code.Append(lines[i]);
                    i++;
                }
                if (i < lines.Length) i++; // closing fence
                panel.Children.Add(BuildCodeBlock(code.ToString(), lang, fontSize, monoFont, strings, copyTextAsync));
                continue;
            }

            // Blank line ends paragraph
            if (string.IsNullOrWhiteSpace(line))
            {
                FlushParagraph();
                i++;
                continue;
            }

            // Horizontal rule
            if (IsHorizontalRule(trimmed))
            {
                FlushParagraph();
                var rule = new Border
                {
                    Height = 1,
                    Margin = new Thickness(0, 4),
                    Opacity = 0.55
                };
                rule[!Border.BackgroundProperty] = new DynamicResourceExtension("BorderBrushSoft");
                panel.Children.Add(rule);
                i++;
                continue;
            }

            // Heading (# to ####)
            if (TryParseHeading(trimmed, out var level, out var headingText))
            {
                FlushParagraph();
                var size = level switch
                {
                    1 => fontSize + 4.5,
                    2 => fontSize + 2.5,
                    3 => fontSize + 1.0,
                    _ => fontSize + 0.5
                };
                var tb = BuildInlineTextBlock(headingText, size, monoFont, FontWeight.SemiBold);
                tb.Margin = new Thickness(0, level == 1 ? 6 : 4, 0, 1);
                panel.Children.Add(tb);
                i++;
                continue;
            }

            // Blockquote
            if (trimmed.StartsWith('>'))
            {
                FlushParagraph();
                var quote = new StringBuilder();
                while (i < lines.Length && lines[i].TrimStart().StartsWith('>'))
                {
                    var q = lines[i].TrimStart();
                    q = q.Length > 1 && q[1] == ' ' ? q[2..] : q[1..];
                    if (quote.Length > 0) quote.Append('\n');
                    quote.Append(q);
                    i++;
                }
                panel.Children.Add(BuildBlockquote(quote.ToString(), fontSize, monoFont));
                continue;
            }

            // Pipe table (header + separator)
            if (i + 1 < lines.Length && line.Contains('|') && IsTableSeparator(lines[i + 1]))
            {
                FlushParagraph();
                var rows = new List<string[]>();
                rows.Add(SplitTableRow(line));
                i += 2; // skip separator
                while (i < lines.Length && lines[i].Contains('|') && !string.IsNullOrWhiteSpace(lines[i]))
                {
                    rows.Add(SplitTableRow(lines[i]));
                    i++;
                }
                panel.Children.Add(BuildTable(rows, fontSize, monoFont));
                continue;
            }

            // Unordered or ordered list item
            if (TryParseListItem(trimmed, out var bullet, out var itemText))
            {
                FlushParagraph();
                var listPanel = new StackPanel { Spacing = 3, Margin = new Thickness(4, 0, 0, 0) };
                while (i < lines.Length && TryParseListItem(lines[i].TrimStart(), out bullet, out itemText))
                {
                    listPanel.Children.Add(BuildListRow(bullet, itemText, fontSize, monoFont));
                    i++;
                }
                panel.Children.Add(listPanel);
                continue;
            }

            if (paragraph.Length > 0)
                paragraph.Append('\n');
            paragraph.Append(line);
            i++;
        }

        FlushParagraph();
        return panel;
    }

    private static Control BuildCodeBlock(
        string code,
        string lang,
        double fontSize,
        FontFamily monoFont,
        AcpChatStrings strings,
        Func<string, Task> copyTextAsync)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Margin = new Thickness(0, 2)
        };
        card[!Border.BackgroundProperty] = new DynamicResourceExtension("SubtleSurfaceBrush");
        card[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderBrushSoft");

        var root = new DockPanel();

        var header = new Border
        {
            Padding = new Thickness(8, 3),
            BorderThickness = new Thickness(0, 0, 0, 1)
        };
        header[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderBrushSoft");

        var headerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var langLabel = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(lang) ? "code" : lang,
            FontSize = Math.Max(10.5, fontSize - 2),
            FontFamily = monoFont,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.78
        };
        headerGrid.Children.Add(langLabel);

        var copyBtn = new Button
        {
            Content = strings.Copy,
            FontSize = Math.Max(10.5, fontSize - 2),
            Padding = new Thickness(6, 1),
            MinHeight = 20,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0)
        };
        copyBtn.Click += async (_, _) =>
        {
            await copyTextAsync(code);
            copyBtn.Content = strings.Copied;
            await Task.Delay(1200);
            copyBtn.Content = strings.Copy;
        };
        Grid.SetColumn(copyBtn, 1);
        headerGrid.Children.Add(copyBtn);
        header.Child = headerGrid;
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var codeText = new SelectableTextBlock
        {
            Text = code,
            FontFamily = monoFont,
            FontSize = Math.Max(11, fontSize - 1),
            TextWrapping = TextWrapping.NoWrap,
            Padding = new Thickness(8, 6)
        };
        var scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = codeText
        };
        root.Children.Add(scroller);
        card.Child = root;
        return card;
    }

    private static Control BuildBlockquote(string text, double fontSize, FontFamily monoFont)
    {
        var border = new Border
        {
            BorderThickness = new Thickness(3, 0, 0, 0),
            Padding = new Thickness(8, 2, 2, 2),
            Margin = new Thickness(2, 2, 0, 2)
        };
        border[!Border.BorderBrushProperty] = new DynamicResourceExtension("AccentBrush");
        var tb = BuildInlineTextBlock(text, fontSize, monoFont);
        tb.Opacity = 0.88;
        border.Child = tb;
        return border;
    }

    private static Control BuildListRow(string bullet, string itemText, double fontSize, FontFamily monoFont)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 6
        };
        var marker = new TextBlock
        {
            Text = bullet,
            FontSize = fontSize,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Top,
            Opacity = 0.8
        };
        var content = BuildInlineTextBlock(itemText, fontSize, monoFont);
        Grid.SetColumn(content, 1);
        grid.Children.Add(marker);
        grid.Children.Add(content);
        return grid;
    }

    private static Control BuildTable(List<string[]> rows, double fontSize, FontFamily monoFont)
    {
        var colCount = rows.Max(r => r.Length);
        var grid = new Grid();
        for (var c = 0; c < colCount; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        for (var r = 0; r < rows.Count; r++)
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

        for (var r = 0; r < rows.Count; r++)
        {
            for (var c = 0; c < colCount; c++)
            {
                var cellText = c < rows[r].Length ? rows[r][c] : "";
                var cell = new Border
                {
                    BorderThickness = new Thickness(0, 0, 1, 1),
                    Padding = new Thickness(6, 3),
                    Child = BuildInlineTextBlock(cellText, Math.Max(11, fontSize - 0.5), monoFont,
                        r == 0 ? FontWeight.SemiBold : FontWeight.Normal)
                };
                cell[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderBrushSoft");
                if (r == 0)
                    cell[!Border.BackgroundProperty] = new DynamicResourceExtension("SubtleSurfaceBrush");
                Grid.SetRow(cell, r);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }
        }

        var outer = new Border
        {
            BorderThickness = new Thickness(1, 1, 0, 0),
            CornerRadius = new CornerRadius(4),
            ClipToBounds = true,
            Child = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = grid
            }
        };
        outer[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderBrushSoft");
        return outer;
    }

    internal static SelectableTextBlock BuildInlineTextBlock(
        string text,
        double fontSize,
        FontFamily monoFont,
        FontWeight defaultWeight = FontWeight.Normal)
    {
        var tb = new SelectableTextBlock
        {
            FontSize = fontSize,
            FontWeight = defaultWeight,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = Math.Round(fontSize * 1.56)
        };
        var inlines = tb.Inlines ??= new InlineCollection();
        ParseInlines(text, inlines, monoFont, defaultWeight);
        return tb;
    }

    private static void ParseInlines(string text, InlineCollection inlines, FontFamily monoFont, FontWeight baseWeight)
    {
        var i = 0;
        var plain = new StringBuilder();

        void FlushPlain()
        {
            if (plain.Length == 0)
                return;
            inlines.Add(new Run(plain.ToString()) { FontWeight = baseWeight });
            plain.Clear();
        }

        while (i < text.Length)
        {
            // Inline code `...`
            if (text[i] == '`')
            {
                var close = text.IndexOf('`', i + 1);
                if (close > i + 1)
                {
                    FlushPlain();
                    var codeRun = new Run($" {text[(i + 1)..close]} ")
                    {
                        FontFamily = monoFont,
                        FontWeight = FontWeight.Medium
                    };
                    codeRun[!Run.BackgroundProperty] = new DynamicResourceExtension("SubtleSurfaceBrush");
                    inlines.Add(codeRun);
                    i = close + 1;
                    continue;
                }
            }

            // Bold **...**
            if (i + 1 < text.Length && text[i] == '*' && text[i + 1] == '*')
            {
                var close = text.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (close > i + 2)
                {
                    FlushPlain();
                    inlines.Add(new Run(text[(i + 2)..close]) { FontWeight = FontWeight.Bold });
                    i = close + 2;
                    continue;
                }
            }

            // Strikethrough ~~...~~
            if (i + 1 < text.Length && text[i] == '~' && text[i + 1] == '~')
            {
                var close = text.IndexOf("~~", i + 2, StringComparison.Ordinal);
                if (close > i + 2)
                {
                    FlushPlain();
                    inlines.Add(new Run(text[(i + 2)..close])
                    {
                        FontWeight = baseWeight,
                        TextDecorations = TextDecorations.Strikethrough
                    });
                    i = close + 2;
                    continue;
                }
            }

            // Italic *...*
            if (text[i] == '*' && (i + 1 < text.Length && text[i + 1] != ' ' && text[i + 1] != '*'))
            {
                var close = text.IndexOf('*', i + 1);
                if (close > i + 1)
                {
                    FlushPlain();
                    inlines.Add(new Run(text[(i + 1)..close])
                    {
                        FontWeight = baseWeight,
                        FontStyle = FontStyle.Italic
                    });
                    i = close + 1;
                    continue;
                }
            }

            // Markdown link [label](url)
            if (text[i] == '[')
            {
                var mid = text.IndexOf("](", i + 1, StringComparison.Ordinal);
                if (mid > i + 1)
                {
                    var close = text.IndexOf(')', mid + 2);
                    if (close > mid + 2)
                    {
                        FlushPlain();
                        var label = text[(i + 1)..mid];
                        var linkRun = new Run(label)
                        {
                            FontWeight = FontWeight.Medium,
                            TextDecorations = TextDecorations.Underline
                        };
                        linkRun[!Run.ForegroundProperty] = new DynamicResourceExtension("AccentBrush");
                        inlines.Add(linkRun);
                        i = close + 1;
                        continue;
                    }
                }
            }

            plain.Append(text[i]);
            i++;
        }

        FlushPlain();
    }

    private static bool TryParseHeading(string trimmed, out int level, out string text)
    {
        level = 0;
        text = "";
        while (level < trimmed.Length && level < 4 && trimmed[level] == '#')
            level++;
        if (level == 0 || level >= trimmed.Length || trimmed[level] != ' ')
            return false;
        text = trimmed[(level + 1)..].Trim();
        return text.Length > 0;
    }

    private static bool TryParseListItem(string trimmed, out string bullet, out string text)
    {
        bullet = "";
        text = "";
        if (trimmed.Length >= 2 && (trimmed[0] is '-' or '*' or '+') && trimmed[1] == ' ')
        {
            bullet = "•";
            text = trimmed[2..].TrimStart();
            return true;
        }

        var dot = trimmed.IndexOf(". ", StringComparison.Ordinal);
        if (dot is > 0 and <= 3 && trimmed[..dot].All(char.IsDigit))
        {
            bullet = trimmed[..(dot + 1)];
            text = trimmed[(dot + 2)..].TrimStart();
            return true;
        }

        return false;
    }

    private static bool IsHorizontalRule(string trimmed)
    {
        if (trimmed.Length < 3)
            return false;
        var ch = trimmed[0];
        return ch is '-' or '*' or '_' && trimmed.All(c => c == ch || c == ' ');
    }

    private static bool IsTableSeparator(string line)
    {
        var trimmed = line.Trim();
        return trimmed.Contains('-') && trimmed.Contains('|')
            && trimmed.All(c => c is '|' or '-' or ':' or ' ');
    }

    private static string[] SplitTableRow(string line) =>
        line.Trim().Trim('|').Split('|').Select(c => c.Trim()).ToArray();
}
