using System.Text.Json;
using CadMcp.Core;
using CadMcp.Host;
using UglyToad.PdfPig.Writer;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;

namespace CadMcp.Tests;

public sealed class ProjectToolsTests
{
    static JsonElement Data(JsonElement result)
    {
        Assert.False(result.TryGetProperty("isError",out var e)&&e.GetBoolean(),result.ToString());
        return JsonSerializer.Deserialize<JsonElement>(result.GetProperty("content")[0].Text("text")!);
    }
    static JsonElement Item(string handle="A",int length=12)=>Wire.Element(new {handle,layer="PIPE",layout_name="Model",type="Line",text="Труба стальная",length,
        access="structured",bounds=new {min=new[]{0,0,0},max=new[]{10,10,0}}});
    static string Pipe()=>"cad-project-"+Guid.NewGuid().ToString("N");
    static Dictionary<string,string> Root(TempFolder dir)=>new(){["CAD_MCP_WORKFLOW_DIR"]=dir.Path};

    [Fact]
    public void Sqlite_indexes_unicode_bounds_attributes_and_preserves_snapshots()
    {
        using var folder=new TempFolder();
        string file=folder.File("project.db");
        using(var db=new ProjectDb(file,true))
        {
            db.Start("a",1,"mm",Wire.Element(new{}),null);
            db.Add("a",Item());
            db.Add("a",Wire.Element(new {handle="B",type="BlockReference",name="STAMP",attributes=new Dictionary<string,string>{{"Code:12","123"}}}));
            db.Publish("a");
            db.Snapshot("first",1);
            db.Start("b",2,"mm",Wire.Element(new{}),null);
            db.Add("b",Item(length:20));db.Add("b",Item("C"));
            db.Publish("b");
        }
        using var read=new ProjectDb(file,false);
        JsonElement Rows(string filter)=>Wire.Element(read.Query(read.Source("first"),filter,null,0,100)).GetProperty("rows");
        Assert.Single(Rows("""{"bounds":[10,10,20,20],"text":"труба"}""").EnumerateArray());
        Assert.Empty(Rows("""{"bounds":[11,11,20,20]}""").EnumerateArray());
        Assert.Equal("B",Rows("""{"tag":"Code","value":"123"}""")[0].Text("handle"));
        Assert.Throws<CadFault>(()=>read.Query("a","{}", "layer;DROP TABLE entities",0,1));
        Assert.Equal(32,Wire.Element(read.Query("b","{}","layer",0,20)).GetProperty("rows")[0].GetProperty("length").GetDouble());
        Assert.Equal(new[]{"changed","removed","added"},Wire.Element(read.Diff("a","b",0,10)).GetProperty("rows").EnumerateArray().Select(x=>x.Text("change")));
    }

    [Fact]
    public void Project_rules_find_violations_and_mark_external_coverage()
    {
        using var dir=new TempFolder();
        using var db=new ProjectDb(dir.File("qa.db"),true);
        db.Add("g",Item());
        db.Add("g",Wire.Element(new {handle="B",type="AlignedDimension",layer="0",dimension_style="wrong"}));
        db.Add("g",Wire.Element(new {handle="C",layer="0",name="STAMP",layout_name="L1",attributes=new {code=" "}}));
        db.Add("g",Wire.Element(new {handle="D",is_xref=true}));
        var review=Wire.Element(CadTools.CheckStandard(db,"g","""{"version":"v1","layers":["0"],"dimension_styles":["A"],"stamps":{"STAMP":["CODE"]},"layouts":["L1"]}""",default));
        Assert.Equal(3,review.Number("errors",-1));
        Assert.Equal(1,review.Number("unknown",-1));
        Assert.False(review.GetProperty("complete").GetBoolean());
        Assert.Throws<CadFault>(()=>CadTools.CheckStandard(db,"g","""{"version":"x","typo":[]}""",default));
    }

