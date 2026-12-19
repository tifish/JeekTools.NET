using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Utf8StringInterpolation;
using ZLogger;
using ZLogger.Providers;

namespace JeekTools;

/// <summary>
///     Usage:
///     private static readonly ILogger Log = LogManager.CreateLogger(nameof(ClassName));
///     Log.ZLogInformation($"Count: {count}");
/// </summary>
public static partial class LogManager
{
    private static ILoggerFactory? _factory;
    private static int _generation;
    private static readonly Lock FactoryLock = new();
    private static readonly Lock AliasUpdateLock = new();

    public static ILogger CreateLogger<T>() => CreateLogger(typeof(T).FullName ?? typeof(T).Name);

    public static ILogger CreateLogger(string categoryName)
    {
        lock (FactoryLock)
        {
            if (_factory == null)
                EnableLoggingCore();
        }

        return new ReloadableLogger(categoryName);
    }

    public static LogLevel MinimumLevel { get; set; } = LogLevel.Information;
    public static bool ToConsole { get; set; }
    public static bool ToFile { get; set; } = true;
    public static TimeSpan RetainFileLimit { get; set; } = TimeSpan.FromDays(7);
    public static string LogsDirectory { get; set; } = "Logs";
    public static RollingInterval RollingInterval { get; set; } = RollingInterval.Day;

    /// <summary>
    ///     是否让本进程接管 Logs/AppName.log 这个"当前日志"别名。
    ///     短生命周期的命令进程应设为 false：它们跑几百毫秒就退出，
    ///     却会把别名从常驻进程那里抢过来，让"当前日志"只剩那几行。
    ///     必须在第一次写日志之前设置。
    /// </summary>
    public static bool UpdateCurrentLogAlias { get; set; } = true;

    // Big log file is easy to search and analyze.
    // VSCode will disable highlight when file bigger than 1024 MB, so set it to 1000 MB.
    public static int RollingSizeKB { get; set; } = 1000 * 1024;

    public static void EnableLogging()
    {
        lock (FactoryLock)
        {
            EnableLoggingCore();
        }
    }

    private static void EnableLoggingCore()
    {
        var oldFactory = _factory;

        _factory = LoggerFactory.Create(logging =>
        {
            logging.SetMinimumLevel(MinimumLevel);

            if (ToConsole)
                logging.AddZLoggerConsole(UsePlainText);

            if (ToFile)
            {
                var appName = Assembly.GetEntryAssembly()?.GetName().Name;
                if (string.IsNullOrEmpty(appName))
                    appName = Path.GetFileNameWithoutExtension(Environment.ProcessPath);
                if (string.IsNullOrEmpty(appName))
                    appName = "Unknown";

                var logsDir = Path.Combine(AppPaths.ProgramDir, LogsDirectory);
                Directory.CreateDirectory(logsDir);
                var currentAliasPath = Path.Join(logsDir, $"{appName}.log");
                var retainLimit = RetainFileLimit;

                PurgeExpiredLogs(logsDir, appName, retainLimit);

                logging.AddZLoggerRollingFile(options =>
                {
                    options.FilePathSelector = (timestamp, sequenceNumber) =>
                    {
                        var rollingPath = Path.Join(
                            logsDir,
                            $"{appName}_{timestamp.ToLocalTime():yyyy-MM-dd_HH-mm-ss}_{sequenceNumber}.log"
                        );
                        CurrentRollingLogFile = rollingPath;

                        if (UpdateCurrentLogAlias)
                        {
                            CurrentLogFile = currentAliasPath;
                            TryUpdateCurrentLogAlias(currentAliasPath, rollingPath);
                        }
                        else
                        {
                            CurrentLogFile = rollingPath;
                        }

                        // Periodically clean up old rolling logs during long-running sessions too.
                        _ = Task.Run(() => PurgeExpiredLogs(logsDir, appName, retainLimit));

                        return rollingPath;
                    };
                    options.RollingInterval = RollingInterval;
                    options.RollingSizeKB = RollingSizeKB;
                    UsePlainText(options);
                });
            }

            void UsePlainText(ZLoggerOptions options)
            {
                options.UsePlainTextFormatter(formatter =>
                {
                    formatter.SetPrefixFormatter(
                        $"{0} [{1:short}] [{2}] ",
                        (in MessageTemplate template, in LogInfo info) =>
                            template.Format(info.Timestamp, info.LogLevel, info.Category)
                    );
                    formatter.SetExceptionFormatter(
                        (writer, ex) =>
                            Utf8String.Format(
                                writer,
                                $"\n{ex.GetType().Name}: {ex.Message}\n{ex.StackTrace ?? ""}"
                            )
                    );
                });
            }
        });

        Interlocked.Increment(ref _generation);
        oldFactory?.Dispose();
    }

