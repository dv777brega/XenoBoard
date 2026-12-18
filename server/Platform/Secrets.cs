using System.Diagnostics;
using System.Text.RegularExpressions;

// No plaintext fallback when the user's credential store is unavailable.
static class Secrets
{
    static readonly Regex Pattern = new(
        @"(?i)(?:sk-[a-z0-9_-]{12,}|gh[pousr]_[a-z0-9_]{12,}|github_pat_[a-z0-9_]{10,}|AIza[a-z0-9_-]{20,}|Bearer\s+\S+|\b[\w-]*(?:token|api_key|password|secret)\s*=\s*\S+)",
        RegexOptions.NonBacktracking);
    public static string Redact(string text) => Pattern.Replace(text, "[redacted]");
    public static string? Read(string id) => Invoke("lookup", id, null);
    public static bool Store(string id, string key) => Invoke("store", id, key) != null;
    public static bool Clear(string id) => Invoke("clear", id, null) != null;

    static string? Invoke(string action, string id, string? value)
    {
        if (OperatingSystem.IsWindows()) return WinNative.Key(action,id,value);
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS"))
            || Tools.Find("secret-tool") is not string command) return null;
        var start = new ProcessStartInfo(command)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add(action);
        if (value != null) start.ArgumentList.Add("--label=XenoBoard " + id);
        foreach (var arg in new[] { "application", "xenoboard", "provider", id }) start.ArgumentList.Add(arg);
        try
        {
            using var p = Process.Start(start)!;
            var output = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (value != null) p.StandardInput.Write(value);
            p.StandardInput.Close();
            if (!p.WaitForExit(value == null ? 3000 : 15000)) { p.Kill(true); return null; }
            return p.ExitCode == 0 ? output.GetAwaiter().GetResult().Trim() : null;
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        { return null; }
    }
}
