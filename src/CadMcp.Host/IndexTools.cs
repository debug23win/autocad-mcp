using System.ComponentModel;
using System.Text;
using System.Text.Json;
using CadMcp.Core;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace CadMcp.Host;

public sealed partial class CadTools
{
    static string Database(string session,string document)
    {
        if (string.IsNullOrWhiteSpace(session)||string.IsNullOrWhiteSpace(document)) throw new CadFault("DOCUMENT_REQUIRED","Provide session and document");
        foreach (var (key,value) in new[]{("CAD_MCP_SESSION_ID",session),("CAD_MCP_DOCUMENT_ID",document)})
            if (Environment.GetEnvironmentVariable(key) is {} pin && !string.IsNullOrWhiteSpace(pin) && pin!=value)
                throw new CadFault("PROJECT_SCOPE_MISMATCH","Database belongs to another project");
        return Storage("index/"+ProjectDb.Hash(JsonSerializer.Serialize(new[]{session,document}))+".db");
    }
    static string Epoch(string s,string d)=>ProjectDb.Hash(JsonSerializer.Serialize(new[]{s,d}));
    static string Project(string s,string d,JsonElement context)
    {
        var fallback=Database(s,d);
        return context.Text("project_key") is {Length:>0} key && Guid.TryParse(context.Text("fingerprint"),out var guid) && guid!=Guid.Empty
            ? Storage("index/"+ProjectDb.Hash(key+"|"+guid)+".db") : fallback;
    }
    static async Task<JsonElement> Native(string tool,string s,string d,object args,long? rev,CancellationToken ct)
    {
        var response=await ScopedResponse(tool,s,d,args,rev,ct);
        if(response.Error is {} e) throw new CadFault(e.Code,e.Message);
        if(response.SessionId!=s || response.DocumentId!=d || rev!=null && response.Revision!=rev)
            throw new CadFault("REVISION_CONFLICT","Document or revision changed. Refresh context.");
        var data=Wire.Element(response.Data??new{});
        if(data.Text("archive_id") is not {} archive || tool=="cad_result_get") return data;
        var text=new StringBuilder();
        while(true)
        {
            var part=await Native("cad_result_get",s,d,new {archive_id=archive,offset=text.Length,limit=32000},rev,ct);
            if(part.GetProperty("captured_revision").GetInt64()!=rev || part.Text("text") is not {Length:>0} chunk)
                throw new CadFault("INVALID_ARCHIVE","Expected data from the same revision");
            text.Append(chunk);
            if(text.Length>16*1024*1024) throw new CadFault("RESULT_TOO_LARGE","Archive exceeds 16 MiB");
            if(!part.TryGetProperty("next_offset",out var n)||n.ValueKind==JsonValueKind.Null)break;
        }
        return JsonSerializer.Deserialize<JsonElement>(text.ToString());
    }