    [Fact]
    public async Task Real_stdio_sync_fails_closed_on_revision_change_and_keeps_history()
    {
        using var dir=new TempFolder();
        long rev=1;
        string pipe=Pipe();
        using var worker=new PipeServer(pipe,(r,ct)=>{
            object payload=r.Operation switch{
                "cad_context"=>new {units="Millimeters"},
                "cad_catalog"=>new {catalog=new{}},
                "cad_search" when r.Data.Text("options_json")!.Contains(":0")=>new {total=2,entities=new[]{Item()},next_offset=1},
                "cad_search"=>new {total=2,entities=new[]{Item("B",(int)rev)}},
                _=>throw new InvalidOperationException()
            };
            return Task.FromResult(new Response(r.RequestId,"completed",payload,"s","d",rev));
        });
        worker.Start();
        await using var host=await McpHostProcess.StartAsync(pipe,Root(dir));
        var scope=new {session_id="s",document_id="d"};
        async Task Sync(string id)=>Assert.Equal("completed",Data(await host.CallAsync("cad_db_sync",new {scope.session_id,scope.document_id,operation_id=id,expected_revision=rev})).Text("state"));
        await Sync("sync");
        Data(await host.CallAsync("cad_db_snapshot",new {scope.session_id,scope.document_id,name="before",expected_revision=1,operation_id="snap"}));
        rev++;
        Assert.Contains("REVISION_CONFLICT",(await host.CallAsync("cad_db_query",scope)).ToString());
        Assert.True(Data(await host.CallAsync("cad_db_status",scope)).GetProperty("stale").GetBoolean());
        await Sync("sync2");
        var changes=Data(await host.CallAsync("cad_db_diff",new {scope.session_id,scope.document_id,before="before"}));
        Assert.Equal("B",changes.GetProperty("result").GetProperty("changes").GetProperty("rows")[0].Text("handle"));
        Assert.Equal(14,Data(await host.CallAsync("cad_db_aggregate",scope)).GetProperty("result").GetProperty("rows")[0].GetProperty("length").GetDouble());
    }

    [Fact]
    public async Task Background_index_pauses_resumes_and_cancels_without_publishing_partial_rows()
    {
        using var dir=new TempFolder();
        string pipe=Pipe();
        using var worker=new PipeServer(pipe,async (r,ct)=>{
            if(r.Operation=="cad_search")
            {
                await Task.Delay(100,ct);
                int n=JsonSerializer.Deserialize<JsonElement>(r.Data.Text("options_json")!).GetProperty("index_offset").GetInt32();
                return new Response(r.RequestId,"completed",new {entities=new[]{Item(n.ToString())},total=8,next_offset=n+1},"s","d",1);
            }
            return new Response(r.RequestId,"completed",new {units="Millimeters"},"s","d",1);
        });
        worker.Start();
        await using var host=await McpHostProcess.StartAsync(pipe,Root(dir));
        async Task<JsonElement> Control(string action,bool background=false) =>
            Data(await host.CallAsync("cad_db_sync",new {action,operation_id=Guid.NewGuid().ToString("N"),session_id="s",document_id="d",expected_revision=1,background}));
        async Task<JsonElement> Status()=>Data(await host.CallAsync("cad_db_status",new {session_id="s",document_id="d"}));
        await Control("start",true);
        for(int i=0;i<30 && (await Status()).GetProperty("progress").Number("offset",0)==0;i++) await Task.Delay(20);
        await Control("pause");
        Assert.False((await Status()).GetProperty("indexed").GetBoolean());
        // Close the background stdio connection only after the page in flight releases its lease.
        await Task.Delay(300);
        Assert.Equal(8,(await Control("resume")).Number("offset",0));
        await Control("start",true);
        await Control("cancel");
        await Task.Delay(300);
        var status=await Status();
        Assert.True(status.GetProperty("indexed").GetBoolean());
        Assert.Equal("cancelled",status.GetProperty("progress").Text("state"));
    }

    [Fact]
    public async Task Russian_search_respects_profiles_and_helper_limits()
    {
        await using var host=await McpHostProcess.StartAsync("unused");
        Assert.Equal("fillet",Data(await host.CallAsync("cad_find",new {query="скругли угол"})).GetProperty("matches")[0].Text("op"));
        Assert.Equal("cad_vertical_get",Data(await host.CallAsync("cad_find",new {query="объёмы выемки по пикетам"})).GetProperty("matches")[0].Text("tool"));
        await using var helper=await McpHostProcess.StartAsync("unused",new Dictionary<string,string>{{"CAD_MCP_READ_ONLY","1"}});
        Assert.Empty(Data(await helper.CallAsync("cad_find",new {query="скругли угол"})).GetProperty("matches").EnumerateArray());
        Assert.Contains("HELPER_READ_ONLY",(await helper.CallAsync("cad_db_sync",new {session_id="s",document_id="d",expected_revision=1,operation_id="no"})).ToString());
    }

