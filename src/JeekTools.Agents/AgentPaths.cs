namespace JeekTools.Agents;

public static class AgentPaths
{
    public static string? Expand(string template, Func<string, string?> resolve)
    {
        if (string.IsNullOrEmpty(template))
            return template;

        if (template == "~" || template.StartsWith("~/", StringComparison.Ordinal) || template.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = resolve("USERPROFILE");
            if (string.IsNullOrWhiteSpace(home))
                return null;
            template = template.Length == 1
                ? home.Trim()
                : home.Trim().TrimEnd('/', '\\') + template[1..];
        }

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
