using System.Text.Json;
using CadMcp.Core;

namespace CadMcp.Host;

// The built-in form-3 template only. A project may impose additional rules.
internal sealed class FormAudit(HashSet<string>? layouts,Action<string,string?,object,string?,bool> issue)
{
    readonly HashSet<string> found=new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> numbers=new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string,int> totals=new(StringComparer.OrdinalIgnoreCase);
    public string[] Manual=>["Шрифт и читаемость по ГОСТ 2.304","Подписи, даты и полномочия","Условные обозначения и состав комплекта","Печать и масштаб видовых экранов"];
    static bool Near(double a,double b)=>Math.Abs(a-b)<0.01;
    public void Inspect(JsonElement e)
    {
        string? h=e.Text("handle");
        void Check(string rule,object expected,string? value,bool incomplete=false)=>issue("spds."+rule,h,expected,value,incomplete);
        var layout=e.Text("layout_name");
        if(e.Text("space")=="paper" && layouts!=null && !layouts.Contains(layout!))return;
        if(e.Text("dxf_name")=="DIMENSION")
        {
            if(!e.TryGetProperty("effective_dimension_style",out var style))Check("5.4.style","effective","missing",true);
            else
            {
                if(style.TryGetProperty("paper_height",out var height))
                {
                    if(!new[]{1.8,2.5,3.5,5,7,10,14,20,28,40}.Any(v=>Near(height.GetDouble(),v)))
                        Check("2.304.height","standard nominal height",height.ToString());
                }
                else Check("2.304.height","effective height",null,true);
                if(e.Text("type") is "AlignedDimension" or "RotatedDimension")
                {
                    if(!style.TryGetProperty("tick_length",out var tick))Check("5.4.tick","2..4 mm",null,true);
                    else if(tick.GetDouble() is <2 or >4)Check("5.4.tick","2..4 mm",tick.ToString());
                    if(style.TryGetProperty("extension",out var ext) && ext.GetDouble() is <1 or >3)
                        Check("5.4.extension","1..3 mm",ext.ToString());
                }
            }
            if(e.Text("text_override") is {Length:>0} txt && !txt.Contains("<>",StringComparison.Ordinal))
                Check("measurement","native measurement",txt,true);
        }
        if(e.Text("name")?.StartsWith("CADMCP_SPDS_FORM3_",StringComparison.OrdinalIgnoreCase)!=true)return;
        if(layout==null || e.Text("space")!="paper"){Check("form3.layout","paper",layout);return;}
        if(!found.Add(layout))Check("form3.duplicate","one per layout",layout);
        if(!e.TryGetProperty("attributes",out var attrs)){Check("form3.attributes","readable",null,true);return;}
        var values=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach(var pair in attrs.EnumerateObject())
        {
            var tag=pair.Name.Split(':')[0];
            if(!values.TryAdd(tag,pair.Value.GetString()?.Trim()??""))Check("form3.tag","unique",tag);
        }
        foreach(var key in new[]{"DESIGNATION","PROJECT","DRAWING_TITLE","ORGANIZATION","STAGE","SHEET","SHEETS","FORMAT"})
            if(string.IsNullOrWhiteSpace(values.GetValueOrDefault(key)))Check("form3."+key,"nonempty",null);
        string code=values.GetValueOrDefault("DESIGNATION")??"";
        if(!int.TryParse(values.GetValueOrDefault("SHEET"),out int n) || !int.TryParse(values.GetValueOrDefault("SHEETS"),out int total) || n<1 || n>total)
            Check("form3.number","1 <= sheet <= sheets",values.GetValueOrDefault("SHEET"));
        else
        {
            if(!numbers.Add(code+"|"+n))Check("form3.sheet","unique within designation",n.ToString());
            if(!totals.TryAdd(code,total) && totals[code]!=total)Check("form3.total",totals[code],total.ToString());
        }
        var format=values.GetValueOrDefault("FORMAT")?.Split(' ').Last().ToUpperInvariant().Replace('А','A');
        var (w,l)=format switch{"A0"=>(841,1189),"A1"=>(594,841),"A2"=>(420,594),"A3"=>(297,420),"A4"=>(210,297),_=>(0,0)};
        if(w==0){Check("2.301.format","A0..A4",format,true);return;}
        if(!e.TryGetProperty("form_lines",out var lines) || lines.GetArrayLength()>500)
        {Check("form3.lines","readable frame",null,true);return;}
        var segments=lines.EnumerateArray().Select(a=>a.EnumerateArray().Select(v=>v.GetDouble()).ToArray()).ToArray();
        bool Edge(double x,double y,double a,double b)=>segments.Any(s=>s.Length==4 &&
            (Near(s[0],x)&&Near(s[1],y)&&Near(s[2],a)&&Near(s[3],b) ||
             Near(s[2],x)&&Near(s[3],y)&&Near(s[0],a)&&Near(s[1],b)));
        bool Frame(int width,int height)=>Edge(20,5,width-5,5)&&Edge(width-5,5,width-5,height-5)
            && Edge(width-5,height-5,20,height-5)&&Edge(20,height-5,20,5);
        if(Frame(l,w))(w,l)=(l,w);
        if(!Frame(w,l))Check("form3.frame","20/5/5/5 mm",format);
        else
        {
            if(format=="A4" && w>l)Check("form3.orientation","portrait","landscape");
            if(!Edge(w-190,5,w-190,60)||!Edge(w-190,60,w-5,60))Check("form3.stamp","185 x 55 mm",format);
        }
    }
    public void Finish()
    {
        if(layouts==null)issue("spds.coverage",null,"explicit drawing sheet list","layouts missing",true);
        else foreach(var name in layouts.Except(found,StringComparer.OrdinalIgnoreCase))
            issue("spds.form3.missing",null,"CADMCP_SPDS_FORM3_*",name,false);
    }
}
