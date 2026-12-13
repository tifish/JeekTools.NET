namespace JeekTools.Mcp;

public sealed class McpAdapterInstaller(McpApplicationIdentity identity)
{
    private readonly McpAdapterRegistry _registry = new(identity);
    private string AdapterPath => identity.AdapterPath;

    public McpRegisteredInstance RegisterCurrentInstance(bool debug, string workspaceRoot)
    {
        var source = Path.Combine(AppContext.BaseDirectory, identity.AdapterFileName);
        if (!EnsureAdapterInstalled(source, allowUpdate: true))
            throw new IOException($"Could not install the fixed {identity.DisplayName} MCP adapter.");

        var app = Environment.ProcessPath ?? throw new InvalidOperationException("Executable path unavailable.");
        var id = debug ? McpApplicationIdentity.InstanceId(AppContext.BaseDirectory) : "release";
        var pipe = identity.PipeName(id);
        var instance = new McpRegisteredInstance(id, app, pipe, pipe, debug, workspaceRoot);
        _registry.WriteInstance(instance);
        return instance;
    }

    public bool IsCurrentInstanceRegistered(string instanceId)
    {
        var pipe = identity.PipeName(instanceId);
        return File.Exists(AdapterPath)
            && _registry.TryReadInstance(instanceId, out var registered)
            && string.Equals(registered.AppPath, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)
            && registered.ProductPipeName == pipe && registered.DebugPipeName == pipe;
    }

    /// <summary>
    /// Installs the adapter built next to the app into the stable per-user path that agents
    /// launch. When <paramref name="allowUpdate"/> is true, refreshes the fixed copy whenever
    /// size or timestamp differs (falling back to the existing file if locked). Agents must
    /// use this fixed path (or the worktree debug launcher that invokes it), not the
    /// side-by-side copy under the build output.
    /// </summary>
    public bool EnsureAdapterInstalled(string sourcePath, bool allowUpdate)
    {
        sourcePath = Path.GetFullPath(sourcePath);
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException($"The {identity.DisplayName} MCP adapter was not published.", sourcePath);

        Directory.CreateDirectory(Path.GetDirectoryName(AdapterPath)!);
        using var mutex = new Mutex(false, identity.InstallMutexName);
        var lockTaken = false;
        try
        {
            try
            {
                lockTaken = mutex.WaitOne(TimeSpan.FromSeconds(10));
            }
            catch (AbandonedMutexException)
            {
                lockTaken = true;
            }
            if (!lockTaken)
                return File.Exists(AdapterPath);

            if (File.Exists(AdapterPath)
                && (!allowUpdate || HaveSameFileMetadata(sourcePath, AdapterPath)))
            {
                return true;
            }

            var temporary = AdapterPath + "." + Environment.ProcessId + ".new";
            try
            {
                File.Copy(sourcePath, temporary, overwrite: true);
                File.Move(temporary, AdapterPath, overwrite: true);
                return true;
            }
            catch (Exception ex) when (
                ex is IOException or UnauthorizedAccessException
                && File.Exists(AdapterPath))
            {
                // An agent may currently be running the fixed executable. It is a protocol-
                // agnostic pipe forwarder, so retaining the installed copy is safe.
                return true;
            }
            finally
            {
                try
                {
                    if (File.Exists(temporary))
                        File.Delete(temporary);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Best-effort cleanup after a locked replacement.
                }
            }
        }
        finally
        {
            if (lockTaken)
                mutex.ReleaseMutex();
        }
    }

    /// <summary>
    /// Determines whether an installed adapter is current using only file size and UTC
    /// modification time. File contents are deliberately not read.
    /// </summary>
    public static bool HaveSameFileMetadata(string first, string second)
    {
        var a = new FileInfo(first);
        var b = new FileInfo(second);
        return a.Length == b.Length
               && a.LastWriteTimeUtc == b.LastWriteTimeUtc;
    }
}
