namespace JeekTools.Agents;

/// <summary>
/// Manages the shared cross-application JeekTools agent configuration directory
/// (<c>%APPDATA%\JeekTools\Agents\</c>), storing one JSON file per agent provider
/// (<c>&lt;id&gt;.json</c>) so configurations can be cleanly shared across apps and synced
/// across multiple devices without single-file merge conflicts.
/// </summary>
public static class SharedAgentConfigStore
{
    /// <summary>Optional environment variable overriding the shared agents directory path.</summary>
    public const string DirectoryEnvironmentVariable = "JEEKTOOLS_AGENTS_DIR";

    public const string SharedFolderName = "JeekTools";
    public const string AgentsFolderName = "Agents";

    /// <summary>
    /// Shared config directory: <c>%JEEKTOOLS_AGENTS_DIR%</c> when set, otherwise
    /// <c>%APPDATA%\JeekTools\Agents</c> (or the platform's ApplicationData equivalent).
    /// </summary>
    public static string DefaultDirectory
    {
        get
        {
            var overrideDir = Environment.GetEnvironmentVariable(DirectoryEnvironmentVariable);
            if (!string.IsNullOrWhiteSpace(overrideDir))
                return Path.GetFullPath(overrideDir.Trim());

            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrWhiteSpace(appData))
                appData = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(appData, SharedFolderName, AgentsFolderName);
        }
    }

    /// <summary>Opens a cross-process-safe per-agent directory store (defaults to <see cref="DefaultDirectory"/>).</summary>
    public static DirectoryAgentConfigStore Open(string? directoryPath = null) =>
        new(string.IsNullOrWhiteSpace(directoryPath) ? DefaultDirectory : directoryPath);

    /// <summary>Returns a lightweight metadata stamp over the shared directory for change detection.</summary>
    public static string GetDefaultStamp() => Open().GetStamp();
}
