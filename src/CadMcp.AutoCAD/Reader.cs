using System.Text.Json;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using CadMcp.Core;

namespace CadMcp.AutoCAD;

internal static class Reader
{
    private static double[] P(Point3d p) => [p.X, p.Y, p.Z];
    public static JsonElement Read(Entity e, Transaction tr, JsonElement options = default, CancellationToken ct = default)
    {
        var item = new Dictionary<string, object?>
        {
            ["handle"] = e.Handle.ToString(), ["type"] = e.GetType().Name,
            ["class_name"] = e.GetRXClass().Name, ["dxf_name"] = e.GetRXClass().DxfName,
            ["layer"] = e.Layer, ["visible"] = e.Visible,
            ["color_index"] = e.ColorIndex, ["linetype"] = e.Linetype, ["linetype_scale"] = e.LinetypeScale, ["lineweight"] = (int)e.LineWeight,
            ["access"] = "partial", ["coordinate_system"] = "WCS", ["angle_units"] = "radians", ["owner_handle"] = e.OwnerId.IsNull ? null : e.OwnerId.Handle.ToString()
        };
        try { var b = e.GeometricExtents; item["bounds"] = new { min = P(b.MinPoint), max = P(b.MaxPoint) }; }
        catch (Autodesk.AutoCAD.Runtime.Exception) { item["bounds_unavailable"] = true; }
        if(!e.OwnerId.IsNull)foreach(var p in Wire.Element(ReadingMetadata.Space(e.OwnerId,tr)).EnumerateObject())item[p.Name]=p.Value.Clone();
        switch (e)
        {
            case Line line:
                item["start"] = P(line.StartPoint); item["end"] = P(line.EndPoint); item["length"] = line.Length; item["access"] = "structured"; break;
            case Circle circle:
                item["center"] = P(circle.Center); item["radius"] = circle.Radius; item["area"] = Math.PI * circle.Radius * circle.Radius; item["normal"] = new[] { circle.Normal.X, circle.Normal.Y, circle.Normal.Z }; item["access"] = "structured"; break;
            case DBPoint point:
                item["position"] = P(point.Position); item["access"] = "structured"; break;
            case Ellipse ellipse:
                item["center"] = P(ellipse.Center); item["major_axis"] = new[] { ellipse.MajorAxis.X, ellipse.MajorAxis.Y, ellipse.MajorAxis.Z };
                item["radius_ratio"] = ellipse.RadiusRatio; item["start_angle"] = ellipse.StartAngle; item["end_angle"] = ellipse.EndAngle;
                item["access"] = "structured"; break;
            case Arc arc:
                item["center"] = P(arc.Center); item["radius"] = arc.Radius; item["start"] = P(arc.StartPoint); item["end"] = P(arc.EndPoint);
                item["length"] = arc.Length; item["start_angle"] = arc.StartAngle; item["end_angle"] = arc.EndAngle;
                item["normal"] = new[] { arc.Normal.X, arc.Normal.Y, arc.Normal.Z }; item["access"] = "structured"; break;
            case Polyline poly:
                var vertices = new List<object>();
                for (int i = 0; i < Math.Min(poly.NumberOfVertices, 2000); i++)
                    vertices.Add(new { point = P(poly.GetPoint3dAt(i)), bulge = poly.GetBulgeAt(i), start_width = poly.GetStartWidthAt(i), end_width = poly.GetEndWidthAt(i) });
                item["vertices"] = vertices; item["vertex_count"] = poly.NumberOfVertices; item["closed"] = poly.Closed; item["length"] = poly.Length;
                if (poly.Closed) item["area"] = poly.Area;
                item["normal"] = new[] { poly.Normal.X, poly.Normal.Y, poly.Normal.Z }; item["vertices_truncated"] = poly.NumberOfVertices > 2000;
                item["access"] = poly.NumberOfVertices <= 2000 ? "structured" : "partial"; break;
            case Polyline3d spatial:
                var spatialVertices = spatial.Cast<ObjectId>().Take(2001)
                    .Select(id => tr.GetObject(id, OpenMode.ForRead))
                    .OfType<PolylineVertex3d>().Select(v => P(v.Position)).ToArray();
                item["vertices"] = spatialVertices.Take(2000).ToArray();
                item["vertex_count"] = spatialVertices.Length;
                item["vertices_truncated"] = spatialVertices.Length > 2000;
                item["closed"] = spatial.Closed;
                item["length"] = spatial.GetDistanceAtParameter(spatial.EndParam) - spatial.GetDistanceAtParameter(spatial.StartParam);
                item["access"] = spatialVertices.Length <= 2000 ? "structured" : "partial"; break;
            case Spline spline:
                item["degree"] = spline.Degree;
                item["length"] = spline.GetDistanceAtParameter(spline.EndParam) - spline.GetDistanceAtParameter(spline.StartParam);
                item["closed"] = spline.Closed;
                item["fit_point_count"] = spline.NumFitPoints;
                item["fit_points"] = Enumerable.Range(0, Math.Min(spline.NumFitPoints, 2000))
                    .Select(i => P(spline.GetFitPointAt(i))).ToArray();
                item["access"] = spline.NumFitPoints <= 2000 ? "structured" : "partial"; break;
            case SubDMesh mesh:
                var page = ReadPayloadBudget.VertexPage(mesh.NumberOfVertices, options.Number("vertex_offset", 0), options.Number("vertex_limit", ReadPayloadBudget.MeshVertices));
                var meshVertices = new double[page.Count][];
                for (int i = 0; i < page.Count; i++) { ct.ThrowIfCancellationRequested(); meshVertices[i] = P(mesh.GetVertexAt(page.Offset + i)); }
                // FaceArray has no bounded accessor. Never request it for a large mesh.
                int[]? meshFaceArray = null;
                if (mesh.NumberOfVertices <= ReadPayloadBudget.MeshVertices && mesh.NumberOfFaces <= ReadPayloadBudget.MeshFaces)
                {
                    var faces = mesh.FaceArray;
                    if (faces.Count <= ReadPayloadBudget.MeshFaceIndices) meshFaceArray = faces.Cast<int>().ToArray();
                }
                item["vertices"] = meshVertices;
                item["face_array"] = meshFaceArray;
                item["vertex_offset"] = page.Offset; item["next_vertex_offset"] = page.Next;
                item["vertices_truncated"] = page.Offset != 0 || page.Next is not null;
                item["face_array_complete"] = meshFaceArray is not null;
                item["vertex_count"] = mesh.NumberOfVertices;
                item["face_count"] = mesh.NumberOfFaces;
                item["smooth_level"] = mesh.SmoothLevel;
                bool complete = page.Offset == 0 && page.Next is null && meshFaceArray is not null;
                item["geometry_complete"] = complete;
                item["access"] = complete ? "structured" : "partial";
                if (!complete)
                {
                    var limitations = new List<string>();
                    if (page.Offset != 0 || page.Next is not null) limitations.Add("bounded_mesh_vertices; continue cad_entity_get with next_vertex_offset");
                    if (meshFaceArray is null) limitations.Add("large_mesh_face_array_not_materialized");
                    item["limitations"] = limitations;
                }
                break;
            case DBText text:
                item["text"] = text.TextString; item["position"] = P(text.Position); item["rotation"] = text.Rotation; item["height"] = text.Height; item["access"] = "structured"; break;
            case MText text:
                item["text"] = text.Text; item["raw_text"] = text.Contents; item["position"] = P(text.Location); item["height"] = text.TextHeight; item["width"] = text.Width; item["rotation"] = text.Rotation; item["access"] = "structured"; break;
            case Dimension dim:
                item["measurement"] = dim.Measurement; item["text_override"] = dim.DimensionText; item["text"] = dim.DimensionText;
                item["dimension_style"] = ((DimStyleTableRecord)tr.GetObject(dim.DimensionStyle, OpenMode.ForRead)).Name;
                item["text_position"] = P(dim.TextPosition);
                ReadingMetadata.Dimension(dim,tr,item);
                var points = new Dictionary<string, object>();
                foreach (var name in new[] { "XLine1Point", "XLine2Point", "DimLinePoint", "Center", "CenterPoint", "ChordPoint", "FarChordPoint", "ArcPoint", "XLine1Start", "XLine1End", "XLine2Start", "XLine2End" })
                    if (dim.GetType().GetProperty(name)?.GetValue(dim) is Point3d point) points[name] = P(point);
                item["geometry"] = points; break;
            case Table table:
                item["table"] = NativeTables.Read(table, tr, rowCount: 10);
                item["row_count"] = table.Rows.Count; item["column_count"] = table.Columns.Count;
                item["width"] = table.Width; item["height"] = table.Height; item["access"] = "structured"; break;
            case BlockReference block:
                var definition = (BlockTableRecord)tr.GetObject(block.BlockTableRecord, OpenMode.ForRead);
                item["name"] = definition.Name; item["is_xref"] = definition.IsFromExternalReference;
                if(definition.Name.StartsWith("CADMCP_SPDS_FORM3_",StringComparison.Ordinal))
                {
                    var lines=new List<double[]>();
                    foreach(ObjectId component in definition)
                    {
                        ct.ThrowIfCancellationRequested();
                        if(tr.GetObject(component,OpenMode.ForRead) is not Line edge)continue;
                        var a=edge.StartPoint.TransformBy(block.BlockTransform);
                        var b=edge.EndPoint.TransformBy(block.BlockTransform);
                        lines.Add([a.X,a.Y,b.X,b.Y]);
                        if(lines.Count>500)break;
                    }
                    item["form_lines"]=lines;
                }
                item["transform"] = block.BlockTransform.ToArray(); item["position"] = P(block.Position);
                item["rotation"] = block.Rotation; item["scale"] = new[] { block.ScaleFactors.X, block.ScaleFactors.Y, block.ScaleFactors.Z };
                item["dynamic"] = block.IsDynamicBlock;
                if (block.IsDynamicBlock)
                {
                    item["effective_name"] = ((BlockTableRecord)tr.GetObject(block.DynamicBlockTableRecord, OpenMode.ForRead)).Name;
                    // The collection owns a native array: released here on the AutoCAD thread, never by the garbage collector.
                    using var dynamicProperties = block.DynamicBlockReferencePropertyCollection;
                    item["dynamic_properties"] = dynamicProperties.Cast<DynamicBlockReferenceProperty>().Take(100)
                        .Select(p => new { name = p.PropertyName, value = p.Value is double or int or short or string ? p.Value : p.Value?.ToString(), read_only = p.ReadOnly,
                            units = p.UnitsType.ToString(), allowed_values = p.GetAllowedValues().Take(100).Select(v => v is double or int or short or string ? v : v?.ToString()).ToArray() }).ToArray();
                }
                var attributes = new Dictionary<string, string>();
                var attributeDetails = new List<object>();
                foreach (ObjectId id in block.AttributeCollection)
                    if (tr.GetObject(id, OpenMode.ForRead) is AttributeReference a)
                    { attributes[a.Tag + ":" + a.Handle] = a.TextString; if (attributeDetails.Count < 100) attributeDetails.Add(new { tag = a.Tag, handle = a.Handle.ToString(), text = a.TextString, position = P(a.Position) }); }
                item["attributes"] = attributes; item["text"] = string.Join(" ", attributes.Values);
                item["attribute_details"] = attributeDetails; item["attribute_details_truncated"] = attributes.Count > 100;
                if(StructuralAssemblies.Load(definition,tr) is not null)item["assembly"]=StructuralAssemblies.Inspect(e.Database,tr,block);
                item["limitations"] = new[] { "use_cad_search_expand_blocks_for_nested_geometry" }; break;
            case Solid3d solid:
                item["volume"] = solid.MassProperties.Volume; item["access"] = "partial"; item["limitations"] = new[] { "solid_topology_not_expanded" }; break;
            case Hatch hatch:
                item["pattern"] = hatch.PatternName; item["pattern_scale"] = hatch.PatternScale; item["pattern_angle"] = hatch.PatternAngle;
                item["loops"] = hatch.NumberOfLoops; item["access"] = "partial"; item["limitations"] = new[] { "hatch_boundary_geometry_not_expanded" }; break;
            case Viewport viewport:
                foreach(var p in Wire.Element(ReadingMetadata.Viewport(viewport,tr)).EnumerateObject())item[p.Name]=p.Value.Clone();
                item["paper_center"] = P(viewport.CenterPoint); item["paper_width"] = viewport.Width; item["paper_height"] = viewport.Height;
                item["model_target"] = P(viewport.ViewTarget); item["model_view_height"] = viewport.ViewHeight;
                item["custom_scale"] = viewport.CustomScale; item["twist"] = viewport.TwistAngle;
                item["locked"] = viewport.Locked; item["on"] = viewport.On; item["access"] = "structured"; break;
            case RasterImage raster:
                var imageDefinition = (RasterImageDef)tr.GetObject(raster.ImageDefId, OpenMode.ForRead);
                var orientation = raster.Orientation;
                item["source_path"] = imageDefinition.SourceFileName;
                item["image_name"] = raster.Name;
                item["image_width"] = raster.ImageWidth; item["image_height"] = raster.ImageHeight;
                item["orientation"] = new { origin = P(orientation.Origin),
                    x_axis = new[] { orientation.Xaxis.X, orientation.Xaxis.Y, orientation.Xaxis.Z },
                    y_axis = new[] { orientation.Yaxis.X, orientation.Yaxis.Y, orientation.Yaxis.Z } };
                item["pixel_to_model_transform"] = raster.PixelToModelTransform.ToArray();
                item["access"] = "structured"; break;
            default:
                item["vendor_assembly"] = e.GetType().Assembly.GetName().Name;
                var specialized = ReadSpecializedMetadata(e);
                if (specialized.Count > 0) item["specialized_properties"] = specialized;
                item["limitations"] = new[] { "specialized_geometry_unavailable", "requires_visual_or_vendor_adapter" }; break;
        }
        var layer = (LayerTableRecord)tr.GetObject(e.LayerId, OpenMode.ForRead);
        item["layer_off"] = layer.IsOff; item["layer_frozen"] = layer.IsFrozen;
        ReadAttachedData(e, tr, item);
        return ReadPayloadBudget.BoundEntity(Wire.Element(item));
    }