    [Fact]
    public async Task Job_survives_restart_and_experience_requires_matching_receipt_and_complete_review()
    {
        using var dir=new TempFolder();
        string pipe=Pipe();
        const string ops="""[{"op":"line","id":"a","start":[0,0],"end":[12,0]}]""";
        const string criteria="""{"checks":[{"target":"a","property":"length","expected":12}]}""";
        string steps="[{\"operations\":"+ops+",\"expectations\":"+criteria+"}]";
        bool complete=false;long rev=1;Request? edit=null;
        using var worker=new PipeServer(pipe,(r,ct)=>{
            object payload=r.Operation switch{
                "cad_context"=>new {units="Millimeters",acad_version="25"},
                "cad_catalog"=>new {catalog=new {truncated=false,layers=new[]{"0"},text_styles=new[]{"A"},dimension_style_details=new[]{"D"}}},
                "cad_edit_preview"=>new {plan_hash="proof"},
                "cad_operation_status" when edit==null=>new {state="not_found"},
                "cad_operation_status"=>new {state="completed",original_request=edit,result=new Response("ok","completed",new {operation_id=edit!.Data.Text("operation_id")},"s","d",2)},
                "cad_verify"=>new {verification=new {overall_state="passed",passed=1,erased_count=0},entities=new[]{Item()}},
                "cad_review"=>new {state="passed",coverage=new {complete},entities=1},
                _=>throw new InvalidOperationException(r.Operation)
            };
            return Task.FromResult(new Response(r.RequestId,"completed",payload,"s","d",rev));
        });
        worker.Start();
        object Args(string action,string operation_id)=>new {session_id="s",document_id="d",name="batch",step=0,action,operation_id,expected_revision=rev,steps_json=action=="create"?steps:null};
        string id;
        await using(var host=await McpHostProcess.StartAsync(pipe,Root(dir)))
        {
            Data(await host.CallAsync("cad_recipe_save",new {name="example",operations_json=ops,operation_id="recipe"}));
            Data(await host.CallAsync("cad_job",Args("create","start")));
            var preview=Data(await host.CallAsync("cad_job",Args("preview","preview"))).GetProperty("edit");
            id=preview.Text("operation_id")!;
            Assert.Contains("RECEIPT_REQUIRED",(await host.CallAsync("cad_job",Args("advance","early"))).ToString());
            edit=new("req","cad_edit","s","d",1,preview);
        }
        rev=2;
        await using var next=await McpHostProcess.StartAsync(pipe,Root(dir));
        Assert.True(Data(await next.CallAsync("cad_job",Args("advance","resume"))).GetProperty("done").GetBoolean());
        Assert.Contains("STALE_STEP",(await next.CallAsync("cad_job",Args("advance","again"))).ToString());
        object Save(string operation_id)=>new {operation_id,edit_id=id,name="example",session_id="s",document_id="d",expected_revision=2};
        Assert.Contains("INCOMPLETE_REVIEW",(await next.CallAsync("cad_knowledge_save",Save("no"))).ToString());
        complete=true;
        Data(await next.CallAsync("cad_knowledge_save",Save("yes")));
        var search=Data(await next.CallAsync("cad_knowledge_search",new {session_id="s",document_id="d",expected_revision=2}));
        Assert.Equal("example",search.GetProperty("matches")[0].Text("name"));
    }

    [Fact]
    public async Task Published_pdf_checks_bytes_and_renders_difference()
    {
        using var dir=new TempFolder();
        var files=new Dictionary<string,object>();
        foreach(var id in new[]{"a","b"})
        {
            var builder=new PdfDocumentBuilder();
            var font=builder.AddStandard14Font(Standard14Font.Helvetica);
            builder.AddPage(PageSize.A4).AddText("Sheet "+id,24,new PdfPoint(30,50),font);
            var bytes=builder.Build();string path=dir.File(id+".pdf");
            File.WriteAllBytes(path,bytes);
            files[id]=new {layout="L",path,sha256=Portable.Hash(bytes)};
        }
        var pipe=Pipe();
        using var worker=new PipeServer(pipe,(r,ct)=>{
            var id=r.Data.Text("operation_id")!;
            var original=new Request("x","cad_publish","s","d",1,r.Data);
            var result=new Response("x","completed",new {operation_id=id,result=new {files=new[]{files[id]}}},"s","d",1);
            return Task.FromResult(new Response(r.RequestId,"completed",new {state="completed",original_request=original,result},"s","d"));
        });
        worker.Start();
        await using var host=await McpHostProcess.StartAsync(pipe,Root(dir));
        var args=new {session_id="s",document_id="d",publish_id="b",previous_publish_id="a",layout="L",max_dimension=800};
        var result=await host.CallAsync("cad_pdf_review",args);
        Assert.True(Data(result).GetProperty("comparison").Number("changed_pixels",0)>0);
        Assert.Equal("image",result.GetProperty("content")[1].Text("type"));
        File.AppendAllText(dir.File("b.pdf")," ");
        Assert.Contains("PUBLICATION_CHANGED",(await host.CallAsync("cad_pdf_review",args)).ToString());
    }
}
