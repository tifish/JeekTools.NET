namespace JeekTools.Agents;

public static class AgentPaths
{
    public static string? Expand(string template, Func<string, string?> resolve)
    {
        var parts = template.Split('%');
        if (parts.Length % 2 == 0) return null;
        for (int i = 1; i < parts.Length; i += 2)
        {
            var value = resolve(parts[i]);
            if (string.IsNullOrWhiteSpace(value)) return null;
            parts[i] = value.Trim();
        }
        return string.Concat(parts).Replace('/', Path.DirectorySeparatorChar);
    }
}
