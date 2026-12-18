using System.Text.Json;
using XenoBoard.Data;

static class ExtensionApi
{
    record Change(string Action, string Digest, string AgentId="", string Project="", bool Confirm=false);
    static IResult Error(string error) => Results.BadRequest(new {error});

    static IEnumerable<object> External(string project)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var codex = Environment.GetEnvironmentVariable("CODEX_HOME") ?? Path.Combine(home,".codex");
        var roots = new (string Provider,string Root,int Depth)[] {
            ("codex",Path.Combine(codex,"plugins/cache"),3),("codex",Path.Combine(codex,"skills"),1),
            ("claude",Path.Combine(home,".claude/plugins/cache"),3),("claude",Path.Combine(home,".claude/skills"),1),
            ("gemini",Path.Combine(home,".gemini/extensions"),1),("copilot",Path.Combine(home,".copilot/installed-plugins"),2),
            ("portable",Path.Combine(home,".agents/skills"),1),("portable",Path.Combine(project,".agents/skills"),1),
            ("claude",Path.Combine(project,".claude/skills"),1)
        };
        foreach (var (provider,root,depth) in roots)
        {
            if (!Directory.Exists(root) || Platform.Canonical(root)!=root) continue;
            var options = new EnumerationOptions {RecurseSubdirectories=true, MaxRecursionDepth=depth-1,
                AttributesToSkip=FileAttributes.ReparsePoint,IgnoreInaccessible=true};
            foreach (var folder in Directory.EnumerateDirectories(root,"*",options).Take(500))
            {
                if (!new[]{"SKILL.md",".codex-plugin/plugin.json",".claude-plugin/plugin.json","gemini-extension.json","plugin.json"}
                    .Any(file=>File.Exists(Path.Combine(folder,file)))) continue;
                yield return new {provider,source=folder,name=Path.GetRelativePath(root,folder)};
            }
        }
    }

    static async Task<IResult> Guard(Func<Task<IResult>> work)
    {
        try { return await work(); }
        catch (InvalidDataException e) { return Error(e.Message); }
        catch (InvalidOperationException e) { return Error(Secrets.Redact(e.Message)); }
        catch (OperationCanceledException) { return Error("Extension operation timed out."); }
        catch (HttpRequestException e) { return Error($"GitHub download failed ({e.StatusCode}). Check the public source or import a local copy."); }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or ArgumentException or IOException
            or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { return Error("Invalid manifest, unreadable source or unavailable runtime. Check the extension folder and dependencies."); }
    }

    public static void Map(WebApplication app)
    {
        var api = app.MapGroup("/api/extensions");
        api.MapGet("",(string? project, BoardStore db) => Results.Ok(new {
            installed=db.Extensions(),external=External(Platform.Canonical(project ?? "") ?? Platform.DefaultProject).ToArray(),
            servers=McpApi.Servers, hooks=ExtensionHook.Supported
        }));
        api.MapGet("/runtimes",async (ProviderRegistry providers,CancellationToken token) =>
            await Task.WhenAll(providers.Ids.Select(async id => {
                var info = await providers.Info(id,token);
                return new {id,info.Name,info.Version,info.Available,native=info.Installed && await ExtensionRuntime.Supported(id,token)};
            })));
        api.MapGet("/marketplace/{provider}",(string provider,CancellationToken token)=>
            Guard(async ()=> Results.Ok(await ExtensionSource.Marketplace(provider,token))));
        api.MapPost("/inspect",(ExtensionRequest request,CancellationToken token)=>
            Guard(async ()=> Results.Ok(await ExtensionSource.Inspect(request,token))));
        api.MapPost("/install",(ExtensionRequest request,BoardStore db,Dispatcher dispatcher,CancellationToken token)=>
            Guard(async ()=> {
                if (!request.Confirm || string.IsNullOrEmpty(request.Digest)) return Error("Review and approve this version first.");
                var preview = await ExtensionSource.Inspect(request,token);
                if (preview.Digest!=request.Digest) return Error("The source changed. Inspect it again before installing.");
                if (preview.Package.Hook!=null && (!request.TrustHook || !ExtensionHook.Supported))
                    return Error("Isolated hooks require explicit trust and the Linux hook runtime.");
                var package = await ExtensionRuntime.Install(preview.Package,token);
                lock (dispatcher.Gate)
                {
                    if (request.Expected!=null && db.Extensions().FirstOrDefault(e=>e.Id==preview.Id)?.Package.Kind!=package.Kind)
                        return Error("Extension type changed. Remove the previous version and approve new assignments.");
                    if (!db.InstallExtension(preview.Id,preview.Digest,package,request.Expected))
                        return Error("Already installed or version changed. Refresh and check for updates.");
                    return Results.Ok(new {preview.Id,preview.Digest});
                }
            }));
        api.MapPost("/{id}",(string id,Change change,BoardStore db,Dispatcher dispatcher) => {
            lock (dispatcher.Gate)
            {
                var item = db.Extensions().FirstOrDefault(e=>e.Id==id);
                if (item==null || item.Digest!=change.Digest) return Error("Extension changed. Reload the installed list.");
                var p = item.Package;
                var bindings = item.Bindings;
                if (change.Action is "assign" or "unassign")
                {
                    if (change.AgentId==null || change.Project==null || (change.AgentId!="" && change.Project!=""))
                        return Error("Invalid scope.");
                    var binding = new ExtensionBinding(change.AgentId,change.Project);
                    if (change.Action=="assign")
                    {
                        if (!change.Confirm || p.Roles!=null) return Error("Review the assignment before applying it.");
                        if (binding.Project!="" && Platform.Canonical(binding.Project)!=binding.Project)
                            return Error("Select an existing project.");
                        if (binding.AgentId!="" && (db.GetAgent(binding.AgentId) is not Agent agent || agent.Id=="xeno"
                            || !ExtensionRuntime.Compatible(p,agent))) return Error("This profile is incompatible with the extension.");
                        if (p.Mcp!=null && (binding.AgentId=="" || McpApi.Validate("claude",p.Mcp)!=null))
                            return Error("MCP requires an individual Claude Code profile and a current trusted endpoint.");
                        bindings = bindings.Append(binding).Distinct().ToArray();
                    }
                    else bindings = bindings.Where(b=>b!=binding).ToArray();
                }
                if (change.Action=="enable" && (p.Hook!=null || p.Mcp!=null) && !change.Confirm)
                    return Error("Review executable permissions before enabling.");
                if (!db.ChangeExtension(item,change.Action,bindings)) return Error("Unsupported extension action or missing rollback version.");
                return Results.Ok(new {id});
            }
        });
    }
}
