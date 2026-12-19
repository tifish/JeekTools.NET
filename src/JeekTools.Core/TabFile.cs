using System.Text;

namespace JeekTools;

public class TabFile
{
    public const char Separator = '\t';
    private const string DefaultNewLine = "\n";

    public List<List<string>> Rows { get; } = [];
    public string NewLine { get; private set; } = DefaultNewLine;
    public bool HasUtf8Bom { get; private set; }

    public bool Load(string tabPath)
    {
        if (!File.Exists(tabPath))
            return false;

        var bytes = File.ReadAllBytes(tabPath);
        ParseBytes(bytes);
        return true;
    }

    public async Task<bool> LoadAsync(string tabPath, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(tabPath))
            return false;

        var bytes = await File.ReadAllBytesAsync(tabPath, cancellationToken).ConfigureAwait(false);
        ParseBytes(bytes);
        return true;
    }

    public void Save(string tabPath)
    {
        using var writer = new StreamWriter(tabPath, false, new UTF8Encoding(HasUtf8Bom));
        writer.NewLine = NewLine;
        foreach (var row in Rows)
            writer.WriteLine(string.Join(Separator, row));
    }

    public async Task SaveAsync(string tabPath, CancellationToken cancellationToken = default)
    {
        await using var writer = new StreamWriter(tabPath, false, new UTF8Encoding(HasUtf8Bom));
        writer.NewLine = NewLine;
        foreach (var row in Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await writer.WriteLineAsync(string.Join(Separator, row)).ConfigureAwait(false);
        }
    }

    private void ParseBytes(byte[] bytes)
    {
        HasUtf8Bom = bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf;
        NewLine = DetectNewLine(bytes);

        var offset = HasUtf8Bom ? 3 : 0;
        var text = Encoding.UTF8.GetString(bytes, offset, bytes.Length - offset);
        Rows.Clear();
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            if (!string.IsNullOrEmpty(line))
                Rows.Add([.. line.Split(Separator)]);
        }
    }

    private static string DetectNewLine(byte[] bytes)
    {
        for (var i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] == '\r')
                return i + 1 < bytes.Length && bytes[i + 1] == '\n' ? "\r\n" : "\r";

            if (bytes[i] == '\n')
                return "\n";
        }

        return DefaultNewLine;
    }
}
