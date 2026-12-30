using System.ComponentModel;
using System.Text.Json;
using CadMcp.Core;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace CadMcp.Host;

public sealed partial class CadTools
{
    static async Task<(Request Request,Response Result)> Receipt(string s,string d,string id,string tool,CancellationToken ct)
    {
        var status=await Native("cad_operation_status",s,d,new {operation_id=id},null,ct);
        if(status.Text("state")!="completed" || !status.TryGetProperty("original_request",out var original)
            || !status.TryGetProperty("result",out var result))
            throw new CadFault("RECEIPT_REQUIRED","Need a completed native receipt. Do not repeat an uncertain edit.");
        var request=original.Deserialize<Request>(Wire.Json);
        var response=result.Deserialize<Response>(Wire.Json);
        if(request==null || response==null || response.Error!=null || response.Status!="completed" || response.Revision==null
            || request.Operation!=tool || request.SessionId!=s || request.DocumentId!=d || request.Data.Text("operation_id")!=id
            || response.SessionId!=s || response.DocumentId!=d || Wire.Element(response.Data!).Text("operation_id")!=id)
            throw new CadFault("RECEIPT_MISMATCH","Wrong operation, document or incomplete result");
        return (request,response);
    }

    static void RequireChecks(string? expectations)
    {
        var criteria=DrawingVerification.Parse(expectations);
        if(criteria.ValueKind!=JsonValueKind.Object || !criteria.TryGetProperty("checks",out var checks) ||
            !checks.EnumerateArray().Any(c=>c.Text("property") is not ("type" or "layer" or null)))
            throw new CadFault("CHECKS_REQUIRED","Include a measurable property in expectations_json.checks");
    }
    static async Task<JsonElement> Confirm(string s,string d,string id,long revision,string? expectations,bool review,CancellationToken ct)
    {
        RequireChecks(expectations);
        var read=await Native("cad_verify",s,d,new {operation_id=id,expectations_json=expectations},revision,ct);
        var report=read.GetProperty("verification");
        if(report.Text("overall_state")!="passed" || report.Number("passed",0)<1 || report.Number("erased_count",-1)!=0)
            throw new CadFault("UNVERIFIED","Missing, erased or unverified edit targets");
        if(review)
        {
            var handles=read.GetProperty("entities").EnumerateArray().Select(e=>EditPlan.RequiredText(e,"handle")).ToArray();
            if(handles.Length is <1 or >500) throw new CadFault("UNVERIFIED","Expected 1..500 entities");
            var quality=await Native("cad_review",s,d,new {handles_json=JsonSerializer.Serialize(handles)},revision,ct);
            if(quality.Text("state")!="passed" || quality.Number("entities",0)!=handles.Length ||
                !quality.GetProperty("coverage").GetProperty("complete").GetBoolean())
                throw new CadFault("INCOMPLETE_REVIEW","Resolve issues and verify coverage before promotion");
        }
        return report;
    }
    static async Task<string> Compatibility(string s,string d,long revision,CancellationToken ct)
    {
        var context=await Native("cad_context",s,d,new{},revision,ct);
        var catalog=(await Native("cad_catalog",s,d,new{},revision,ct)).GetProperty("catalog");
        if(catalog.GetProperty("truncated").GetBoolean())throw new CadFault("PARTIAL_CATALOG","Cannot confirm layer/style compatibility");
        return ProjectDb.Hash(JsonSerializer.Serialize(new { version=EditPlan.RequiredText(context,"acad_version"),
            units=EditPlan.RequiredText(context,"units"), engine=Wire.Version,
            layers=catalog.GetProperty("layers"), text=catalog.GetProperty("text_styles"), dimensions=catalog.GetProperty("dimension_style_details") }));
    }
    sealed record Experience(string Name,string Version,string Context,string Plan,string[] Parameters,string Criteria,int Passed,DateTimeOffset Verified,string Summary="",string? Model=null,float[]? Vector=null);
    [McpServerTool(Name="cad_knowledge_save",ReadOnly=false,Destructive=false,Idempotent=false)]
    [Description("Promote a saved recipe after a completed previewed cad_edit using the exact expanded plan with measurable expectations_json. Rechecks current revision, geometry and full target review. edit_id is the original edit operation_id, operation_id is a new local id.")]
    public static Task<CallToolResult> KnowledgeSave(string session_id,string document_id,long expected_revision,string operation_id,
        string name,string edit_id,CancellationToken ct,string parameters_json="{}",string description="") => LocalTool(async ()=>{
        Database(session_id,document_id);
        return await LocalJournal.Write(operation_id,"cad_knowledge_save",new {session_id,document_id,expected_revision,name,edit_id,parameters_json,description},async ()=>{
            var expanded=Wire.Element(Library.Read(name,parameters_json));
            var plan=EditPlan.RequiredText(expanded,"operations_json");
            var (request,response)=await Receipt(session_id,document_id,edit_id,"cad_edit",ct);
            if(response.Revision!=expected_revision || request.Data.Text("operations_json")!=plan || string.IsNullOrEmpty(request.Data.Text("preview_hash")))
                throw new CadFault("RECIPE_MISMATCH","Expected matching previewed plan at this revision");
            var criteria=request.Data.Text("expectations_json");
            var report=await Confirm(session_id,document_id,edit_id,expected_revision,criteria,true,ct);
            var context=await Compatibility(session_id,document_id,expected_revision,ct);
            if(description.Length>2000)throw new CadFault("DESCRIPTION_LIMIT","Use at most 2000 characters");
            var summary=description+" "+string.Join(" ",EditPlan.Parse(plan).Select(x=>x.Text("op")).Distinct());
            var vector=await EngineeringSearch.Vector(name+" "+summary,ct);
            var record=new Experience(name,Library.Version(name),context,ProjectDb.Hash(plan),
                expanded.GetProperty("parameters").Deserialize<string[]>()!,criteria!,report.Number("passed",0),DateTimeOffset.UtcNow,summary,EngineeringSearch.Model,vector);
            using var db=new ProjectDb(Storage("knowledge.db"),true);
            db.Save("experience",ProjectDb.Hash(operation_id),record);
            return new {record.Name,record.Verified,record.Passed,record.Plan,scope="checked parameters and targets only"};
        });
    });

