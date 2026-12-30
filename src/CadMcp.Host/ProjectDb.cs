using System.Text;
using System.Text.Json;
using CadMcp.Core;
using Microsoft.Data.Sqlite;

namespace CadMcp.Host;

// A project can outlive a CAD session. Only complete generations get public names.
internal sealed class ProjectDb : IDisposable
{
    readonly SqliteConnection db;
    public static string Hash(string text) => Portable.Hash(Encoding.UTF8.GetBytes(text));
    public ProjectDb(string file, bool write)
    {
        if (write) Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        else if (!File.Exists(file)) throw new CadFault("NO_DATABASE", "Run cad_db_sync first");
        db = new(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false, DefaultTimeout = 5,
            Mode = write ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadOnly }.ToString());
        try
        {
            db.Open();
            if (write) Run("""
                PRAGMA journal_mode=WAL;
                PRAGMA synchronous=FULL;
                CREATE TABLE IF NOT EXISTS generations(id TEXT PRIMARY KEY, revision INTEGER, units TEXT, created TEXT, catalog TEXT, civil TEXT);
                CREATE TABLE IF NOT EXISTS coverage(gen TEXT PRIMARY KEY, entities INTEGER, partial_entities INTEGER, missing_bounds INTEGER);
                CREATE TABLE IF NOT EXISTS sources(name TEXT PRIMARY KEY, gen TEXT);
                CREATE TABLE IF NOT EXISTS entities(id INTEGER PRIMARY KEY, gen TEXT, handle TEXT, layer TEXT, type TEXT, layout TEXT,
                    block TEXT, length REAL, area REAL, volume REAL, data TEXT, UNIQUE(gen,handle));
                CREATE INDEX IF NOT EXISTS by_layer ON entities(gen,layer);
                CREATE INDEX IF NOT EXISTS by_type ON entities(gen,type);
                CREATE TABLE IF NOT EXISTS attributes(entity INTEGER, tag TEXT, value TEXT);
                CREATE INDEX IF NOT EXISTS tags ON attributes(entity,tag);
                CREATE VIRTUAL TABLE IF NOT EXISTS words USING fts5(content);
                CREATE VIRTUAL TABLE IF NOT EXISTS boxes USING rtree(id,x1,x2,y1,y2);
                CREATE TRIGGER IF NOT EXISTS cleanup AFTER DELETE ON entities BEGIN
                    DELETE FROM attributes WHERE entity=old.id;
                    DELETE FROM words WHERE rowid=old.id;
                    DELETE FROM boxes WHERE id=old.id;
                END;
                CREATE TABLE IF NOT EXISTS records(kind TEXT, name TEXT, data TEXT, PRIMARY KEY(kind,name));
                """);
        }
        catch { db.Dispose(); throw; }
    }
    public void Dispose() => db.Dispose();
    SqliteCommand Command(string sql, params object?[] values)
    {
        var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        for (int i=0;i<values.Length;i++) cmd.Parameters.AddWithValue("$p"+i, values[i] ?? DBNull.Value);
        return cmd;
    }
    public void Run(string sql, params object?[] values)
    {
        using var cmd = Command(sql,values);
        cmd.ExecuteNonQuery();
    }
    public string? Scalar(string sql, params object?[] values)
    {
        using var cmd = Command(sql,values);
        return cmd.ExecuteScalar()?.ToString();
    }
    public IEnumerable<JsonElement> Rows(string sql, params object?[] values)
    {
        using var cmd = Command(sql,values);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var row = new Dictionary<string,object?>();
            for (int i=0;i<reader.FieldCount;i++)
                row.Add(reader.GetName(i),reader.IsDBNull(i)?null:reader.GetValue(i));
            yield return Wire.Element(row);
        }
    }
    public void Atomic(Action update)
    {
        Run("BEGIN IMMEDIATE");
        try { update(); Run("COMMIT"); }
        catch { Run("ROLLBACK"); throw; }
    }
    public T? Get<T>(string kind,string name) where T:class =>
        Scalar("SELECT data FROM records WHERE kind=$p0 AND name=$p1",kind,name) is {} data
            ? JsonSerializer.Deserialize<T>(data,Wire.Json) : null;
    public void Save(string kind,string name,object data) =>
        Run("INSERT OR REPLACE INTO records VALUES($p0,$p1,$p2)",kind,name,JsonSerializer.Serialize(data,Wire.Json));
    public static string Key(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length>96 || name.Any(char.IsControl))
            throw new CadFault("INVALID_NAME","Use a nonblank name of 1..96 characters");
        return name;
    }
    public void Start(string gen,long revision,string units,JsonElement catalog,JsonElement? civil) =>
        Run("INSERT INTO generations VALUES($p0,$p1,$p2,$p3,$p4,$p5)",gen,revision,units,DateTimeOffset.UtcNow.ToString("O"),catalog.GetRawText(),civil?.GetRawText());
    public bool Bound(string gen,string epoch) => Scalar("SELECT data FROM records WHERE kind='epoch' AND name=$p0",gen)==epoch;
    public void BindGeneration(string gen,string epoch) =>
        Run("INSERT OR REPLACE INTO records VALUES('epoch',$p0,$p1)",gen,epoch);

    // Caller holds BEGIN IMMEDIATE. Copy a shared generation only when a snapshot needs the old rows.
    public int Patch(string old,string fresh,long revision,string epoch,JsonElement delta,JsonElement catalog,JsonElement? civil,CancellationToken ct)
    {
        if(Source("live")!=old || !Bound(old,epoch) || Meta(old).GetProperty("revision").GetInt64()!=delta.GetProperty("since").GetInt64())
            throw new CadFault("STALE_INDEX","Base generation changed");
        var touched=delta.GetProperty("handles").EnumerateArray().Select(h=>Key(h.GetString()!)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var meta=Meta(old);
        bool shared=Scalar("SELECT name FROM sources WHERE gen=$p0 AND name!='live' LIMIT 1",old)!=null;
        string gen=shared?fresh:old;
        if(shared)
        {
            Start(gen,revision,meta.Text("units")!,catalog,civil);
            BindGeneration(gen,epoch);
            long last=0;
            while(true)
            {
                var batch=Rows("SELECT id,handle,data FROM entities WHERE gen=$p0 AND id>$p1 ORDER BY id LIMIT 128",old,last).ToArray();
                if(batch.Length==0)break;
                foreach(var row in batch)
                {
                    ct.ThrowIfCancellationRequested();
                    last=row.GetProperty("id").GetInt64();
                    if(!touched.Contains(row.Text("handle")!))Add(gen,JsonSerializer.Deserialize<JsonElement>(row.Text("data")!));
                }
            }
        }
        else
        {
            Run("UPDATE generations SET revision=$p1,created=$p2,catalog=$p3,civil=$p4 WHERE id=$p0",
                gen,revision,DateTimeOffset.UtcNow.ToString("O"),catalog.GetRawText(),civil?.GetRawText());
            foreach(var h in touched)Run("DELETE FROM entities WHERE gen=$p0 AND handle=$p1",gen,h);
        }
        foreach(var row in delta.GetProperty("entities").EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            if(!touched.Contains(row.Text("handle")!))throw new CadFault("INVALID_DELTA","Unexpected handle");
            Add(gen,row);
        }
        if(shared) Publish(gen);
        else Run("UPDATE coverage SET entities=(SELECT count(*) FROM entities WHERE gen=$p0),partial_entities=(SELECT count(*) FROM entities WHERE gen=$p0 AND coalesce(json_extract(data,'$.access'),'')!='structured'),missing_bounds=(SELECT count(*) FROM entities WHERE gen=$p0 AND json_extract(data,'$.bounds') IS NULL) WHERE gen=$p0",gen);
        return Meta(gen).GetProperty("entities").GetInt32();
    }
    public void Publish(string gen)
    {
        Run("""
            INSERT INTO coverage SELECT $p0,count(*),
              count(*) FILTER(WHERE coalesce(json_extract(data,'$.access'),'')!='structured'),
              count(*) FILTER(WHERE json_extract(data,'$.bounds') IS NULL)
            FROM entities WHERE gen=$p0
            """,gen);
        Run("INSERT OR REPLACE INTO sources VALUES('live',$p0)",gen);
        Cleanup();
    }
    public void Cleanup()
    {
        Run("DELETE FROM entities WHERE gen NOT IN (SELECT gen FROM sources)");
        Run("DELETE FROM records WHERE kind='epoch' AND name NOT IN (SELECT gen FROM sources)");
        Run("DELETE FROM coverage WHERE gen NOT IN (SELECT gen FROM sources)");
        Run("DELETE FROM generations WHERE id NOT IN (SELECT gen FROM sources)");
    }
    public string Source(string name) => Scalar("SELECT gen FROM sources WHERE name=$p0",Key(name))
        ?? throw new CadFault("SOURCE_MISSING","No completed source "+name);
    public JsonElement Meta(string gen) => Rows("""
        SELECT revision,units,created, (civil IS NOT NULL) AS civil_indexed,
            entities,partial_entities,missing_bounds
        FROM generations JOIN coverage ON gen=id WHERE id=$p0
        """,gen).Single();
    public object Snapshot(string name,long revision)
    {
        Key(name);
        if (name=="live" || Scalar("SELECT gen FROM sources WHERE name=$p0",name)!=null)
            throw new CadFault("SOURCE_EXISTS","Choose an unused snapshot name");
        string gen=Source("live");
        if (Meta(gen).GetProperty("revision").GetInt64()!=revision) throw new CadFault("STALE_INDEX","Sync before taking a snapshot");
        Run("INSERT INTO sources VALUES($p0,$p1)",name,gen);
        return new {name,revision,historical=true};
    }
    public void Add(string gen, JsonElement e)
    {
        double? Measure(string field) => e.TryGetProperty(field,out var v) && v.ValueKind==JsonValueKind.Number ? v.GetDouble() : null;
        string? block=e.Text("effective_name")??e.Text("name");
        string id=Scalar("""
            INSERT INTO entities(gen,handle,layer,type,layout,block,length,area,volume,data)
            VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8,$p9) RETURNING id
            """,gen,EditPlan.RequiredText(e,"handle"),e.Text("layer"),e.Text("type"),e.Text("layout_name"),block,
            Measure("length"),Measure("area"),Measure("volume"),e.GetRawText())!;
        if (e.TryGetProperty("attributes",out var attrs))
            foreach (var a in attrs.EnumerateObject())
                Run("INSERT INTO attributes VALUES($p0,$p1,$p2)",id,a.Name.Split(':')[0],a.Value.GetString());
        Run("INSERT INTO words(rowid,content) VALUES($p0,$p1)",id,string.Join(" ",e.Text("layer"),e.Text("type"),block,e.Text("text")));
        if (e.TryGetProperty("bounds",out var bounds))
        {
            var min=bounds.GetProperty("min"); var max=bounds.GetProperty("max");
            Run("INSERT INTO boxes VALUES($p0,$p1,$p2,$p3,$p4)",id,min[0].GetDouble(),max[0].GetDouble(),min[1].GetDouble(),max[1].GetDouble());
        }
    }

    public object Query(string gen,string filter,string? group,int offset,int limit)
    {
        var values=new List<object?> { gen };
        string Bind(object? v) { values.Add(v); return "$p"+(values.Count-1); }
        var clauses=new List<string>{"gen=$p0"};
        using var parsed=JsonDocument.Parse(filter);
        var f=parsed.RootElement;
        foreach (var p in f.EnumerateObject())
        {
            switch (p.Name)
            {
                case "layer": case "type": case "layout": case "block": case "handle":
                    clauses.Add(p.Name+"="+Bind(p.Value.GetString())); break;
                case "text":
                    string term=Key(p.Value.GetString()!).Replace("\"","\"\"");
                    clauses.Add("id IN (SELECT rowid FROM words WHERE words MATCH "+Bind("\""+term+"\"")+")"); break;
                case "bounds":
                    var b=p.Value.EnumerateArray().Select(x=>x.GetDouble()).ToArray();
                    if(b.Length!=4 || b.Any(v=>!double.IsFinite(v)) || b[0]>b[2] || b[1]>b[3]) throw new CadFault("INVALID_BOUNDS","[xmin,ymin,xmax,ymax]");
                    clauses.Add($"id IN (SELECT id FROM boxes WHERE x2>={Bind(b[0])} AND y2>={Bind(b[1])} AND x1<={Bind(b[2])} AND y1<={Bind(b[3])})"); break;
                case "tag":
                    var tag=Bind(p.Value.GetString());
                    clauses.Add($"EXISTS(SELECT 1 FROM attributes WHERE entity=entities.id AND tag={tag}"+
                        (f.Text("value") is {} v?" AND value="+Bind(v):"")+")");break;
                case "value" when f.Text("tag")!=null:break;
                default: throw new CadFault("INVALID_FILTER",p.Name);
            }
        }
        string where=" FROM entities WHERE "+string.Join(" AND ",clauses);
        if(group!=null && group is not ("type" or "layer" or "layout" or "block")) throw new CadFault("INVALID_GROUP",group);
        string sql=group==null ? "SELECT handle,layer,type,layout,block,length,area,volume,json_extract(data,'$.text') AS text,json_extract(data,'$.access') AS access"+where+" ORDER BY handle"
            : $"SELECT {group} AS category,count(*) AS count,sum(length) AS length,count(length) AS lengths,sum(area) AS area,count(area) AS areas,sum(volume) AS volume,count(volume) AS volumes"+where+$" GROUP BY {group} ORDER BY {group}";
        return Page(sql,values,offset,limit);
    }
    public object Diff(string a,string b,int offset,int limit) => Page("""
        SELECT coalesce(x.handle,y.handle) AS handle,CASE WHEN x.handle IS NULL THEN 'added'
          WHEN y.handle IS NULL THEN 'removed' ELSE 'changed' END AS change,
          x.layer AS old_layer,y.layer AS new_layer,x.type AS old_type,y.type AS new_type
        FROM (SELECT * FROM entities WHERE gen=$p0) x FULL OUTER JOIN
             (SELECT * FROM entities WHERE gen=$p1) y ON x.handle=y.handle
        WHERE x.data IS NOT y.data ORDER BY 1
        """,[a,b],offset,limit);
    object Page(string sql,List<object?> args,int offset,int limit)
    {
        if(offset<0 || limit is <1 or >200) throw new CadFault("INVALID_PAGE","offset >= 0, limit 1..200");
        var rows=new List<JsonElement>();
        int bytes=0;
        foreach(var row in Rows(sql+" LIMIT "+(limit+1)+" OFFSET "+offset,args.ToArray()))
        {
            bytes+=row.GetRawText().Length;
            if(rows.Count==limit || bytes>512*1024)
            {
                if(rows.Count==0)throw new CadFault("ROW_TOO_LARGE","Use cad_entity_get for large objects");
                return new {rows,next_offset=checked(offset+rows.Count)};
            }
            rows.Add(row);
        }
        return new {rows};
    }
}
