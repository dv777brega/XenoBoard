using XenoBoard.Data;

static class WorkspaceApi
{
    record Stage(string Status);
    record Note(string Project, string Category, string Title, string Text, string RunId = "");
    record Envelope(string Project, string To, string Kind, string Text, string RunId = "");
    record Boundaries(string Project, int Depth, int Executions, int Messages);
    static bool Valid(string? s, int length) => !string.IsNullOrWhiteSpace(s) && s.Length <= length &&
        !s.Contains('\0') && Secrets.Redact(s) == s;
    static bool Project(string? path) => Valid(path,4096) && Platform.Canonical(path!) == path;
    static IResult Error(string error, int code = 400) => Results.Json(new {error},statusCode:code);

    public static void Map(WebApplication app)
    {
        app.MapGet("/api/hub", (string project, BoardStore db) => Project(project)
            ? Results.Ok(db.Hub(project)) : Error("Choose an existing project folder."));
        app.MapPut("/api/hub/limits", (Boundaries input, BoardStore db, Dispatcher dispatcher) =>
        {
            if (!Project(input.Project) || input.Depth is <0 or >1 || input.Executions is <1 or >5 ||
                input.Messages is <1 or >100) return Error("Check project and limit ranges.");
            var limits = new GuardLimits(input.Depth,input.Executions,input.Messages);
            lock (dispatcher.Gate) db.SaveGuards(input.Project, limits);
            return Results.Ok(limits);
        });
        app.MapPost("/api/tasks", (TaskInput input, BoardStore db, Dispatcher dispatcher) =>
            SaveTask(null, input, db, dispatcher));
        app.MapPut("/api/tasks/{id}", (string id, TaskInput input, BoardStore db, Dispatcher dispatcher) =>
            SaveTask(id, input, db, dispatcher));
        app.MapPost("/api/tasks/{id}/stage", (string id, Stage input, BoardStore db, Dispatcher dispatcher) =>
        {
            lock (dispatcher.Gate)
            {
                if (db.TaskById(id) is not TaskCard card) return Error("Unknown task.",404);
                if (BoardStore.Active(card)) return Error("Cancel the active run first.",409);
                bool finished = db.RunStatus(card.RunId) == "completed";
                bool allowed = input.Status switch
                {
                    "backlog" => true,
                    "awaiting approval" => card.Writable,
                    "reviewing" => finished,
                    "completed" => finished && card.Status == "reviewing" && !db.HasUnfinishedDelegates(card.RunId),
                    "cancelled" => card.Status is "backlog" or "awaiting approval" or "reviewing",
                    _ => false
                };
                if (!allowed) return Error("This transition requires a matching execution or review.");
                db.Stage(id, input.Status);
                return Results.Ok(db.TaskById(id));
            }
        });

        app.MapPost("/api/memory", (Note input, BoardStore db) => SaveNote(null,input,db));
        app.MapPut("/api/memory/{id}", (string id, Note input, BoardStore db) => SaveNote(id,input,db));
        app.MapDelete("/api/memory/{id}", (string id, BoardStore db) => db.DeleteEntry(id)
            ? Results.NoContent() : Error("Unknown memory entry.",404));
        app.MapPost("/api/messages", (Envelope input, BoardStore db) =>
        {
            if (!Project(input.Project) || !Valid(input.To,128) || !Valid(input.Text,4000) ||
                input.Kind is not ("question" or "answer" or "progress" or "handoff" or "artifact" or "review" or "completion" or "assignment") ||
                input.To != "user" && db.GetAgent(input.To) == null ||
                input.RunId != "" && (input.RunId == null || db.GetRun(input.RunId)?.Project != input.Project))
                return Error("Check message, destination and project.");
            return Results.Ok(db.PostMessage(input.Project,"user",input.To,input.Kind,input.Text.Trim(),input.RunId));
        });
    }

    static IResult SaveTask(string? id, TaskInput input, BoardStore db, Dispatcher dispatcher)
    {
        if (!Project(input.Project) || !Valid(input.Title,160) || !Valid(input.Prompt,8000) ||
            input.Priority is not ("low" or "normal" or "high" or "urgent") ||
            input.Dependencies is not {Length:<=512} || input.AgentId is not {Length:<=128})
            return Error("Check project, priority, title and prompt. Do not include credentials.");
        lock (dispatcher.Gate)
        {
            if (input.AgentId != "" && db.GetAgent(input.AgentId) == null) return Error("Unknown agent.");
            if (id != null)
            {
                if (db.TaskById(id) is not TaskCard card || card.Project != input.Project) return Error("Unknown task.",404);
                if (BoardStore.Active(card)) return Error("Cancel the active run first.",409);
            }
            var result = db.SaveTask(id ?? Guid.NewGuid().ToString("N"), input);
            if (result == null) return Error("Use up to eight distinct tasks in this project without dependency cycles.");
            return id == null ? Results.Created("/api/tasks/"+result.Id,result) : Results.Ok(result);
        }
    }

    static IResult SaveNote(string? id, Note note, BoardStore db)
    {
        if (!Project(note.Project) || !Valid(note.Title,160) || !Valid(note.Text,8000) ||
            !Valid(note.Category,64) || note.RunId == null)
            return Error("Check memory entry and project. Do not include credentials.");
        var source = "user";
        if (note.RunId != "")
        {
            var run = db.GetRun(note.RunId);
            if (run?.Project != note.Project || run.Status != "completed") return Error("Select a completed run in this project.");
            source = run.Output.Trim() == note.Text.Trim() ? run.AgentId : "user";
        }
        var entry = new Entry(id ?? Guid.NewGuid().ToString("N"),note.Project,note.Category.Trim(),note.Title.Trim(),
            note.Text.Trim(),note.RunId,source,DateTime.UtcNow.ToString("O"));
        if (!db.SaveEntry(entry,id == null)) return Error("Unknown memory entry.",404);
        return id == null ? Results.Created("/api/memory/"+entry.Id,entry) : Results.Ok(entry);
    }
}
