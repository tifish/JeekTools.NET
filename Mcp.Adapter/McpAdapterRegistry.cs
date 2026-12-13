using System.Security;
using Microsoft.Win32;

namespace JeekTools.Mcp;

/// <summary>
/// One application instance that the fixed per-user MCP adapter can route to.
/// Release uses the stable <c>release</c> key; every Debug worktree uses its path-derived id.
/// </summary>
public sealed record McpRegisteredInstance(
    string InstanceId,
    string AppPath,
    string ProductPipeName,
    string DebugPipeName,
    bool IsDebugBuild,
    string WorkspaceRoot);

/// <summary>
/// Fixed adapter location and per-instance registry shared by the GUI and the stdio adapter.
/// The adapter executable is stable, while these entries point it at the current Release install
/// or a specific Debug worktree.
/// </summary>
public sealed class McpAdapterRegistry(McpApplicationIdentity identity)
{
    public void WriteInstance(McpRegisteredInstance instance)
    {
        ValidateInstanceId(instance.InstanceId);
        using var key = Registry.CurrentUser.CreateSubKey(
            $@"{identity.RegistryBasePath}\{instance.InstanceId}",
            writable: true)
            ?? throw new InvalidOperationException("Could not open the MCP instance registry key.");

        key.SetValue("AppPath", Path.GetFullPath(instance.AppPath), RegistryValueKind.String);
        key.SetValue("ProductPipeName", instance.ProductPipeName, RegistryValueKind.String);
        key.SetValue("DebugPipeName", instance.DebugPipeName, RegistryValueKind.String);
        key.SetValue("Build", instance.IsDebugBuild ? "Debug" : "Release", RegistryValueKind.String);
        key.SetValue("WorkspaceRoot", Path.GetFullPath(instance.WorkspaceRoot), RegistryValueKind.String);
        key.SetValue("UpdatedUtc", DateTime.UtcNow.ToString("O"), RegistryValueKind.String);
    }

    public bool TryReadInstance(string? instanceId, out McpRegisteredInstance instance)
    {
        instanceId = string.IsNullOrWhiteSpace(instanceId) ? "release" : instanceId.Trim();
        instance = null!;
        if (!IsValidInstanceId(instanceId))
            return false;

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                $@"{identity.RegistryBasePath}\{instanceId}",
                writable: false);
            if (key is null)
                return false;

            var appPath = key.GetValue("AppPath") as string ?? "";
            var productPipe = key.GetValue("ProductPipeName") as string ?? "";
            var debugPipe = key.GetValue("DebugPipeName") as string ?? "";
            var build = key.GetValue("Build") as string ?? "";
            var workspace = key.GetValue("WorkspaceRoot") as string ?? "";
            if (!Path.IsPathFullyQualified(appPath)
                || !File.Exists(appPath)
                || productPipe.Length == 0)
            {
                return false;
            }

            var isDebug = build.Equals("Debug", StringComparison.OrdinalIgnoreCase);
            if (isDebug == instanceId.Equals("release", StringComparison.OrdinalIgnoreCase))
                return false;
            if (isDebug
                && !string.Equals(
                    McpApplicationIdentity.InstanceId(Path.GetDirectoryName(appPath)!),
                    instanceId,
                    StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            instance = new McpRegisteredInstance(
                instanceId,
                Path.GetFullPath(appPath),
                productPipe,
                debugPipe,
                isDebug,
                workspace.Length == 0
                    ? Path.GetDirectoryName(appPath)!
                    : Path.GetFullPath(workspace));
            return true;
        }
        catch (Exception ex) when (
            ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            return false;
        }
    }

    private static void ValidateInstanceId(string instanceId)
    {
        if (!IsValidInstanceId(instanceId))
            throw new ArgumentException($"Invalid MCP instance id '{instanceId}'.", nameof(instanceId));
    }

    private static bool IsValidInstanceId(string instanceId) =>
        instanceId.Equals("release", StringComparison.OrdinalIgnoreCase)
        || instanceId.Length == 12 && instanceId.All(char.IsAsciiHexDigit);
}
