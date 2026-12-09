using System.Diagnostics;

namespace JeekTools;

public class GitRepository
{
    private const string ExePath = "git.exe";
    private static readonly TimeSpan QuickCommandTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LocalCommandTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan NetworkCommandTimeout = TimeSpan.FromMinutes(5);

    // ssh 默认没有任何连接超时，远端主机不可达时 git 会一直挂着，只能等命令超时被强杀。
    // 显式给 ssh 加上连接超时和保活，让不可达的远端在十几秒内失败。
    // 已有的 http.lowSpeedLimit/lowSpeedTime 只对 HTTP 传输生效，管不到 ssh。
    private const string DefaultSshCommand =
        "ssh -o ConnectTimeout=10 -o ServerAliveInterval=15 -o ServerAliveCountMax=4 -o BatchMode=yes";

    private readonly SemaphoreSlim _commandLock = new(1, 1);

    public string RootPath { get; }

    public GitRepository(string rootPath)
    {
        RootPath = rootPath;
    }

    public string LastOutput { get; private set; } = "";
    public string LastError { get; private set; } = "";

    /// <summary>
    /// 最近一次命令的退出代码；进程没能启动、超时或被取消时为 -1。
    /// </summary>
    public int LastExitCode { get; private set; } = -1;

    /// <summary>
    /// 最近一次命令的失败是否属于“连不上远端”：网络类错误，或联网命令整体超时被强杀。
    /// 用于跳过同一台远端主机上的其它库，避免每个库都白等一遍超时。
    /// </summary>
    public bool LastErrorIsRemoteUnreachable { get; private set; }

