using System.ComponentModel;
using System.Text.Json;
using CadMcp.Core;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace CadMcp.Host;

public sealed partial class CadTools
{
    static readonly Dictionary<string,string> Terms=new()
    {
        ["fillet"]="скругл сопряж угол",["chamfer"]="фаск",["line"]="лини отрез",["polyline"]="полилин контур",
        ["rectangle"]="прямоуголь",["circle"]="окруж круг",["arc"]="дуг",["move"]="сдвин перенес перемест",
        ["copy"]="копир",["rotate"]="повор поверн",["mirror"]="отраз зеркал",["erase"]="удал стер",
        ["text"]="текст надпис",["text_replace"]="замен текст",["layer"]="сло",["block"]="встав блок атрибут",
        ["dimension_aligned"]="размер",["hatch"]="штрих",["spds_sheet"]="рамк штамп лист спдс",["table_create"]="таблиц",
        ["cad_vertical_get"]="землян работ выемк насып пикет сечен коридор объем ведомост civil",
        ["cad_takeoff"]="ведомост материал длин количеств",["cad_search"]="найд поис объект чертеж",
        ["cad_db_query"]="баз индекс атрибут",["cad_db_aggregate"]="сумм групп итог подсчет",
        ["cad_db_sync"]="индекс обнов синхрон",["cad_db_snapshot"]="снимок ревиз",["cad_db_diff"]="сравн снимк",
        ["cad_standard_check"]="стандарт провер регламент штамп гост",["cad_verify"]="провер геометр измер",
        ["cad_review"]="ошибк пересеч дубликат",["cad_focus"]="выдел",["cad_publish"]="опублик печат выпуск",
        ["cad_pdf_review"]="сравн пдф pdf выпуск",["cad_drawing_diff"]="различ сравн чертеж dwg",
        ["cad_knowledge_search"]="опыт проверенн рецепт",["cad_recipe"]="рецепт сценар",["cad_job"]="продолж задач пакет"
    };
    [McpServerTool(Name="cad_find",ReadOnly=true)]
    [Description("Search advertised tools and permitted edit actions using Russian stems or English names, e.g. скругли угол, объёмы выемки по пикетам. Discovery only.")]
    public static object Find(string query,int limit=5)
    {
        if(limit is <1 or >10 || query.Length>250) throw new CadFault("INVALID_QUERY","1..10 hits, up to 250 characters");
        var names=ToolProfiles.Create(ToolProfiles.Current).Select(t=>t.ProtocolTool.Name)
            .Where(n=>!CadAccess.ReadOnly || CadOperations.HelperAllowed.Contains(n)||CadOperations.HostTools.Contains(n)).ToHashSet();
        var q=query.ToLowerInvariant().Replace('ё','е').Trim();
        var words=q.Split([' ',',','.','-','_'],StringSplitOptions.RemoveEmptyEntries);
        int Rank(string key)
        {
            if(q==key)return 1000;
            if(q.Contains('_'))return 0;
            var terms=(key.Replace('_',' ')+" "+Terms.GetValueOrDefault(key)).Split(' ',StringSplitOptions.RemoveEmptyEntries);
            return words.Where(w=>w.Length>=3).Sum(w=>terms.Any(t=>t==w)?4:terms.Any(t=>w.StartsWith(t,StringComparison.Ordinal)&&t.Length>=3)?3:0);
        }
        var keys=names.Contains("cad_edit")?names.Concat(EditPlan.Fields.Keys):names;
        return new {matches=keys.Select(key=>(key,score:Rank(key))).Where(x=>x.score>0).OrderByDescending(x=>x.score)
            .ThenBy(x=>x.key,StringComparer.Ordinal).Take(limit).Select(x=>EditPlan.Fields.TryGetValue(x.key,out var fields)
                ?(object)new {tool="cad_edit",op=x.key,fields,previewable=!EditPlan.IsNonAtomic(x.key),help="cad_edit_help"}
                :new {tool=x.key,schema="tools/list"}).ToArray()};
    }

    [McpServerTool(Name="cad_standard_check",ReadOnly=true)]
    [Description("Check a synced source against project rules_json {version, profile?:gost_spds_form3, layers?:[allowed names], dimension_styles?:[names], stamps?:{block:[required nonblank tags]}, layouts?:[required sheet names]}. Checks top-level entities only. Use handles with cad_focus. No certification.")]
    public static Task<CallToolResult> StandardCheck(string session_id,string document_id,string rules_json,CancellationToken ct,string source="live") =>
        Indexed(session_id,document_id,source,ct,(db,g)=>CheckStandard(db,g,rules_json,ct));