    /// <summary>
    ///     释放日志工厂，把异步缓冲的日志刷进文件。
    ///     短生命周期的命令进程退出前必须调用，否则日志会丢失。
    /// </summary>
    public static void Shutdown()
    {
        lock (FactoryLock)
        {
            var oldFactory = _factory;
            _factory = null;
            Interlocked.Increment(ref _generation);
            oldFactory?.Dispose();
        }
    }

    public static void DisableLogging()
    {
        lock (FactoryLock)
        {
            var oldFactory = _factory;
            _factory = LoggerFactory.Create(logging => logging.ClearProviders());
            Interlocked.Increment(ref _generation);
            oldFactory?.Dispose();
        }
    }

    /// <summary>
    /// A stable file path without timestamp suffix, e.g. Logs/AppName.log.
    /// It points to the current rolling log file (via hardlink best-effort on Windows).
    /// </summary>
    public static string CurrentLogFile { get; private set; } = "";

    /// <summary>
    /// The actual rolling log file path with timestamp suffix, e.g. Logs/AppName_yyyy-MM-dd_HH-mm-ss_0.log.
    /// </summary>
    public static string CurrentRollingLogFile { get; private set; } = "";

    private static ILogger ResolveInner(string categoryName, ref int cachedGeneration, ref ILogger? cachedLogger)
    {
        var currentGen = Volatile.Read(ref _generation);
        if (cachedLogger is not null && cachedGeneration == currentGen)
            return cachedLogger;

        lock (FactoryLock)
        {
            if (_factory is null)
                EnableLoggingCore();

            cachedGeneration = Volatile.Read(ref _generation);
            cachedLogger = _factory!.CreateLogger(categoryName);
            return cachedLogger;
        }
    }

    private sealed class ReloadableLogger(string categoryName) : ILogger
    {
        private int _cachedGeneration = -1;
        private ILogger? _inner;

        private ILogger Current => ResolveInner(categoryName, ref _cachedGeneration, ref _inner);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull =>
            Current.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => Current.IsEnabled(logLevel);

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Current.Log(logLevel, eventId, state, exception, formatter);
    }

    private static void PurgeExpiredLogs(string logsDir, string appName, TimeSpan retainLimit)
    {
        try
        {
            if (!Directory.Exists(logsDir))
                return;

            var now = DateTime.Now;
            foreach (var file in Directory.EnumerateFiles(logsDir, $"{appName}_*.log"))
            {
                if (string.Equals(file, CurrentRollingLogFile, StringComparison.OrdinalIgnoreCase))
                    continue;
                var fileTime = File.GetLastWriteTime(file);
                if (now - fileTime > retainLimit)
                    TryDeleteFileBestEffort(file);
            }
        }
        catch
        {
            // Never let log cleanup break logging.
        }
    }

    private static void TryUpdateCurrentLogAlias(string aliasPath, string targetPath)
    {
        if (!OperatingSystem.IsWindows())
            return;

        try
        {
            _ = Task.Run(async () =>
            {
                for (var i = 0; i < 50; i++)
                {
                    if (File.Exists(targetPath))
                    {
                        lock (AliasUpdateLock)
                        {
                            TryDeleteFileBestEffort(aliasPath);
                            if (CreateHardLink(aliasPath, targetPath, IntPtr.Zero))
                                return;
                        }
                    }

                    await Task.Delay(100).ConfigureAwait(false);
                }
            });
        }
        catch
        {
            // Never let alias maintenance break logging.
        }
    }

    private static void TryDeleteFileBestEffort(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // ignored
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLink(
        string lpFileName,
        string lpExistingFileName,
        IntPtr lpSecurityAttributes
    );
}
