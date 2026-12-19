using System.Diagnostics;
using System.Runtime.InteropServices;

static class Desktop
{
#if DESKTOP
    public static readonly bool Enabled=true;
#else
    public static readonly bool Enabled=false;
#endif
    static readonly int Port=ushort.TryParse(Environment.GetEnvironmentVariable("XENO_PORT"),out var port) && port>1023 ? port : 5180;
    static string Address => $"http://localhost:{Port}";
    static readonly string Instance=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(Tools.Data)));

    public static async Task<bool> Start(string[] args)
    {
        bool stop=args.Contains("--stop"), open=!args.Contains("--no-browser");
        using var http=new HttpClient(new HttpClientHandler {UseProxy=false,AllowAutoRedirect=false})
            {BaseAddress=new Uri($"http://127.0.0.1:{Port}"),Timeout=TimeSpan.FromSeconds(3)};
        try
        {
            using var check=await http.GetAsync("/api/desktop");
            if (!check.IsSuccessStatusCode || await check.Content.ReadAsStringAsync()!=Instance)
            {
                if (!stop) Error($"Port {Port} is occupied. Close the other service or set XENO_PORT.");
                return false;
            }
            if (stop)
            {
                using var quit=await http.PostAsJsonAsync("/api/desktop/quit",new {confirm=true});
                if (!quit.IsSuccessStatusCode) Environment.ExitCode=2;
                else
                {
                    for (int i=0;i<100;i++)
                    {
                        await Task.Delay(100);
                        using var ping=await http.GetAsync("/api/desktop");
                    }
                    Environment.ExitCode=2;
                }
            }
            else if (open) Open();
            return false;
        }
        catch (HttpRequestException) { if (stop) return false; }
        catch (TaskCanceledException) { if (stop) { Environment.ExitCode=2; return false; } }

        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("XENO_WORKSPACE")))
        {
            var projects=Directory.CreateDirectory(Path.Combine(Tools.Home,"XenoBoard Projects"));
            Environment.SetEnvironmentVariable("XENO_WORKSPACE",projects.FullName);
        }
        return true;
    }

    public static void Configure(WebApplicationBuilder builder)
    {
        builder.Configuration.Sources.Clear();
        builder.WebHost.ConfigureKestrel(options=>options.ListenLocalhost(Port));
        builder.Services.Configure<HostOptions>(options=>options.ShutdownTimeout=TimeSpan.FromSeconds(5));
    }

    record Quit(bool Confirm);
    public static void Map(WebApplication app, string[] args)
    {
        app.MapGet("/api/desktop",()=>Results.Text(Instance));
        app.MapPost("/api/desktop/quit",(Quit input,Dispatcher dispatcher,HttpContext ctx)=>{
            if (!input.Confirm) return Results.BadRequest(new {error="Confirm shutdown."});
            if (!dispatcher.TryStop()) return Results.Conflict(new {error="Finish or cancel all jobs before quitting."});
            ctx.Response.OnCompleted(()=>{app.Lifetime.StopApplication();return Task.CompletedTask;});
            return Results.Ok();
        });
        if (!args.Contains("--no-browser")) app.Lifetime.ApplicationStarted.Register(Open);
    }

    static void Open()
    {
        try { using var browser=Process.Start(new ProcessStartInfo(Address){UseShellExecute=true}); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        { Error("Open "+Address+" in your browser."); }
    }

    [DllImport("user32.dll",CharSet=CharSet.Unicode)]
    static extern int MessageBox(IntPtr window,string text,string caption,uint type);
    public static void Error(string message)
    {
        Console.Error.WriteLine(message);
        if (OperatingSystem.IsWindows() && !Environment.GetCommandLineArgs().Contains("--no-browser"))
            MessageBox(IntPtr.Zero,message,"XenoBoard",16);
        Environment.ExitCode=1;
    }
}
