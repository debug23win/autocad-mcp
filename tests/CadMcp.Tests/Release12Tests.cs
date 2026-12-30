using System.Text.Json;
using CadMcp.Core;
using CadMcp.Host;
using CadMcp.Providers;

namespace CadMcp.Tests;

public class Release12Tests
{
    [Fact]
    public void Delta_keeps_snapshots_deletes_stale_spatial_and_fts_rows_and_rolls_back()
    {
        using var dir=new TempFolder();
        using var db=new ProjectDb(dir.File("drawing.db"),true);
        JsonElement Item(string handle,string text,int x)=>Wire.Element(new {handle,text,layer="A",type="Line",access="structured",bounds=new {min=new[]{x,0},max=new[]{x+1,1}}});
        var catalog=Wire.Element(new{});
        db.Start("a",1,"mm",catalog,null);
        db.Add("a",Item("1","old",0));db.Add("a",Item("2","keep",1));
        db.BindGeneration("a","s");db.Publish("a");db.Snapshot("before",1);
        var first=Wire.Element(new {since=1,handles=new[]{"1","3"},entities=new[]{Item("3","new",3)}});
        db.Atomic(()=>db.Patch("a","b",2,"s",first,catalog,null,default));
        Assert.Equal("a",db.Source("before"));
        Assert.Equal(2,db.Meta("b").Number("entities",0));
        Assert.False(db.Bound("b","other"));
        var second=Wire.Element(new {since=2,handles=new[]{"3"},entities=new[]{Item("3","updated",8)}});
        db.Atomic(()=>db.Patch("b","c",3,"s",second,catalog,null,default));
        Assert.Equal("0",db.Scalar("SELECT count(*) FROM words WHERE words MATCH 'new'"));
        Assert.Equal("0",db.Scalar("SELECT count(*) FROM boxes WHERE x1=3"));
        var invalid=Wire.Element(new {since=3,handles=new[]{"3"},entities=new[]{Item("4","bad",9)}});
        Assert.Throws<CadFault>(()=>db.Atomic(()=>db.Patch("b","d",4,"s",invalid,catalog,null,default)));
        Assert.Equal("1",db.Scalar("SELECT count(*) FROM words WHERE words MATCH 'updated'"));
    }

    [Fact]
    public async Task Reopen_at_identical_revision_retains_history_but_requires_live_sync()
    {
        using var dir=new TempFolder();
        string pipe=Guid.NewGuid().ToString("N");
        var fingerprint=Guid.NewGuid();
        using var worker=new PipeServer(pipe,(r,ct)=>Task.FromResult(new Response(r.RequestId,"completed",r.Operation switch
        {
            "cad_context"=>new {project_key="stable",fingerprint,units="Millimeters"},
            "cad_search" when r.Data.Text("options_json")!.Contains("index_since")=>new {since=1,complete=true,handles=Array.Empty<string>(),entities=Array.Empty<string>()},
            "cad_search"=>new {total=1,entities=new[]{new {handle="A",type="Line",layer=r.SessionId}}},
            _=>new {}
        },r.SessionId,r.DocumentId,1)));
        worker.Start();
        await using var host=await McpHostProcess.StartAsync(pipe,new Dictionary<string,string>{{"CAD_MCP_WORKFLOW_DIR",dir.Path}});
        async Task<JsonElement> Sync(string session_id,string operation_id)
        {
            var r=await host.CallAsync("cad_db_sync",new {session_id,operation_id,document_id="d",expected_revision=1});
            return JsonSerializer.Deserialize<JsonElement>(r.GetProperty("content")[0].Text("text")!);
        }
        Assert.Equal("full",(await Sync("s1","start")).Text("mode"));
        Assert.Equal("incremental",(await Sync("s1","patch")).Text("mode"));
        var scope=new {session_id="s2",document_id="d"};
        Assert.Contains("STALE_INDEX",(await host.CallAsync("cad_db_query",scope)).ToString());
        Assert.Equal("full",(await Sync("s2","reopen")).Text("mode"));
        Assert.Contains("session-",(await host.CallAsync("cad_db_status",scope)).ToString());
        Assert.Contains("s2",(await host.CallAsync("cad_db_query",scope)).ToString());
    }

