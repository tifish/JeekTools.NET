using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

[assembly: SupportedOSPlatform("windows")]

namespace JeekTools.Mcp;

public sealed record McpApplicationIdentity(string ApplicationId, string DisplayName, string ServerName)
{
    public string PipeBaseName { get; init; } = ApplicationId + ".Mcp";
    public string ApplicationFileName { get; init; } = ApplicationId + ".exe";
    public string AdapterFileName { get; init; } = ApplicationId + "Mcp.exe";
    public string LocalDataDirectory { get; init; } = ApplicationId;
    public string RegistryBasePath { get; init; } = $@"Software\{ApplicationId}\Mcp\Instances";
    public string InstallMutexName { get; init; } = ApplicationId + ".McpAdapter.Install";

    public string AdapterPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        LocalDataDirectory, "Mcp", AdapterFileName);

    public string PipeName(string? instanceId) =>
        string.IsNullOrWhiteSpace(instanceId) || instanceId.Trim().Equals("release", StringComparison.OrdinalIgnoreCase)
            ? PipeBaseName
            : $"{PipeBaseName}.{instanceId.Trim()}";

    public static string InstanceId(string executableDirectory)
    {
        var normalized = Path.GetFullPath(executableDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToUpperInvariant();
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..12];
    }
}