    public async Task<bool> RunGitCommand(
        string arguments,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default,
        int retryCount = 0,
        bool isNetworkCommand = false
    )
    {
        try
        {
            await _commandLock.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            LastError = "Git 操作已取消。";
            LastExitCode = -1;
            LastErrorIsRemoteUnreachable = false;
            return false;
        }

        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var success = await RunGitCommandOnce(
                    arguments,
                    timeout ?? LocalCommandTimeout,
                    cancellationToken,
                    isNetworkCommand
                );
                if (success || attempt >= retryCount || !IsTransientNetworkError(LastError))
                    return success;

                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            LastError = "Git 操作已取消。";
            LastExitCode = -1;
            LastErrorIsRemoteUnreachable = false;
            return false;
        }
        finally
        {
            _commandLock.Release();
        }
    }

    private async Task<bool> RunGitCommandOnce(
        string arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        bool isNetworkCommand
    )
    {
        LastOutput = "";
        LastError = "";
        LastExitCode = -1;
        LastErrorIsRemoteUnreachable = false;

        var startInfo = new ProcessStartInfo
        {
            FileName = ExePath,
            Arguments = arguments,
            WorkingDirectory = RootPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            EnvironmentVariables =
            {
                ["GIT_TERMINAL_PROMPT"] = "0",
                ["GCM_INTERACTIVE"] = "Never",
                ["SSH_ASKPASS_REQUIRE"] = "never",
            },
        };

        // 外部已经配置了 GIT_SSH_COMMAND 时以外部为准，不覆盖用户自己的 ssh 设置。
        if (!startInfo.EnvironmentVariables.ContainsKey("GIT_SSH_COMMAND"))
            startInfo.EnvironmentVariables["GIT_SSH_COMMAND"] = DefaultSshCommand;

        using var process = new Process { StartInfo = startInfo };

        try
        {
            if (!process.Start())
            {
                LastError = $"无法启动 {ExePath}。";
                return false;
            }
        }
        catch (Exception ex)
        {
            LastError = $"无法启动 {ExePath}：{ex.Message}";
            return false;
        }

        // 必须在等待进程退出前持续读取两个重定向管道，否则大量输出会填满管道并造成死锁。
        var outputTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var errorTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeoutCts.Token
        );

        try
        {
            await process.WaitForExitAsync(linkedCts.Token);
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            await WaitForExitAfterKill(process);
            LastOutput = await ReadCompletedOutput(outputTask);
            var commandError = await ReadCompletedOutput(errorTask);

            if (cancellationToken.IsCancellationRequested)
            {
                LastError = JoinError("Git 操作已取消。", commandError);
            }
            else
            {
                LastError = JoinError(
                    $"Git 命令执行超过 {FormatTimeout(timeout)}，已终止进程。",
                    commandError
                );
                // 联网命令整体超时，基本都是远端连不上，按不可达处理。
                LastErrorIsRemoteUnreachable = isNetworkCommand;
            }

            return false;
        }

        LastOutput = await outputTask;
        var standardError = await errorTask;
        LastExitCode = process.ExitCode;

        if (process.ExitCode == 0)
            return true;

        LastError = string.IsNullOrWhiteSpace(standardError)
            ? LastOutput.Trim()
            : standardError.Trim();
        if (string.IsNullOrWhiteSpace(LastError))
            LastError = $"Git 命令失败，退出代码：{process.ExitCode}。";
        LastErrorIsRemoteUnreachable = isNetworkCommand && IsRemoteUnreachableError(LastError);
        return false;
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(true);
        }
        catch
        {
            // 进程可能恰好已经退出，后续仍会尝试回收输出。
        }
    }

    private static async Task WaitForExitAfterKill(Process process)
    {
        try
        {
            using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await process.WaitForExitAsync(waitCts.Token);
        }
        catch
        {
            // 终止失败时不能让清理流程再次无限等待。
        }
    }

    private static async Task<string> ReadCompletedOutput(Task<string> outputTask)
    {
        try
        {
            return await outputTask.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch
        {
            return "";
        }
    }

    private static string JoinError(string message, string commandError)
    {
        commandError = commandError.Trim();
        return string.IsNullOrEmpty(commandError) ? message : $"{message}{Environment.NewLine}{commandError}";
    }

    private static string FormatTimeout(TimeSpan timeout)
    {
        return timeout.TotalMinutes >= 1
            ? $"{timeout.TotalMinutes:0.#} 分钟"
            : $"{timeout.TotalSeconds:0.#} 秒";
    }

    private static bool IsTransientNetworkError(string error)
    {
        string[] transientErrors =
        [
            "connection closed",
            "connection reset",
            "connection timed out",
            "could not resolve host",
            "early eof",
            "failed to connect",
            "network is unreachable",
            "remote end hung up",
            "rpc failed",
            "the requested url returned error: 5",
            "tls connection",
            "unable to access",
        ];

        return transientErrors.Any(item => error.Contains(item, StringComparison.OrdinalIgnoreCase))
            || IsRemoteUnreachableError(error);
    }

    // 连接根本建立不起来，说明远端主机本身连不上，而不是认证、仓库内容或传输中断的问题。
    // 只收连接阶段的错误：传输中途断开（connection reset 等）说明主机是通的，不能据此跳过其它库。
    private static bool IsRemoteUnreachableError(string error)
    {
        // 密钥交换前断开属于连接阶段失败；传输中途单独出现 connection reset 仍不跳过同主机。
        if (
            error.Contains("kex_exchange_identification:", StringComparison.OrdinalIgnoreCase)
            || error.Contains("ssh_exchange_identification:", StringComparison.OrdinalIgnoreCase)
        )
            return true;

        string[] unreachableErrors =
        [
            "connection refused",
            "connection timed out",
            "could not resolve host",
            "failed to connect",
            "host is unreachable",
            "network is unreachable",
            "no route to host",
            "operation timed out",
        ];

        return unreachableErrors.Any(item =>
            error.Contains(item, StringComparison.OrdinalIgnoreCase)
        );
    }

    public Task<bool> Fetch(CancellationToken cancellationToken = default)
    {
        return RunGitCommand(
            "-c http.lowSpeedLimit=1 -c http.lowSpeedTime=60 fetch --prune --recurse-submodules=on-demand --progress",
            NetworkCommandTimeout,
            cancellationToken,
            retryCount: 1,
            isNetworkCommand: true
        );
    }

    public Task<bool> Rebase(CancellationToken cancellationToken = default)
    {
        return RunGitCommand("rebase @{upstream}", LocalCommandTimeout, cancellationToken);
    }

    public Task<bool> UpdateSubmodules(CancellationToken cancellationToken = default)
    {
        return UpdateSubmodules([], cancellationToken);
    }

    /// <summary>
    /// 把子模块检出到父库记录的提交。paths 为空时更新全部子模块。
    /// </summary>
    public Task<bool> UpdateSubmodules(
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken = default
    )
    {
        var pathArguments =
            paths.Count == 0 ? "" : " -- " + string.Join(" ", paths.Select(QuoteArgument));
        return RunGitCommand(
            "-c http.lowSpeedLimit=1 -c http.lowSpeedTime=60 submodule update --init --recursive --progress"
                + pathArguments,
            NetworkCommandTimeout,
            cancellationToken,
            retryCount: 1,
            isNetworkCommand: true
        );
    }

    public async Task<bool> PullRebaseWithSubmodules(
        CancellationToken cancellationToken = default
    )
    {
        return await Fetch(cancellationToken)
            && await Rebase(cancellationToken)
            && await UpdateSubmodules(cancellationToken);
    }

    public async Task<bool> AbortRebaseIfNeeded()
    {
        var gitDirectory = await GetGitPath("rebase-merge");
        var applyDirectory = await GetGitPath("rebase-apply");
        if (
            (string.IsNullOrEmpty(gitDirectory) || !Directory.Exists(gitDirectory))
            && (string.IsNullOrEmpty(applyDirectory) || !Directory.Exists(applyDirectory))
        )
            return true;

        return await RunGitCommand("rebase --abort", LocalCommandTimeout);
    }

    public async Task<bool> HasOngoingOperation(CancellationToken cancellationToken = default)
    {
        string[] operationPaths =
        [
            "rebase-merge",
            "rebase-apply",
            "MERGE_HEAD",
            "CHERRY_PICK_HEAD",
            "REVERT_HEAD",
            "BISECT_LOG",
        ];

        foreach (var operationPath in operationPaths)
        {
            var path = await GetGitPath(operationPath, cancellationToken);
            if (!string.IsNullOrEmpty(path) && (File.Exists(path) || Directory.Exists(path)))
            {
                LastError = "仓库中存在未完成的合并、变基或其他 Git 操作，请先手动处理后再更新。";
                return true;
            }
        }

        LastError = "";
        return false;
    }

    private async Task<string> GetGitPath(
        string pathName,
        CancellationToken cancellationToken = default
    )
    {
        var success = await RunGitCommand(
            $"rev-parse --git-path {pathName}",
            QuickCommandTimeout,
            cancellationToken
        );
        if (!success)
            return "";

        var path = LastOutput.Trim();
        return Path.IsPathRooted(path) ? path : Path.GetFullPath(path, RootPath);
    }

    public Task<bool> StashSave(CancellationToken cancellationToken = default)
    {
        return RunGitCommand(
            $"stash push --include-untracked --message \"Jx3mHelperTray 自动更新 {DateTime.Now:yyyy-MM-dd HH:mm:ss}\"",
            LocalCommandTimeout,
            cancellationToken
        );
    }

    public async Task<string> GetStashId(CancellationToken cancellationToken = default)
    {
        var success = await RunGitCommand(
            "rev-parse --verify refs/stash",
            QuickCommandTimeout,
            cancellationToken
        );
        var stashId = success ? LastOutput.Trim() : "";

        // 没有 stash 是正常状态，不把 rev-parse 的退出代码 1 暴露成更新错误。
        if (!success)
            LastError = "";
        return stashId;
    }

    public async Task<bool> StashPop(
        string expectedStashId,
        CancellationToken cancellationToken = default
    )
    {
        var currentStashId = await GetStashId(cancellationToken);
        if (!string.Equals(currentStashId, expectedStashId, StringComparison.OrdinalIgnoreCase))
        {
            LastError =
                "自动更新创建的 stash 已不是最新一项。为避免恢复错误内容，已保留该 stash，请手动恢复。";
            return false;
        }

        return await RunGitCommand("stash pop --index", LocalCommandTimeout, cancellationToken);
    }

    public Task<bool> StashPop(CancellationToken cancellationToken = default)
    {
        return RunGitCommand("stash pop --index", LocalCommandTimeout, cancellationToken);
    }

    public async Task<string> GetCurrentBranch()
    {
        var result = await RunGitCommand("branch --show-current", QuickCommandTimeout);
        return result ? LastOutput.Trim() : "";
    }

    public struct GitFileStatus
    {
        public char IndexStatus = ' ';
        public char WorkingTreeStatus = ' ';
        public string Path = "";

        public GitFileStatus() { }
    }

    public Task<GitFileStatus[]> GetFilesStatus(params string[] paths)
    {
        return GetFilesStatus(CancellationToken.None, paths);
    }

    public async Task<GitFileStatus[]> GetFilesStatus(
        CancellationToken cancellationToken,
        params string[] paths
    )
    {
        var success = await RunGitCommand(
            "status --porcelain --untracked-files=all",
            QuickCommandTimeout,
            cancellationToken
        );
        if (!success)
            return [];

        return GetFilesStatusFromLastOutput();
    }

    private GitFileStatus[] GetFilesStatusFromLastOutput()
    {
        var lines = LastOutput.Split("\n").Where(line => !string.IsNullOrEmpty(line)).ToList();
        var statusList = new GitFileStatus[lines.Count];
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            ref var status = ref statusList[i];
            status.IndexStatus = line[0];
            status.WorkingTreeStatus = line[1];
            status.Path = line[3..].TrimEnd('\r');
        }

        return statusList;
    }

    /// <summary>
    /// git status --porcelain=v2 的一项。
    /// </summary>
    /// <param name="Path">相对仓库根目录的路径。</param>
    /// <param name="Xy">暂存区和工作区状态，未修改用 '.' 表示，未跟踪文件为 "??"。</param>
    /// <param name="SubmoduleState">非子模块为 "N..."；子模块为 "S" 加上 C（提交变化）、M（有已跟踪修改）、U（有未跟踪文件），没有的位置用 '.'。</param>
    /// <param name="IndexCommit">暂存区里记录的对象，对子模块来说就是父库记录的子模块提交。</param>
    public readonly record struct GitStatusEntry(
        string Path,
        string Xy,
        string SubmoduleState,
        string IndexCommit
    )
    {
        /// <summary>
        /// 子模块只是检出的提交与父库记录不同：没有暂存，子模块内也没有修改和未跟踪文件。
        /// git stash 不处理这种变化，需要单独判断。
        /// </summary>
        public bool IsSubmoduleCommitChangeOnly => Xy == ".M" && SubmoduleState == "SC..";
    }

    /// <summary>
    /// 读取包含子模块细节的工作区状态。失败返回 null，错误信息在 LastError。
    /// </summary>
    public async Task<GitStatusEntry[]?> GetStatusEntries(
        CancellationToken cancellationToken = default
    )
    {
        var success = await RunGitCommand(
            "status --porcelain=v2 -z --untracked-files=all --ignore-submodules=none",
            QuickCommandTimeout,
            cancellationToken
        );
        if (!success)
            return null;

        return ParseStatusEntries(LastOutput);
    }

    private static GitStatusEntry[] ParseStatusEntries(string output)
    {
        var entries = new List<GitStatusEntry>();
        var tokens = output.Split('\0');
        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (token.Length < 3)
                continue;

            switch (token[0])
            {
                // 1 XY sub mH mI mW hH hI path
                case '1':
                {
                    var fields = token.Split(' ', 9);
                    if (fields.Length == 9)
                        entries.Add(new(fields[8], fields[1], fields[2], fields[7]));
                    break;
                }
                // 2 XY sub mH mI mW hH hI Xscore path，后面跟一个 NUL 分隔的原路径
                case '2':
                {
                    var fields = token.Split(' ', 10);
                    if (fields.Length == 10)
                        entries.Add(new(fields[9], fields[1], fields[2], fields[7]));
                    i++;
                    break;
                }
                // u XY sub m1 m2 m3 mW h1 h2 h3 path
                case 'u':
                {
                    var fields = token.Split(' ', 11);
                    if (fields.Length == 11)
                        entries.Add(new(fields[10], fields[1], fields[2], ""));
                    break;
                }
                case '?':
                    entries.Add(new(token[2..], "??", "N...", ""));
                    break;
            }
        }

        return [.. entries];
    }

    /// <summary>
    /// 判断子模块当前检出的提交是否落后于父库记录的提交（检出提交是记录提交的祖先，或子模块本地还没有记录提交）。
    /// 返回 null 表示无法判断，错误信息在 LastError。
    /// </summary>
    public async Task<bool?> IsSubmoduleBehind(
        string submodulePath,
        string recordedCommit,
        CancellationToken cancellationToken = default
    )
    {
        var pathArgument = QuoteArgument(submodulePath);

        // 子模块本地还没有父库记录的提交，说明它从没拿到过这次更新，只可能是落后。
        if (
            !await RunGitCommand(
                $"-C {pathArgument} rev-parse --verify --quiet {recordedCommit}^{{commit}}",
                QuickCommandTimeout,
                cancellationToken
            )
        )
        {
            if (LastExitCode != 1)
                return null;

            LastError = "";
            return true;
        }

        if (
            await RunGitCommand(
                $"-C {pathArgument} merge-base --is-ancestor HEAD {recordedCommit}",
                QuickCommandTimeout,
                cancellationToken
            )
        )
            return true;

        // 退出代码 1 表示不是祖先，属于正常结果，不当作错误。
        if (LastExitCode != 1)
            return null;

        LastError = "";
        return false;
    }

    private static string QuoteArgument(string argument)
    {
        return $"\"{argument}\"";
    }

    public Task<bool> Push(CancellationToken cancellationToken = default)
    {
        return RunGitCommand(
            "-c http.lowSpeedLimit=1 -c http.lowSpeedTime=60 push --progress",
            NetworkCommandTimeout,
            cancellationToken,
            isNetworkCommand: true
        );
    }

    public async Task<string> GetRemoteUrl()
    {
        var result = await RunGitCommand("remote get-url origin", QuickCommandTimeout);
        return result ? LastOutput.Trim() : "";
    }

    public string GetRemoteUrlSync()
    {
        return AsyncHelper.RunSync(() => GetRemoteUrl());
    }
}