    internal static object CheckStandard(ProjectDb db,string gen,string json,CancellationToken ct)
    {
        using var doc=JsonDocument.Parse(json);
        var profile=doc.RootElement;
        var version=ProjectDb.Key(EditPlan.RequiredText(profile,"version"));
        var cmp=StringComparer.OrdinalIgnoreCase;
        HashSet<string> Names(JsonElement a)
        {
            var set=a.EnumerateArray().Select(v=>ProjectDb.Key(v.GetString()!)).ToHashSet(cmp);
            if(set.Count is 0 or >500) throw new CadFault("INVALID_RULES","Use 1..500 names");
            return set;
        }
        HashSet<string>? layers=null,styles=null,layouts=null;
        bool gost=false;
        var stamps=new Dictionary<string,HashSet<string>>(cmp);
        foreach(var p in profile.EnumerateObject())
            switch(p.Name)
            {
                case "version": break;
                case "profile" when p.Value.GetString()=="gost_spds_form3":gost=true;break;
                case "layers":layers=Names(p.Value);break;
                case "dimension_styles":styles=Names(p.Value);break;
                case "layouts":layouts=Names(p.Value);break;
                case "stamps":foreach(var item in p.Value.EnumerateObject())stamps.Add(ProjectDb.Key(item.Name),Names(item.Value)); break;
                default:throw new CadFault("INVALID_RULES",p.Name);
            }
        if(!gost && stamps.Count==0 && (layouts!=null || layers==null && styles==null))
            throw new CadFault("INVALID_RULES","Supply at least one rule. layouts requires stamps.");
        var required=stamps.Keys.SelectMany(k=>(layouts??new HashSet<string>{"*"}).Select(l=>k+"\n"+l)).ToHashSet(cmp);
        int errors=0,unknown=0,checkedCount=0;
        var findings=new List<object>();
        void Issue(string rule,string? handle,object expected,string? actual,bool incomplete=false)
        {
            if(incomplete)unknown++;else errors++;
            if(findings.Count<500)findings.Add(new {rule,handle,expected,actual,incomplete});
        }
        var audit=gost?new FormAudit(layouts,Issue):null;
        foreach(var row in db.Rows("SELECT data FROM entities WHERE gen=$p0 ORDER BY handle",gen))
        {
            ct.ThrowIfCancellationRequested();
            using var parsed=JsonDocument.Parse(row.Text("data")!);
            var e=parsed.RootElement;
            var h=e.Text("handle");
            checkedCount++;
            if(e.Text("read_error")!=null || e.TryGetProperty("is_xref",out var x) && x.GetBoolean())
            { Issue("coverage",h,"readable local entity",e.Text("read_error")??"xref",true);continue; }
            audit?.Inspect(e);
            if(layers!=null && !layers.Contains(e.Text("layer")!))Issue("layers",h,"allowed layer",e.Text("layer"));
            if(styles!=null && (e.Text("type")?.EndsWith("Dimension",StringComparison.Ordinal)==true || e.Text("dxf_name")=="DIMENSION")
                && !styles.Contains(e.Text("dimension_style")!))
                Issue("dimension_styles",h,"allowed dimension style",e.Text("dimension_style"),e.Text("dimension_style")==null);
            if((e.Text("effective_name")??e.Text("name")) is not {} block || !stamps.TryGetValue(block,out var tags)) continue;
            var layout=e.Text("layout_name");
            if(layouts!=null && !layouts.Contains(layout!)) continue;
            required.Remove(block+"\n"+(layouts==null?"*":layout));
            if(!e.TryGetProperty("attributes",out var attrs)){Issue("stamps",h,block,"attributes unavailable",true);continue;}
            foreach(var tag in tags)
                if(!attrs.EnumerateObject().Any(a=>cmp.Equals(a.Name.Split(':')[0],tag)&&!string.IsNullOrWhiteSpace(a.Value.GetString())))
                    Issue("stamps."+block,h,tag,"missing or empty");
        }
        audit?.Finish();
        foreach(var missing in required) Issue("stamps",null,missing.Split('\n'),"not found",unknown>0);
        return new {version,state=errors>0?"failed":unknown>0?"unverified":"passed",errors,unknown,checked_entities=checkedCount,
            complete=unknown==0,manual_review=audit?.Manual,findings,truncated=errors+unknown>findings.Count};
    }
}
