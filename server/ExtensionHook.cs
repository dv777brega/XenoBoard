using System.Diagnostics;
using System.Text;

static class ExtensionHook
{
    static readonly string? Node=Tools.Find("node"), Limit=Tools.Find("prlimit");
    public static string Preview => $"bwrap --unshare-all --die-with-parent --new-session --clearenv --ro-bind /usr /usr --symlink usr/lib /lib --symlink usr/lib /lib64 --proc /proc --dev /dev --tmpfs /tmp -- {Limit} --as=4294967296 --cpu=2 --nproc=32 -- {Node} --permission --disable-proto=throw --input-type=commonjs -";
    public static bool Supported => Tools.Bubblewrap!=null && Safe(Node) && Safe(Limit);
    // Only system binaries inside the read-only sandbox mount can be used.
    static bool Safe(string? path) => path!=null && path.StartsWith("/usr/",StringComparison.Ordinal) && !path.Any(char.IsWhiteSpace);
    public static async Task<string> Run(string script,CancellationToken token)
    {
        if (!Supported) throw new InvalidDataException("The isolated hook runtime is unavailable.");
        var start = new ProcessStartInfo(Tools.Bubblewrap!) {UseShellExecute=false,WorkingDirectory="/",
            RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true};
        foreach (var arg in Preview.Split(' ').Skip(1)) start.ArgumentList.Add(arg);
        start.Environment.Clear();
        start.Environment["PATH"]=Path.GetDirectoryName(Node);
        using var process = Process.Start(start) ?? throw new InvalidDataException("Could not start isolated hook.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var kill = timeout.Token.Register(()=> {try { process.Kill(true); } catch (InvalidOperationException) {}});
        try
        {
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null,timeout.Token);
            await process.StandardInput.WriteAsync(script.AsMemory(),timeout.Token);
            process.StandardInput.Close();
            var buffer = new char[4097];
            var size = await process.StandardOutput.ReadBlockAsync(buffer,timeout.Token);
            if (size>4096) throw new InvalidDataException("Hook output exceeded 4096 characters.");
            await Task.WhenAll(errors,process.WaitForExitAsync(timeout.Token));
            if (process.ExitCode!=0) throw new InvalidDataException("Isolated beforeTask hook failed. Check script and sandbox dependencies.");
            return Secrets.Redact(new string(buffer,0,size));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new InvalidDataException("Isolated hook timed out."); }
        finally { if (!process.HasExited) process.Kill(true); }
    }
}
