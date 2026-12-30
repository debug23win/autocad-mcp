namespace CadMcp.Core;

// Collapse repeated references before propagating quantities through the definition DAG.
public static class AssemblyInventory
{
    public sealed record Part(string Handle,string Name,bool External,int Entities,IReadOnlyDictionary<string,long> Children);
    public sealed record Row(string Handle,string Name,long Instances,long DirectEntities,bool External);

    public static Row[] Count(string root,long multiplicity,IReadOnlyDictionary<string,Part> parts,CancellationToken ct)
    {
        var incoming=parts.Keys.ToDictionary(k=>k,_=>0);
        var quantities=parts.Keys.ToDictionary(k=>k,_=>0L);
        quantities[root]=multiplicity;
        foreach(var node in parts.Values)
            foreach(var key in node.Children.Keys) incoming[key]++;
        var queue=new Queue<string>(incoming.Where(p=>p.Value==0).Select(p=>p.Key));
        var result=new List<Row>();
        try
        {
            checked
            {
                while(queue.TryDequeue(out var key))
                {
                    ct.ThrowIfCancellationRequested();
                    var node=parts[key];
                    long count=quantities[key];
                    result.Add(new(key,node.Name,count,count*node.Entities,node.External));
                    foreach(var (child,n) in node.Children)
                    {
                        quantities[child]+=count*n;
                        if(--incoming[child]==0)queue.Enqueue(child);
                    }
                }
            }
        }
        catch(OverflowException){throw new CadFault("ASSEMBLY_OVERFLOW","Quantity exceeds Int64");}
        if(result.Count!=parts.Count)throw new CadFault("ASSEMBLY_CYCLE","Recursive block references");
        return result.OrderBy(r=>r.Handle,StringComparer.Ordinal).ToArray();
    }
}