    /// <summary>XData by application and the extension dictionary (XRecord values, nested keys), bounded.</summary>
    private static void ReadAttachedData(Entity e, Transaction tr, Dictionary<string, object?> item)
    {
        try
        {
            using var xdata = e.XData;
            if (xdata is not null)
            {
                var applications = new Dictionary<string, List<object>>(StringComparer.Ordinal);
                List<object>? current = null;
                foreach (TypedValue value in xdata)
                {
                    if (value.TypeCode == (short)DxfCode.ExtendedDataRegAppName)
                    {
                        string app = Convert.ToString(value.Value, System.Globalization.CultureInfo.InvariantCulture) ?? "";
                        current = applications.Count < 10 ? applications[app] = new List<object>() : null;
                    }
                    else if (current is { Count: < 50 }) current.Add(new { code = (int)value.TypeCode, value = Value(value.Value) });
                }
                if (applications.Count > 0) item["xdata"] = applications;
            }
            if (!e.ExtensionDictionary.IsNull && tr.GetObject(e.ExtensionDictionary, OpenMode.ForRead) is DBDictionary extension)
                item["extension_dictionary"] = Entries(extension, tr, 0);
        }
        catch (Autodesk.AutoCAD.Runtime.Exception error) { item["attached_data_error"] = error.ErrorStatus.ToString(); }
    }

