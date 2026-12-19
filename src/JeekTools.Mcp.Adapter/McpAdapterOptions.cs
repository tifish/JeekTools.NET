using System.Text.Json.Nodes;

namespace JeekTools.Mcp;

public sealed record McpAdapterOptions(
    McpApplicationIdentity Identity,
    Func<JsonArray> ToolListProvider,
    IReadOnlyList<string> PipeNames,
    bool AutoLaunch,
    string AppPath)
{
    public Action<JsonObject>? ApplyDefaultArguments { get; init; }
    public Action<string>? Launcher { get; init; }

    internal string DescribePipes() =>
        string.Join(" or ", PipeNames.Select(name => $@"\\.\pipe\{name}"));

    /// <summary>Return true from parseOption to consume a host-specific option and its value.</summary>
    public static McpAdapterOptions Parse(string[] args, McpApplicationIdentity identity,
        Func<JsonArray> toolListProvider, Func<string, string, bool>? parseOption = null)
    {
        var surface = "product";
        string? pipe = null;
        string? instance = null;
        string? appPath = null;
        bool? launch = null;

        for (var i = 0; i < args.Length; i++)
        {
            var option = args[i];
            string RequiredValue()
            {
                if (++i >= args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException($"Missing value for {option}.");
                return args[i];
            }

            switch (option)
            {
                case "--surface": surface = RequiredValue(); break;
                case "--pipe": pipe = RequiredValue(); break;
                case "--instance": instance = RequiredValue().Trim(); break;
                case "--app": appPath = RequiredValue(); break;
                case "--launch": launch = true; break;
                case "--no-launch": launch = false; break;
                default:
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)
                        && parseOption?.Invoke(option, args[i + 1]) == true)
                        i++;
                    break;
            }
        }

        var baseDirectory = AppContext.BaseDirectory;
        var sideBySideAppPath = Path.Combine(baseDirectory, identity.ApplicationFileName);
        var isSideBySide = File.Exists(sideBySideAppPath);

        // Explicit --app pins a worktree/install even when this process is the fixed per-user
        // adapter (not side-by-side). Instance id is always derived from the app directory.
        string? appInstance = null;
        if (appPath is not null)
        {
            appPath = Path.GetFullPath(appPath);
            var directory = Path.GetDirectoryName(appPath) ?? throw new ArgumentException("Invalid --app path.");
            appInstance = McpApplicationIdentity.InstanceId(directory);
            if (instance is not null && !instance.Equals(appInstance, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("--instance conflicts with --app.");
        }

        var routeInstance = instance ?? appInstance
            ?? (isSideBySide ? McpApplicationIdentity.InstanceId(baseDirectory) : "release");
        var explicitlyRouted = instance is not null || appInstance is not null;
        if (explicitlyRouted && pipe?.Equals(identity.PipeBaseName, StringComparison.OrdinalIgnoreCase) == true
            && !routeInstance.Equals("release", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("A pinned Debug route cannot use the Release pipe.");

        McpRegisteredInstance? registered = null;
        if (!isSideBySide
            && new McpAdapterRegistry(identity).TryReadInstance(routeInstance, out var resolved))
        {
            registered = resolved;
        }

        appPath ??= registered?.AppPath ?? sideBySideAppPath;

        // A fixed adapter uses the exact registered pipe. A side-by-side development adapter can
        // derive its Debug id, but still tries the bare Release pipe as a compatibility fallback.
        List<string> pipes;
        if (pipe is { Length: > 0 })
        {
            pipes = [pipe];
        }
        else if (registered is not null)
        {
            var registeredPipe = surface.Equals("debug", StringComparison.OrdinalIgnoreCase)
                ? registered.DebugPipeName
                : registered.ProductPipeName;
            var unsafeRoute = registered.IsDebugBuild
                && registeredPipe.Equals(identity.PipeBaseName, StringComparison.OrdinalIgnoreCase);
            pipes = [registeredPipe.Length == 0 || unsafeRoute ? identity.PipeName(routeInstance) : registeredPipe];
        }
        else
        {
            var derived = identity.PipeName(routeInstance);
            var bare = identity.PipeName(null);
            // An explicitly routed or fixed adapter must never fall back to Release: if a Debug
            // worktree is offline, reaching the user's installed instance would be dangerous.
            var strictRoute = explicitlyRouted || !isSideBySide;
            pipes = derived == bare || strictRoute ? [derived] : [derived, bare];
        }

        // Debug worktrees are driven by a developer who already has the app open; only the
        // product surface starts it on demand.
        launch ??= !surface.Equals("debug", StringComparison.OrdinalIgnoreCase);

        return new McpAdapterOptions(identity, toolListProvider, pipes, launch.Value, appPath);
    }
}