    [Fact]
    public void Huge_inventory_counts_shared_subassemblies_without_expansion_and_rejects_cycles()
    {
        var parts=new Dictionary<string,AssemblyInventory.Part>();
        for(int i=9999;i>=0;i--)
        {
            string key=i.ToString();
            var children=new Dictionary<string,long>();
            if(i<9999)children.Add((i+1).ToString(),i==0?20000:1);
            if(i==0)children.Add("9999",3);
            parts[key]=new(key,key,false,2,children);
        }
        var rows=AssemblyInventory.Count("0",1,parts,default);
        Assert.Equal(10000,rows.Length);
        Assert.Equal(40006,rows.Single(r=>r.Handle=="9999").DirectEntities);
        parts["9999"]=new("9999","recursive",false,1,new Dictionary<string,long>{{"0",1}});
        Assert.Throws<CadFault>(()=>AssemblyInventory.Count("0",1,parts,default));
    }

    [Fact]
    public void Civil_grid_includes_end_and_rejects_runaway_counts()
    {
        var grid=StationGrid.Parse("""{"start":10,"end":21,"step":5,"offsets":[-2,0,2]}""");
        Assert.Equal(new double[]{10,15,20,21},grid.Stations);
        Assert.Throws<CadFault>(()=>StationGrid.Parse("""{"start":0,"end":5000,"step":1}"""));
        Assert.Throws<CadFault>(()=>StationGrid.Parse("""{"start":1,"end":2,"step":0}"""));
        EditPlan.Parse("""[{"op":"civil_corridor_rebuild","handle":"A2"}]""");
        Assert.True(EditPlan.IsNonAtomic("civil_corridor_rebuild"));
    }

    [Fact]
    public void Semantic_search_matches_bilingual_concepts_and_ignores_invalid_vectors()
    {
        var q=EngineeringSearch.Terms("ведомость стальных ригелей");
        Assert.True(EngineeringSearch.Similarity(q,"steel beam schedule")>EngineeringSearch.Similarity(q,"схема трубопровода"));
        Assert.Equal(1,EngineeringSearch.Cosine([1,2],[1,2]),5);
        Assert.Equal(0,EngineeringSearch.Cosine([1],[0]));
        Assert.Equal(0,EngineeringSearch.Cosine([1,2],[1]));
    }

    [Fact]
    public void Form3_checks_actual_frame_and_sheet_numbers()
    {
        var errors=new List<string>();
        var audit=new FormAudit(["L"],(rule,h,expect,actual,incomplete)=>errors.Add(rule));
        object attributes=new {DESIGNATION="01",PROJECT="P",DRAWING_TITLE="T",ORGANIZATION="O",STAGE="Р",SHEET="1",SHEETS="1",FORMAT="Формат А4"};
        var frame=new {name="CADMCP_SPDS_FORM3_abc",attributes,space="paper",layout_name="L",handle="3",
            form_lines=new int[][]{[20,5,205,5],[205,5,205,292],[205,292,20,292],[20,292,20,5],[20,5,20,60],[20,60,205,60]}};
        audit.Inspect(Wire.Element(frame));audit.Finish();
        Assert.Empty(errors);
        audit.Inspect(Wire.Element(frame with {form_lines=Array.Empty<int[]>()}));
        Assert.Contains("spds.form3.frame",errors);
        Assert.Contains("spds.form3.sheet",errors);
        Assert.Contains("spds.form3.duplicate",errors);
    }

    [Fact]
    public void Installed_codex_uses_desktop_versions_and_preserves_manual_paths()
    {
        using var dir=new TempFolder();
        var desktop=dir.File(Path.Combine("OpenAI","Codex","bin","123","codex.exe"));
        Directory.CreateDirectory(Path.GetDirectoryName(desktop)!);
        File.WriteAllText(desktop,"fixture");
        var candidates=InstalledCodex.Candidates(dir.Path,dir.Path,[".","relative"]).ToArray();
        Assert.Contains(desktop,candidates);
        Assert.All(candidates,p=>Assert.True(Path.IsPathFullyQualified(p)));
        Assert.Equal(new Version(0,170,2),InstalledCodex.ParseVersion("warning 9.1.1\ncodex-cli 0.170.2\n"));
        Assert.Null(InstalledCodex.ParseVersion("other 1.0.0"));
        Assert.Equal(desktop,InstalledCodex.Resolve(desktop));
    }
}