    [McpServerTool(Name="cad_knowledge_search",ReadOnly=true)]
    [Description("Find historical verified recipe examples for this AutoCAD version, units and layer/style catalog. Semantic RU/EN search by name, description and actions. Optional local Ollama vectors. Adapt checks and preview again before reuse.")]
    public static Task<CallToolResult> KnowledgeSearch(string session_id,string document_id,long expected_revision,CancellationToken ct,string query="") =>
        LocalTool(async ()=>{
            Database(session_id,document_id);
            var context=await Compatibility(session_id,document_id,expected_revision,ct);
            if(query.Length>500)throw new CadFault("QUERY_LIMIT","Use up to 500 characters");
            query=query.Trim();
            var q=EngineeringSearch.Terms(query);
            var vector=await EngineeringSearch.Vector(query,ct);
            var ranked=new List<(double Score,Experience Entry)>();
            if(File.Exists(Storage("knowledge.db")))
            {
                using var db=new ProjectDb(Storage("knowledge.db"),false);
                foreach(var row in db.Rows("""
                    SELECT data FROM records WHERE kind='experience' AND json_extract(data,'$.context')=$p0
                    ORDER BY json_extract(data,'$.verified') DESC
                    """,context))
                {
                    var item=JsonSerializer.Deserialize<Experience>(row.Text("data")!,Wire.Json)!;
                    ct.ThrowIfCancellationRequested();
                    double score=query.Length==0?1:item.Name.Equals(query,StringComparison.OrdinalIgnoreCase)?3:
                        item.Name.Contains(query,StringComparison.OrdinalIgnoreCase)?2:EngineeringSearch.Similarity(q,item.Name+" "+item.Summary);
                    if(vector!=null && item.Model==EngineeringSearch.Model && item.Vector!=null)
                        score=Math.Max(score,EngineeringSearch.Cosine(vector,item.Vector));
                    if(score<0.15 || ranked.Count==20 && ranked[^1].Score>=score || item.Version!=Library.Version(item.Name))continue;
                    int position=ranked.FindIndex(r=>r.Score<score);
                    ranked.Insert(position<0?ranked.Count:position,(score,item with {Vector=null}));
                    if(ranked.Count>20)ranked.RemoveAt(20);
                }
            }
            return new {matches=ranked.Select(x=>x.Entry),scores=ranked.Select(x=>x.Score),ranking=vector==null?"domain_concepts":"hybrid",historical=true,requires_new_preview_and_checks=true};
        });

