using System.ComponentModel;
using System.Diagnostics;

namespace ClaudeUsageTray.Services;

/// <summary>
/// Runs the Claude Code CLI. TrayApplicationContext uses two of these:
/// <list type="bullet">
/// <item>hidden, "claude auth status", for automatic recovery: no window at all. When Claude Code's access token has
/// expired the CLI renews it with its own refresh token (and rewrites ~/.claude/.credentials.json) before printing
/// the status, then exits within a second or two. It never prompts and never installs anything. The renewal is done
/// by Claude Code itself, so this app still never touches the refresh token.</item>
/// <item>hidden, "claude auth login --claudeai", for "Sign in": Claude Code opens the sign-in page in the browser and
/// writes the new login when the user finishes there, so no window is needed. If it cannot finish that way (it ends
/// without a login, or runs past SignInTimeout) the tray falls back to the visible window below.</item>
/// <item>visible, a PowerShell window running "claude auth login --claudeai": the fallback, where any prompt (e.g.
/// pasting a code) is answered by the user.</item>
/// </list>
/// </summary>
public sealed class ClaudeCodeLauncher(string? arguments = null, string? workingDirectory = null, Func<string?>? resolve = null,
    bool hidden = false, TimeSpan? hiddenTimeout = null) : IDisposable
{
    /// <summary>A hidden run that is still going after this long is stuck (e.g. waiting for input nobody can see): stop it.</summary>
    public static readonly TimeSpan HiddenTimeout = TimeSpan.FromSeconds(60);

    /// <summary>How long a hidden sign-in may wait for the user to finish in the browser before the visible fallback.</summary>
    public static readonly TimeSpan SignInTimeout = TimeSpan.FromMinutes(3);

    public const string SignInArguments = "auth login --claudeai";

    private readonly TimeSpan _hiddenTimeout = hiddenTimeout ?? HiddenTimeout;

    private readonly string _workingDirectory = workingDirectory ??
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private readonly Func<string?> _resolve = resolve ?? FindClaude;

    private Process? _process;

    /// <summary>True while the process we started is still running (we never start a second one on top of it).</summary>
    public bool IsRunning
    {
        get
        {
            if (_process is null) return false;
            try
            {
                if (!_process.HasExited)
                {
                    if (!hidden || DateTime.Now - _process.StartTime < _hiddenTimeout) return true;
                    _process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
            {
                // process handle no longer valid (or already gone while stopping it); treat as not running
            }
            _process.Dispose();
            _process = null;
            return false;
        }
    }

    /// <summary>Whether the Claude Code CLI can be found on this PC (PATH or its usual install folders).</summary>
    public bool IsAvailable => _resolve() is not null;

    public const string NotInstalledMessage =
        "The Claude Code command-line tool (claude) was not found on this PC, so the login cannot be refreshed " +
        "automatically. Open Claude Code (or the Claude app) once and the usage will reconnect by itself.";

    /// <summary>Starts the CLI (hidden, or in its own console window). Returns an error message on failure instead of throwing.</summary>
    public (bool Started, string? Error) Launch()
    {
        if (IsRunning) return (false, "Claude Code is already open.");

        // a full path, never a bare name: avoids running whatever "claude" happens to sit in the current folder
        if (_resolve() is not { } path) return (false, NotInstalledMessage);

        try
        {
            var info = hidden
                ? new ProcessStartInfo
                {
                    FileName = path,
                    UseShellExecute = false,
                    CreateNoWindow = true, // no console window flashes up
                    RedirectStandardInput = true, // closed right away: a prompt can never wait for input
                    WorkingDirectory = _workingDirectory,
                }
                : new ProcessStartInfo
                {
                    FileName = path,
                    UseShellExecute = true, // opens a real console window, exactly like the user typing the command themselves
                    WorkingDirectory = _workingDirectory,
                };
            if (!string.IsNullOrEmpty(arguments)) info.Arguments = arguments;
            var process = Process.Start(info);
            if (process is null) return (false, "Could not start Claude Code.");
            if (hidden) process.StandardInput.Close();
            _process = process;
            return (true, null);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            return (false, $"Could not start '{path}'.");
        }
    }

    /// <summary>PowerShell arguments that keep the window open and run the subscription login (single quotes doubled).</summary>
    public static string PowerShellLoginArguments(string claudePath) =>
        $"-NoExit -Command \"& '{claudePath.Replace("'", "''")}' {SignInArguments}\"";

    /// <summary>The windowless "Sign in" launcher: Claude Code takes the user to the browser by itself.</summary>
    public static ClaudeCodeLauncher ForHiddenSignIn() =>
        new(arguments: SignInArguments, hidden: true, hiddenTimeout: SignInTimeout);

    /// <summary>The visible fallback sign-in launcher, built at click time so a freshly installed claude is found.</summary>
    public static ClaudeCodeLauncher ForSignIn() => FindClaude() is { } claude
        ? new ClaudeCodeLauncher(arguments: PowerShellLoginArguments(claude),
            resolve: () => Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        : new ClaudeCodeLauncher(resolve: () => null);

    public static string? FindClaude() => Resolve(
        Environment.GetEnvironmentVariable("PATH"),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        File.Exists);

    /// <summary>PATH first (as a terminal would), then the native installer's and npm's default folders.</summary>
    public static string? Resolve(string? pathVariable, string userProfile, string appData, Func<string, bool> exists)
    {
        string[] names = ["claude.exe", "claude.cmd"];
        var folders = (pathVariable ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(Path.IsPathFullyQualified)
            .Append(Path.Combine(userProfile, ".local", "bin"))
            .Append(Path.Combine(appData, "npm"));

        foreach (var folder in folders)
            foreach (var name in names)
            {
                var candidate = Path.Combine(folder, name);
                if (exists(candidate)) return candidate;
            }
        return null;
    }

    /// <summary>Ends the process we started, if it is still running (e.g. the user gave up on the browser sign-in).</summary>
    public void Stop()
    {
        try
        {
            if (_process is { HasExited: false } process) process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // already gone
        }
    }

    public void Dispose() => _process?.Dispose();
}