    private static object? Value(object? value) => value switch
    {
        Point3d p => P(p), ObjectId id => id.Handle.ToString(), double or int or short or long or string or bool or null => value, _ => value.ToString()
    };

    private static object[] RecordValues(Xrecord record)
    {
        using var data = record.Data;
        return data?.AsArray().Take(30).Select(v => (object)new { code = (int)v.TypeCode, value = Value(v.Value) }).ToArray() ?? [];
    }

    private static Dictionary<string, object?> Entries(DBDictionary dictionary, Transaction tr, int depth)
    {
        var entries = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (System.Collections.DictionaryEntry entry in dictionary)
        {
            if (entries.Count >= 30) { entries["..."] = "truncated"; break; }
            var value = tr.GetObject((ObjectId)entry.Value!, OpenMode.ForRead);
            entries[(string)entry.Key] = value switch
            {
                Xrecord record => RecordValues(record),
                DBDictionary nested when depth < 1 => Entries(nested, tr, depth + 1),
                _ => value.GetRXClass().Name
            };
        }
        return entries;
    }

    private static Dictionary<string, object> ReadSpecializedMetadata(Entity entity)
    {
        // Civil 3D, Map 3D and SPDS entities stay read-only here. Access only bounded, scalar
        // public properties; never invoke methods or enumerate vendor-owned collections.
        // Vendor classes hide inherited members (StyleBase.Name is set-only), so a plain GetProperty
        // could throw AmbiguousMatchException and fail the whole entity read.
        return VendorReflection.Scalars(entity, ["Name", "Description", "StyleName", "SurfaceName", "AlignmentName", "ProfileName",
            "StartingStation", "EndingStation", "StartStation", "EndStation", "Length", "Area", "Elevation",
            "MinimumElevation", "MaximumElevation", "NumberOfPoints", "NumberOfTriangles", "IsReferenceObject"]);
    }
}
