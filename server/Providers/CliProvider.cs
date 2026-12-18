using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

// Resolve executables from trusted deployment configuration, never an HTTP request.
abstract class CliProvider(string id, string name, string docs, string install, string login,
    string[] capabilities, string? keyVariable = null) : IAgentProvider
{
    public string Id => id;
    public bool SupportsWorkspaceWrite => capabilities.Contains("write");
    protected virtual ProviderModel[] Models => [];
    protected virtual string? Key => keyVariable == null ? null : Secrets.Read(Id);
    protected virtual Task<(bool? Auth, bool Ready, string Message)> Authenticate(string version, string? key, CancellationToken token)
        => Task.FromResult<(bool?, bool, string)>((null, false, "Authentication could not be checked."));

    public static string? Resolve(string id)
    {
        if (id is not ("claude" or "codex" or "gemini" or "copilot" or "kimi")) return null;
        var tool = Environment.GetEnvironmentVariable("XENO_" + id.ToUpperInvariant());
        IEnumerable<string> candidates = tool != null ? [tool] :
            (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                .Where(Path.IsPathFullyQualified).Select(folder => Path.Combine(folder, id));
        foreach (var path in candidates)
        {
            if (!Path.IsPathFullyQualified(path) || path.Any(char.IsControl) || !File.Exists(path)) continue;
            try
            {
                if (!OperatingSystem.IsWindows())
                {
                    var mode = File.GetUnixFileMode(path);
                    if ((mode & (UnixFileMode.OtherWrite | UnixFileMode.GroupWrite)) != 0
                        || (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0) continue;
                }
                return Path.GetFullPath(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    Process Start(string folder, IEnumerable<string> args, string? key, bool executing, string? sandbox = null)
    {
        var command = Resolve(Id) ?? throw new FileNotFoundException();
        var group = executing && OperatingSystem.IsLinux() && File.Exists("/usr/bin/setsid");
        var info = new ProcessStartInfo(group ? "/usr/bin/setsid" : command)
        {
            WorkingDirectory = folder,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (sandbox != null) ReviewSandbox(info, folder, sandbox, command, group, key);
        else if (group) info.ArgumentList.Add(command);
        foreach (var arg in args) info.ArgumentList.Add(arg);

        // Avoid passing keys, service settings, instrumentation and other providers' environments.
        info.Environment.Clear();
        foreach (var variable in new[] { "HOME", "USER", "LANG", "LC_ALL", "XDG_RUNTIME_DIR",
            "DBUS_SESSION_BUS_ADDRESS", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME",
            "SSL_CERT_FILE", "SSL_CERT_DIR", "TZ" })
            if (Environment.GetEnvironmentVariable(variable) is { } value) info.Environment[variable] = value;
        info.Environment["PATH"] = string.Join(Path.PathSeparator,
            (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Where(Path.IsPathFullyQualified));
        if (Id == "codex" && Environment.GetEnvironmentVariable("CODEX_HOME") is { } codexHome)
            info.Environment["CODEX_HOME"] = codexHome;
        if (keyVariable != null && !string.IsNullOrWhiteSpace(key)) info.Environment[keyVariable] = key;
        info.Environment["NO_COLOR"] = "1";
        return Process.Start(info) ?? throw new IOException();
    }

    // Secondary CLIs run outside project configuration lookup, with the source mounted read-only.
    void ReviewSandbox(ProcessStartInfo info, string folder, string rules, string command, bool group, string? key)
    {
        const string bwrap = "/usr/bin/bwrap";
        if (group) info.ArgumentList.Add(bwrap);
        else info.FileName = bwrap;
        void Args(params string[] values) { foreach (var value in values) info.ArgumentList.Add(value); }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!home.StartsWith("/home/", StringComparison.Ordinal)) throw new IOException();
        Args("--die-with-parent", "--unshare-pid", "--unshare-ipc", "--ro-bind", "/", "/",
            "--proc", "/proc", "--dev", "/dev", "--tmpfs", "/home", "--tmpfs", "/tmp", "--tmpfs", "/run",
            "--dir", home, "--dir", "/tmp/work", "--ro-bind", folder, "/tmp/project",
            "--ro-bind", rules, "/tmp/rules", "--chdir", "/tmp/work");
        foreach (var part in new[] { ".local/bin", ".local/lib", ".local/share/uv", ".local/share/kimi",
            ".local/share/copilot", ".local/share/gemini", ".nvm/versions", ".npm-global" })
        {
            var path = Path.Combine(home, part);
            if (Directory.Exists(path)) Args("--ro-bind", path, path);
        }
        // Native CLI owns its config and login. No credentials are read by XenoBoard.
        var config = Path.Combine(home, "." + Id);
        if (key == null && Directory.Exists(config))
        {
            if (Directory.ResolveLinkTarget(config, false) != null || folder.StartsWith(config + "/") ||
                config.StartsWith(folder + "/") || config == folder) throw new IOException();
            Args("--bind", config, config);
        }
        Args("--", command);
    }


    static void Terminate(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    protected async Task<(int Exit, string Text)> Probe(string[] args, string? key, CancellationToken token)
    {
        using var process = Start(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), args, key, false);
        using var stop = token.Register(() => Terminate(process));
        process.StandardInput.Close();
        var text = process.StandardOutput.ReadToEndAsync(token);
        await Task.WhenAll(text, process.StandardError.BaseStream.CopyToAsync(Stream.Null, token), process.WaitForExitAsync(token));
        return (process.ExitCode, (await text).Trim());
    }

    public async Task<ProviderInfo> Inspect(CancellationToken token)
    {
        var installed = Resolve(Id) != null;
        var version = "";
        var key = Key;
        ProviderInfo Result(bool? auth, bool ready, string message) =>
            new(Id, name, installed, version, auth, ready, message, Models, capabilities,
                docs, install, login, keyVariable != null, !string.IsNullOrWhiteSpace(key));
        if (!installed) return Result(null, false, $"Install {name} or set XENO_{Id.ToUpperInvariant()} to a trusted executable.");
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(12));
            var (code, text) = await Probe(["--version"], null, limit.Token);
            // Version output is untrusted. Return only the numerical component.
            version = Regex.Match(text, @"\b[vV]?(\d{1,5}\.\d{1,5}\.\d{1,5})\b").Groups[1].Value;
            if (code != 0 || version.Length == 0) return Result(null, false, "Unable to verify the CLI version.");
            var (auth, ready, message) = await Authenticate(version, key, limit.Token);
            return Result(auth, ready, message);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { return Result(null, false, "Provider check timed out."); }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or JsonException or UnauthorizedAccessException)
        { return Result(null, false, "Provider check failed. Check the runtime and its configuration."); }
    }

    public abstract Task<string> Execute(ProviderSession session, Action<Process?> attach,
        Action<ProviderProgress> publish, CancellationToken token);

    protected async Task<string> RunCli(ProviderSession session, IEnumerable<string> args, string input,
        Action<Process?> attach, Action<ProviderProgress> publish, CliStream stream, CancellationToken token, string? sandbox = null)
    {
        token.ThrowIfCancellationRequested();
        var key = Key;
        string Clean(string text)
        {
            if (string.IsNullOrEmpty(key)) return Secrets.Redact(text);
            text = text.Replace(key, "[redacted]");
            // A stream chunk can end midway through the configured key.
            var prefix = key[..Math.Min(5, key.Length)];
            var start = text.LastIndexOf(prefix, StringComparison.Ordinal);
            if (start >= 0 && key.AsSpan().StartsWith(text.AsSpan(start), StringComparison.Ordinal))
                text = text[..start] + "[redacted]";
            return Secrets.Redact(text);
        }
        stream.Sanitize = Clean;
        using var process = Start(session.Directory, args, key, true, sandbox);
        using var registration = token.Register(() => Terminate(process));
        attach(process);
        try
        {
            var diagnostics = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            await process.StandardInput.WriteAsync(input.AsMemory(), token);
            process.StandardInput.Close();
            while (await process.StandardOutput.ReadLineAsync(token) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                using var doc = JsonDocument.Parse(line);
                if (stream.ReadEvent(doc.RootElement))
                {
                    var p = stream.Snapshot();
                    publish(p with { Output = Clean(p.Output), Terminal = Clean(p.Terminal) });
                }
            }
            await Task.WhenAll(diagnostics, process.WaitForExitAsync(token));
            token.ThrowIfCancellationRequested();
            if (stream.Limited) return $"429:{name} rate limit reached.";
            if (stream.Failed || process.ExitCode != 0)
                return $"{name} failed (exit {process.ExitCode}). Check authentication, model, permissions and budget.";
            return stream.Snapshot().Output.Length > 0 ? "" : $"{name} returned no message.";
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidOperationException)
        {
            token.ThrowIfCancellationRequested();
            return $"{name} stopped or returned invalid structured output. Check the installed version.";
        }
        finally
        {
            attach(null);
            Terminate(process);
        }
    }
}

abstract class CliStream
{
    public bool Failed { get; protected set; }
    public bool Limited { get; protected set; }
    protected string Output = "", Terminal = "";
    protected long? InputTokens, Cached, OutputTokens;
    protected string? SessionId;
    string? reportedModel;
    readonly ProviderEvents events = new();
    public Func<string,string> Sanitize { get; set; } = Secrets.Redact;
    protected void Event(string type, string name, string text, string? path = null) =>
        events.Add(type, Sanitize(name), Sanitize(text), path == null ? null : Sanitize(path));
    public abstract bool Update(JsonElement root);
    public bool ReadEvent(JsonElement root)
    {
        var model = Text(root, "model");
        if (Text(root, "type") == "assistant")
            model = Text(Field(root, "message"), "model") ?? model;
        var changed = model != null && model != "default" && model != reportedModel &&
            ProviderRegistry.SafeModel(model) && Sanitize(model) == model;
        if (changed) reportedModel = model;
        return Update(root) || changed;
    }
    public virtual ProviderProgress Snapshot() => new(Output, Terminal, InputTokens, Cached, OutputTokens, SessionId, events.Json, reportedModel);
    protected static JsonElement Field(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) ? value : default;
    protected static string? Text(JsonElement parent, string name) =>
        Field(parent, name) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;
    protected static long? Count(JsonElement parent, string name) =>
        Field(parent, name) is { ValueKind: JsonValueKind.Number } field && field.TryGetInt64(out var n) && n >= 0 ? n : null;
    protected const int Limit = 64000;
    protected void Log(string entry)
    {
        Terminal += entry + "\n";
        if (Terminal.Length > Limit) Terminal = "[earlier output omitted]\n" + Terminal[^(Limit - 26)..];
    }
    protected void Append(string text, bool replace = false)
    {
        if (replace) Output = "";
        if (Output.Length < Limit) Output += text;
        if (Output.Length > Limit) Output = Output[..(Limit - 19)] + "\n[output truncated]";
    }
    protected void Failure(JsonElement root)
    {
        Failed = true;
        Event("error","Provider error","Runtime reported a failed turn.");
        Limited |= Regex.IsMatch(root.GetRawText(), @"(?i)rate[_ -]?limit|too many requests|\b429\b", RegexOptions.NonBacktracking);
    }
}