    sealed record Batch(string Operations,string Expectations);
    sealed record Series(Batch[] Steps,string Id,long Revision,int Completed=0,string? Preview=null)
    {
        public string EditId => "job_"+Id+"_"+Completed;
    }
    [McpServerTool(Name="cad_job",ReadOnly=false,Destructive=false,Idempotent=false)]
    [Description("Durable series of previewable edit batches. create with steps_json [{operations:[...],expectations:{checks:[...]}}]. preview returns native preview and cad_edit arguments. Submit separately after review. advance checks receipt and geometry, never resubmits. status returns cursor. Fresh local operation_id per action, step is zero-based.")]
    public static Task<CallToolResult> Job(string session_id,string document_id,long expected_revision,string operation_id,string name,
        string action,int step,CancellationToken ct,string? steps_json=null)=>LocalTool(async ()=>{
        var path=Database(session_id,document_id);
        return await LocalJournal.Write(operation_id,"cad_job",new {session_id,document_id,expected_revision,name,action,step,steps_json},async ()=>{
            using var db=new ProjectDb(path,true);
            using var gate=Exclusive(path+".jobs");
            var job=db.Get<Series>("job",ProjectDb.Key(name));
            if(action=="create")
            {
                if(job!=null || step!=0 || steps_json is not {Length:>0 and <=524288}) throw new CadFault("INVALID_JOB","Use a new name, step 0 and a plan up to 512 KiB");
                using var doc=JsonDocument.Parse(steps_json);
                var steps=doc.RootElement.EnumerateArray().Select(e=>{
                    string ops=e.GetProperty("operations").GetRawText(),checks=e.GetProperty("expectations").GetRawText();
                    if(EditPlan.Parse(ops).Any(p=>EditPlan.IsNonAtomic(p.Text("op")!)))throw new CadFault("NON_ATOMIC_STEP","Previewable actions only");
                    RequireChecks(checks);
                    return new Batch(ops,checks);
                }).ToArray();
                if(steps.Length is <1 or >500) throw new CadFault("INVALID_JOB","1..500 batches");
                await Native("cad_context",session_id,document_id,new{},expected_revision,ct);
                job=new(steps,Guid.NewGuid().ToString("N"),expected_revision);
                db.Save("job",name,job);
            }
            if(job==null)throw new CadFault("JOB_MISSING",name);
            object Status()=>new {name,job.Completed,total=job.Steps.Length,job.Revision,done=job.Completed==job.Steps.Length,
                pending_edit_id=job.Preview!=null?job.EditId:null,preview_hash=job.Preview,
                pending_batch=job.Preview!=null?job.Steps[job.Completed]:null,automatic_save=false};
            if(action is "create" or "status")return Status();
            if(step!=job.Completed || step>=job.Steps.Length || steps_json!=null)throw new CadFault("STALE_STEP","Check job status");
            var batch=job.Steps[step];
            if(action=="preview")
            {
                if(job.Preview!=null)throw new CadFault("STEP_PENDING","Check original preview receipt and edit status before proceeding: "+job.EditId);
                if(expected_revision!=job.Revision)throw new CadFault("REVISION_CONFLICT","Drawing changed since last batch");
                var preview=await Native("cad_edit_preview",session_id,document_id,new {operations_json=batch.Operations,expectations_json=batch.Expectations},job.Revision,ct);
                job=job with {Preview=EditPlan.RequiredText(preview,"plan_hash")};
                db.Save("job",name,job);
                return new {preview,edit=new {session_id,document_id,expected_revision,operation_id=job.EditId,operations_json=batch.Operations,
                    expectations_json=batch.Expectations,preview_hash=job.Preview}};
            }
            if(action!="advance" || job.Preview==null)throw new CadFault("INVALID_ACTION","Preview the current batch before advancing");
            var (request,response)=await Receipt(session_id,document_id,job.EditId,"cad_edit",ct);
            if(response.Revision!=expected_revision || request.ExpectedRevision!=job.Revision || request.Data.Text("preview_hash")!=job.Preview ||
                request.Data.Text("operations_json")!=batch.Operations || request.Data.Text("expectations_json")!=batch.Expectations)
                throw new CadFault("STEP_MISMATCH","Revision, preview or batch differs from the stored plan");
            await Confirm(session_id,document_id,job.EditId,expected_revision,batch.Expectations,false,ct);
            job=job with {Completed=step+1,Revision=expected_revision,Preview=null};
            db.Save("job",name,job);
            return Status();
        });
    });
}
