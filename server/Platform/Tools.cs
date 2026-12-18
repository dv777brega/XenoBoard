using System.Diagnostics;

static class Tools
{
    public static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    static readonly string Local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public static readonly string Data = Environment.GetEnvironmentVariable("XENO_DATA_DIR") is {Length:>0} path
        ? Path.GetFullPath(path) : OperatingSystem.IsWindows() ? Path.Combine(Local,"XenoBoard")
        : Path.Combine(Environment.GetEnvironmentVariable("XDG_DATA_HOME") is string xdg && Path.IsPathFullyQualified(xdg)
            ? xdg : Path.Combine(Home,".local","share"),"xenoboard");

    static IEnumerable<string> Folders()
    {
        foreach (var path in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            if (Path.IsPathFullyQualified(path)) yield return path;
        yield return Path.Combine(Home,".local","bin");
        if (!OperatingSystem.IsWindows()) yield break;
        yield return Path.Combine(Local,"Microsoft","WinGet","Links");
        yield return Path.Combine(Local,"Microsoft","WindowsApps");
        yield return Path.Combine(Local,"Programs","Ollama");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"Git","cmd");
    }

    public static string? Find(string name, string? configured=null)
    {
        var file = OperatingSystem.IsWindows() ? name+".exe" : name;
        IEnumerable<string> paths = configured!=null ? [configured] : Folders().Select(dir=>Path.Combine(dir,file));
        foreach (var path in paths)
        {
            if (!Path.IsPathFullyQualified(path) || path.Any(char.IsControl) || !File.Exists(path)) continue;
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    // Never pass user arguments to batch wrappers or a command interpreter.
                    if (!path.EndsWith(".exe",StringComparison.OrdinalIgnoreCase) || path.StartsWith(@"\\")) continue;
                }
                else
                {
                    var mode = File.GetUnixFileMode(path);
                    if ((mode & (UnixFileMode.OtherWrite | UnixFileMode.GroupWrite)) != 0 ||
                        (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0) continue;
                }
                return Path.GetFullPath(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {}
        }
        return null;
    }

    public static readonly string? Setsid = OperatingSystem.IsLinux() ? Find("setsid") : null;
    public static readonly string? Bubblewrap = OperatingSystem.IsLinux() ? Find("bwrap") : null;
    public static string Git => Find("git") ?? throw new FileNotFoundException("Install Git to use worktrees.");
    public static string DisableGitHooks => OperatingSystem.IsWindows() ? "core.hooksPath=NUL" : "core.hooksPath=/dev/null";

    public static void WindowsEnvironment(ProcessStartInfo start, string? isolatedHome=null)
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (var key in new[]{"SystemRoot","WINDIR","COMSPEC","PATHEXT","TEMP","TMP","USERPROFILE","APPDATA","LOCALAPPDATA","USERNAME"})
            if (Environment.GetEnvironmentVariable(key) is string value) start.Environment[key]=value;
        if (isolatedHome!=null)
            foreach (var key in new[]{"USERPROFILE","APPDATA","LOCALAPPDATA","TEMP","TMP"}) start.Environment[key]=isolatedHome;
    }

    public static bool OpenTerminal(string binary, params string[] args)
    {
        var start = new ProcessStartInfo(binary) {UseShellExecute=OperatingSystem.IsWindows(),WorkingDirectory=Home};
        if (!OperatingSystem.IsWindows())
        {
            var terminal = Find("konsole") ?? Find("gnome-terminal") ?? Find("x-terminal-emulator") ?? Find("xterm");
            if (terminal==null) return false;
            start.FileName=terminal;
            start.ArgumentList.Add(Path.GetFileName(terminal)=="gnome-terminal" ? "--" : "-e");
            start.ArgumentList.Add(binary);
        }
        foreach (var arg in args) start.ArgumentList.Add(arg);
        try { using var process=Process.Start(start); return true; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }
}
