using System.ComponentModel;
using System.Text.Json;
using CadMcp.Core;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SkiaSharp;

namespace CadMcp.Host;

public sealed partial class CadTools
{
    [McpServerTool(Name="cad_pdf_review",ReadOnly=true)]
    [Description("Verify one published sheet against its completed cad_publish receipt and render it. Optionally compare the same layout to previous_publish_id. Red pixels mark raster differences. Historical output, not current DWG proof.")]
    public static async Task<CallToolResult> PdfReview(string session_id,string document_id,string publish_id,string layout,CancellationToken ct,
        string? previous_publish_id=null,int max_dimension=1600)
    {
        try
        {
            async Task<(JsonElement Data,ImageContentBlock Image)> Sheet(string id)
            {
                var (_,result)=await Receipt(session_id,document_id,id,"cad_publish",ct);
                var files=Wire.Element(result.Data!).GetProperty("result").GetProperty("files");
                var matches=files.EnumerateArray().Where(x=>string.Equals(x.Text("layout"),layout,StringComparison.OrdinalIgnoreCase)).ToArray();
                if(matches.Length!=1) throw new CadFault("LAYOUT_MISSING","Expected one published sheet for "+layout);
                var file=matches[0];
                var page=PdfReferences.Read(EditPlan.RequiredText(file,"path"),1,0,1,true,max_dimension,true,null,EditPlan.RequiredText(file,"sha256"));
                var data=JsonSerializer.Deserialize<JsonElement>(((TextContentBlock)page.Content[0]).Text);
                if(data.Number("page_count",0)!=1 || page.Content.Count!=2)throw new CadFault("PDF_UNVERIFIED","Expected one renderable page");
                return (data,(ImageContentBlock)page.Content[1]);
            }
            var current=await Sheet(publish_id);
            ImageContentBlock image=current.Image;
            object? comparison=null;
            if(previous_publish_id!=null)
            {
                var previous=await Sheet(previous_publish_id);
                using var a=SKBitmap.Decode(previous.Image.DecodedData.ToArray());
                using var b=SKBitmap.Decode(current.Image.DecodedData.ToArray());
                if(a.Width!=b.Width || a.Height!=b.Height || new[]{"width_points","height_points"}.Any(k=>
                    previous.Data.GetProperty(k).GetDouble()!=current.Data.GetProperty(k).GetDouble()))
                    throw new CadFault("PAGE_SIZE_CHANGED","Sheet dimensions differ. Compare separately.");
                var old=a.Pixels;var pixels=b.Pixels;int changed=0;
                for(int i=0;i<pixels.Length;i++)
                {
                    if((i&65535)==0)ct.ThrowIfCancellationRequested();
                    if(pixels[i]==old[i])continue;
                    pixels[i]=SKColors.Red;changed++;
                }
                b.Pixels=pixels;
                using var png=b.Encode(SKEncodedImageFormat.Png,100);
                image=ImageContentBlock.FromBytes(png.ToArray(),"image/png");
                comparison=new {previous_publish_id,previous_sha256=previous.Data.Text("sha256"),changed_pixels=changed,total_pixels=pixels.Length,
                    evidence="Raster comparison at requested resolution only",overlay=PreviewFiles.Save(Guid.NewGuid().ToString("N"),png.ToArray())};
            }
            return new(){Content=[new TextContentBlock{Text=JsonSerializer.Serialize(new {publish_id,layout,hash_verified=true,
                historical=true,page=current.Data,comparison},Wire.Json)},image]};
        }
        catch(Exception ex) when(ex is not OutOfMemoryException)
        { return HostError(ex is CadFault fault?fault.Code:"PDF_UNVERIFIED",ex.Message); }
    }
}
