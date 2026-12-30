using System.Net.Http.Json;
using System.Text.RegularExpressions;
using CadMcp.Core;

namespace CadMcp.Host;

internal static class EngineeringSearch
{
    static readonly string[] Concepts=[
        "circle окруж кругл кольц ring радиус диаметр radius diameter", "line отрез лини segment",
        "polyline полилин контур path", "rectangle прямоуголь рамк frame","fillet скругл сопряж",
        "hole отверст сверлен boring","plate пластин плит slab","steel стал метал",
        "beam балк ригел двутавр girder","column колон стойк опор","pipe труб водопров pipeline",
        "rebar армир арматур reinforcement","foundation фундамент основан pile свайн","wall стен перегород",
        "stair лестни ступен марш","bolt болт крепеж анкер fastener","weld свар шов",
        "block блок встав insert","assembly сборк конструк узел узла node",
        "earthwork насып выемк грунт земляны excavation","alignment трасс пикет осев",
        "sheet лист штамп формат spds спдс оформл","table ведомост спецификац таблиц schedule",
        "dimension размер засечк dimstyle","text надпис текст аннотац label","layer слой слоя слое",
        "hatch штрихов","solid объем тел extrude выдавл","move сдвиг перенос перемещ",
        "copy копир тираж","array массив повтор"
    ];
    static readonly (string Stem,string Key)[] Roots=Concepts.SelectMany(c=>c.Split(' ').Select(s=>(Stem:s,Key:c.Split(' ')[0])))
        .OrderByDescending(t=>t.Stem.Length).ToArray();
    public static Dictionary<string,double> Terms(string text)
    {
        var terms=new Dictionary<string,double>();
        foreach(Match match in Regex.Matches(text.ToLowerInvariant().Replace('ё','е'),@"[\p{L}\p{Nd}]+"))
        {
            string word=match.Value;
            if(word.Length<2)continue;
            var concept=Roots.FirstOrDefault(t=>word==t.Stem || t.Stem[0]>127 && word.StartsWith(t.Stem,StringComparison.Ordinal)).Key;
            terms[concept??word]=concept==null?1:2;
        }
        return terms;
    }
    public static double Similarity(Dictionary<string,double> q,string text)
    {
        var t=Terms(text);
        double dot=q.Sum(x=>x.Value*t.GetValueOrDefault(x.Key));
        return dot==0?0:dot/Math.Sqrt(q.Values.Sum(n=>n*n)*t.Values.Sum(n=>n*n));
    }
    public static double Cosine(float[] q,float[] v)
    {
        if(q.Length==0 || q.Length!=v.Length)return 0;
        double a=0,b=0,dot=0;
        for(int i=0;i<q.Length;i++){a+=(double)q[i]*q[i];b+=(double)v[i]*v[i];dot+=(double)q[i]*v[i];}
        return a*b>0 && double.IsFinite(a*b)?dot/Math.Sqrt(a*b):0;
    }
    static readonly HttpClient Local=new(new HttpClientHandler{UseProxy=false,AllowAutoRedirect=false})
        {Timeout=TimeSpan.FromSeconds(30),MaxResponseContentBufferSize=1024*1024};
    public static string? Model=>Environment.GetEnvironmentVariable("CAD_MCP_EMBED_MODEL") is {Length:>0} m?m:null;
    public static async Task<float[]?> Vector(string text,CancellationToken ct)
    {
        if(Model==null || text.Length==0)return null;
        try
        {
            using var response=await Local.PostAsJsonAsync("http://127.0.0.1:11434/api/embed",new {model=Model,input=text,truncate=false},ct);
            response.EnsureSuccessStatusCode();
            var data=await response.Content.ReadFromJsonAsync<Embedding>(ct);
            if(data?.Embeddings is [var vector] && vector is {Length:>0 and <=8192} && Cosine(vector,vector)>0)return vector;
            throw new CadFault("INVALID_EMBEDDING","Expected a nonzero embedding");
        }
        catch(Exception e) when(!ct.IsCancellationRequested && e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {throw new CadFault("EMBEDDING_UNAVAILABLE","Check the configured local Ollama model. "+e.Message);}
    }
    sealed record Embedding(float[][] Embeddings);
}