    sealed record Progress(string Id,long Revision,bool Civil,string Epoch,string Mode="full",int Changed=0,int Offset=0,int? Total=null,string State="running",string? Error=null);
    static FileStream Exclusive(string path)
    {
        try { return new(path,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None); }
        catch(IOException) {throw new CadFault("BUSY","Another host is processing this task");}
    }
    [McpServerTool(Name="cad_db_sync",ReadOnly=false,Destructive=false,Idempotent=false)]
    [Description("Build a local SQLite index of top-level model and paper entities at expected_revision. action=start (incremental when safe)|full|pause|resume|cancel. Optional include_civil captures the vertical catalog. background=true returns before completion, poll cad_db_status. Pause/resume between pages. No DWG edits.")]
    public static Task<CallToolResult> DbSync(string session_id,string document_id,long expected_revision,string operation_id,CancellationToken ct,
        string action="start",bool background=false,bool include_civil=false) => LocalTool(async () =>
    {
        Database(session_id,document_id);
        return await LocalJournal.Write(operation_id,"cad_db_sync",new {session_id,document_id,expected_revision,action,background,include_civil},async () =>
        {
            var initial=await Native("cad_context",session_id,document_id,new{},action is "pause" or "cancel"?null:expected_revision,ct);
            var path=Project(session_id,document_id,initial);
            var epoch=Epoch(session_id,document_id);
            using var db=new ProjectDb(path,true);
            if(action is "pause" or "cancel")
            {
                db.Atomic(() =>
                {
                    var current=db.Get<Progress>("sync","progress");
                    if(current==null || current.Epoch!=epoch || current.Revision!=expected_revision || current.State is "completed" or "cancelled")
                        throw new CadFault("NO_ACTIVE_SYNC","Check cad_db_status");
                    db.Save("sync","progress",current with { State=action=="pause"?"paused":"cancelled" });
                    if(action=="cancel") db.Cleanup();
                });
                return new {requested=action};
            }
            var gate=Exclusive(path+".lock");
            Progress job;
            try
            {
                var previous=db.Get<Progress>("sync","progress");
                job=action switch {
                    "start" or "full"=>new(Guid.NewGuid().ToString("N"),expected_revision,include_civil,epoch,action=="full"?"forced":"full"),
                    "resume" when previous!=null && previous.Epoch==epoch && previous.Revision==expected_revision && previous.State is "paused" or "running" or "failed" =>
                        previous with {State="running",Error=null},
                    _=>throw new CadFault("INVALID_SYNC","Use start or resume an interrupted sync at its original revision")
                };
                db.Atomic(()=>{if(action=="start")db.Cleanup();db.Save("sync","progress",job);});
            }
            catch { gate.Dispose(); throw; }
            async Task<Progress> Run(CancellationToken token)
            {
                using(gate)
                using(var index=new ProjectDb(path,true))
                {
                    try
                    {
                        Task<JsonElement> Read(string op,object args)=>Native(op,session_id,document_id,args,job.Revision,token);
                        if(job.Offset==0)
                        {
                            var context=await Read("cad_context",new{});
                            var catalog=await Read("cad_catalog",new{});
                            JsonElement? civil=job.Civil?await Read("cad_vertical_catalog",new{}):null;
                            if(Project(session_id,document_id,context)!=path)throw new CadFault("PROJECT_CHANGED","Drawing identity changed");
                            var old=index.Scalar("SELECT gen FROM sources WHERE name='live'");
                            if(job.Mode!="forced" && old!=null && index.Bound(old,epoch) && index.Meta(old).Text("units")==context.Text("units"))
                            {
                                var since=index.Meta(old).GetProperty("revision").GetInt64();
                                var delta=await Read("cad_search",new {options_json=JsonSerializer.Serialize(new {index_since=since})});
                                if(delta.TryGetProperty("complete",out var ok) && ok.ValueKind==JsonValueKind.True)
                                {
                                    index.Atomic(()=>{
                                        var current=index.Get<Progress>("sync","progress")!;
                                        if(current.State!="running"){job=current;return;}
                                        var count=index.Patch(old,job.Id,job.Revision,epoch,delta,catalog,civil,token);
                                        job=job with {State="completed",Offset=count,Total=count,Mode="incremental",Changed=delta.GetProperty("handles").GetArrayLength()};
                                        index.Save("sync","progress",job);
                                    });
                                    return job;
                                }
                            }
                            index.Atomic(()=>{
                                index.Cleanup();
                                if(index.Get<Progress>("sync","progress")?.State=="running")
                                    index.Start(job.Id,job.Revision,EditPlan.RequiredText(context,"units"),catalog,civil);
                            });
                        }
                        while(true)
                        {
                            token.ThrowIfCancellationRequested();
                            var page=await Read("cad_search",new {options_json=JsonSerializer.Serialize(new {index_offset=job.Offset})});
                            int total=page.GetProperty("total").GetInt32();
                            var rows=page.GetProperty("entities");
                            int end=checked(job.Offset+rows.GetArrayLength());
                            if(job.Total is {} t && t!=total || end>total || end<total && (end==job.Offset || page.Number("next_offset",-1)!=end))
                                throw new CadFault("INVALID_PAGE","Inconsistent entity page");
                            if(end==total && Project(session_id,document_id,await Read("cad_context",new{}))!=path)throw new CadFault("PROJECT_CHANGED","Drawing identity changed");
                            index.Atomic(()=>{
                                job=index.Get<Progress>("sync","progress")!;
                                if(job.State!="running") return;
                                foreach(var row in rows.EnumerateArray()){token.ThrowIfCancellationRequested();index.Add(job.Id,row);}
                                if(end==total)
                                {
                                    if(index.Scalar("SELECT gen FROM sources WHERE name='live'") is {} prior && !index.Bound(prior,epoch))
                                        index.Run("INSERT OR IGNORE INTO sources VALUES($p0,$p1)","session-"+prior,prior);
                                    index.BindGeneration(job.Id,epoch);
                                    index.Publish(job.Id);
                                }
                                job=job with {Offset=end,Total=total,State=end==total?"completed":"running"};
                                index.Save("sync","progress",job);
                            });
                            if(job.State!="running") return job;
                            await Task.Delay(10,token);
                        }
                    }
                    catch(Exception ex) when(ex is not OutOfMemoryException)
                    {
                        index.Atomic(()=>{
                            var last=index.Get<Progress>("sync","progress")!;
                            if(last.State=="running")index.Save("sync","progress",last with {State="failed",Error=ex.Message});
                        });
                        throw;
                    }
                }
            }
            if(!background) return await Run(ct);
            _=Task.Run(async ()=>{try {await Run(CancellationToken.None);}catch(Exception ex){Console.Error.WriteLine("Index sync: "+ex.Message);}});
            return new {job.Id,accepted=true,poll="cad_db_status"};
        });
    });

