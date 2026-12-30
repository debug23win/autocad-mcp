using System.Text.Json;

namespace CadMcp.Core;

public sealed record StationGrid(double[] Stations,double[] Offsets,string? Profile,string? Surface)
{
    public static StationGrid Parse(string json)
    {
        using var document=JsonDocument.Parse(json);
        var x=document.RootElement;
        var invalid=new CadFault("INVALID_STATIONS","Provide finite start <= end, positive step, 1..100 offsets and <=2000 locations");
        if(x.ValueKind!=JsonValueKind.Object || x.EnumerateObject().Any(p=>p.Name is not ("start" or "end" or "step" or "offsets" or "profile_handle" or "surface_handle")))throw invalid;
        double Read(JsonElement v)=>v.ValueKind==JsonValueKind.Number && v.TryGetDouble(out double n) && double.IsFinite(n)?n:throw invalid;
        double Field(string key)=>x.TryGetProperty(key,out var v)?Read(v):throw invalid;
        double start=Field("start"),end=Field("end"),step=Field("step");
        double[] offsets=x.TryGetProperty("offsets",out var o)
            ?o.ValueKind==JsonValueKind.Array?o.EnumerateArray().Take(101).Select(Read).ToArray():throw invalid:[0];
        if(start>end || step<=0 || offsets.Length is 0 or >100 || offsets.Distinct().Count()!=offsets.Length) throw invalid;
        var stations=new List<double>{start};
        for(int i=1;stations[^1]<end;i++)
        {
            double next=Math.Min(end,start+i*step);
            if(!double.IsFinite(next)||next<=stations[^1] || (stations.Count+1)*offsets.Length>2000)throw invalid;
            stations.Add(end-next<=Math.Abs(step)*1e-10?end:next);
        }
        return new(stations.ToArray(),offsets,x.Text("profile_handle"),x.Text("surface_handle"));
    }
}