    [McpServerTool(Name="cad_db_status",ReadOnly=true)]
    [Description("Index progress, named snapshots, current DWG revision and stale flag. If host stopped during sync, resume with a fresh operation_id.")]
    public static Task<CallToolResult> DbStatus(string session_id,string document_id,CancellationToken ct)=>LocalTool(async ()=>{
        var context=await ScopedResponse("cad_context",session_id,document_id,new{},null,ct);
        if(context.Error is {} error) throw new CadFault(error.Code,error.Message);
        var file=Project(session_id,document_id,Wire.Element(context.Data!));
        if(!File.Exists(file)) return new {indexed=false,current_revision=context.Revision};
        using var db=new ProjectDb(file,false);
        var sources=db.Rows("SELECT name,gen,revision,created,units FROM sources JOIN generations ON gen=id ORDER BY name").ToArray();
        var live=sources.FirstOrDefault(x=>x.Text("name")=="live");
        return new {indexed=live.ValueKind!=JsonValueKind.Undefined,current_revision=context.Revision,
            stale=live.ValueKind==JsonValueKind.Undefined || !db.Bound(live.Text("gen")!,Epoch(session_id,document_id)) || live.GetProperty("revision").GetInt64()!=context.Revision,
            progress=db.Get<Progress>("sync","progress"),sources};
    });

    static Task<CallToolResult> Indexed(string session,string document,string source,CancellationToken ct,Func<ProjectDb,string,object> read) =>
        LocalTool(async ()=>{
            var file=Project(session,document,await Native("cad_context",session,document,new{},null,ct));
            using var db=new ProjectDb(file,false);
            db.Run("BEGIN");
            var gen=db.Source(source);
            var meta=db.Meta(gen);
            var result=read(db,gen);
            if(source=="live" && (!db.Bound(gen,Epoch(session,document)) ||
                Project(session,document,await Native("cad_context",session,document,new{},meta.GetProperty("revision").GetInt64(),ct))!=file))
                throw new CadFault("STALE_INDEX","Sync the reopened drawing first");
            return new {source,historical=source!="live",meta,result,scope="Indexed top-level model and paper entities only. Missing measures excluded. Not proof of full geometry."};
        });

    [McpServerTool(Name="cad_db_query",ReadOnly=true)]
    [Description("Read indexed entity summaries. filter_json supports exact handle,layer,type,layout,block,tag,value, FTS5 text phrase and intersecting XY bounds [xmin,ymin,xmax,ymax]. section=entities|catalog|civil. Named snapshots historical. limit 1..200.")]
    public static Task<CallToolResult> DbQuery(string session_id,string document_id,CancellationToken ct,string source="live",string filter_json="{}",int offset=0,int limit=100,string section="entities") =>
        Indexed(session_id,document_id,source,ct,(db,g)=>section switch {
            "entities"=>db.Query(g,filter_json,null,offset,limit),
            "catalog" or "civil" when filter_json=="{}" => JsonSerializer.Deserialize<JsonElement>(db.Scalar("SELECT "+section+" FROM generations WHERE id=$p0",g)??throw new CadFault("NO_CATALOG","Sync with include_civil")),
            _=>throw new CadFault("INVALID_SECTION","Filters apply to entities only")
        });

    [McpServerTool(Name="cad_db_aggregate",ReadOnly=true)]
    [Description("Group indexed entities by layer, type, layout or block. Same filter_json as cad_db_query. Sums in drawing units with measured counts. Check missing quantities and layout scope.")]
    public static Task<CallToolResult> DbAggregate(string session_id,string document_id,CancellationToken ct,string group_by="layer",string source="live",string filter_json="{}",int offset=0,int limit=100) =>
        Indexed(session_id,document_id,source,ct,(db,g)=>db.Query(g,filter_json,group_by,offset,limit));

    [McpServerTool(Name="cad_db_snapshot",ReadOnly=false,Destructive=false,Idempotent=false)]
    [Description("Keep a named immutable reference to the complete live index at expected_revision. No DWG changes.")]
    public static Task<CallToolResult> DbSnapshot(string session_id,string document_id,long expected_revision,string operation_id,string name,CancellationToken ct) =>
        LocalTool(async ()=>{
            Database(session_id,document_id);
            return await LocalJournal.Write(operation_id,"cad_db_snapshot",new {session_id,document_id,expected_revision,name},async ()=>{
                var path=Project(session_id,document_id,await Native("cad_context",session_id,document_id,new{},expected_revision,ct));
                using var db=new ProjectDb(path,true);
                object result=null!;
                db.Atomic(()=>{
                    if(!db.Bound(db.Source("live"),Epoch(session_id,document_id)))throw new CadFault("STALE_INDEX","Sync first");
                    result=db.Snapshot(name,expected_revision);
                });
                return result;
            });
        });
    [McpServerTool(Name="cad_db_diff",ReadOnly=true)]
    [Description("Compare two indexed states of this document by handle and captured entity properties. before is a named snapshot. Does not compare uncaptured geometry.")]
    public static Task<CallToolResult> DbDiff(string session_id,string document_id,string before,CancellationToken ct,string after="live",int offset=0,int limit=100) =>
        Indexed(session_id,document_id,after,ct,(db,g)=>before=="live"?throw new CadFault("INVALID_SOURCE","Use a named before snapshot"):
            new {before,previous=db.Meta(db.Source(before)),changes=db.Diff(db.Source(before),g,offset,limit)});
}
