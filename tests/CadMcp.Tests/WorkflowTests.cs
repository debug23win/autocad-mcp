using System.Text.Json;
using CadMcp.Core;
using CadMcp.Host;

namespace CadMcp.Tests;

public class WorkflowTests
{
    [Theory]
    [InlineData("offline", "cad_dxf_write", "cad_sessions")]
    [InlineData("civil", "cad_vertical_get", "cad_edit")]
    [InlineData("read", "cad_drawing_diff", "cad_dxf_write")]
    [InlineData("draft", "cad_edit_preview", "cad_csharp")]
    public async Task Profiles_filter_actual_stdio_inventory(string profile, string shown, string hidden)
    {
        await using var host = await McpHostProcess.StartAsync("unused", new Dictionary<string, string> { ["CAD_MCP_PROFILE"] = profile });
        var list = await host.RequestAsync("tools/list", new { });
        var names = list.GetProperty("tools").EnumerateArray().Select(t => t.Text("name")).ToArray();
        Assert.Contains(shown, names);
        Assert.DoesNotContain(hidden, names);
        if (profile == "read")
            Assert.All(names, n => Assert.True(CadOperations.HelperAllowed.Contains(n!) || CadOperations.HostTools.Contains(n!)));
    }

    [Fact]
    public async Task Helper_cannot_write_a_file_or_save_a_recipe()
    {
        await using var host = await McpHostProcess.StartAsync("unused", new Dictionary<string, string> { ["CAD_MCP_READ_ONLY"] = "1" });
        var dxf = await host.CallAsync("cad_dxf_write", new { operation_id = "blocked", output_path = "test.dxf", operations_json = "[]" });
        var recipe = await host.CallAsync("cad_recipe_save", new { operation_id = "blocked", name = "example", operations_json = "[]" });
        Assert.All(new[] { dxf, recipe }, r => Assert.Contains("HELPER_READ_ONLY", r.GetRawText()));
    }

    [Fact]
    public void Recipes_use_typed_parameters_revalidate_and_never_overwrite()
    {
        using var dir = new TempFolder();
        var store = new Recipes(dir.Path);
        const string plan = """[{"op":"circle","center":{"$param":"origin"},"radius":{"$param":"r"}}]""";
        const string defaults = """{"origin":[1,2,0],"r":3}""";
        store.Save("Ring", plan, defaults);
        var expanded = Wire.Element(store.Read("ring", """{"r":7}"""));
        var result = Assert.Single(EditPlan.Parse(expanded.Text("operations_json")!));
        Assert.Equal(7, result.Number("radius", -1));
        Assert.Equal(1, result.GetProperty("center")[0].GetInt32());
        Assert.False(expanded.GetProperty("executed").GetBoolean());
        Assert.Throws<CadFault>(() => store.Read("ring", """{"r":-1}"""));
        Assert.Throws<CadFault>(() => store.Read("ring", """{"misspelled":1}"""));
        Assert.Throws<CadFault>(() => store.Save("ring", plan, defaults));
        Assert.Throws<CadFault>(() => store.Save("../bad", plan, defaults));
        Assert.Single(Directory.GetFiles(dir.Path));
    }

    [Fact]
    public void Selection_normalizes_handles_and_refuses_mixed_or_empty_input()
    {
        Assert.Equal(new[] { "FF", "1" }, DrawingDiff.Selection(null, """["0ff","FF","1"]"""));
        Assert.Throws<CadFault>(() => DrawingDiff.Selection("A", "[]"));
        Assert.Throws<CadFault>(() => DrawingDiff.Selection(null, "[]"));
        Assert.Throws<CadFault>(() => DrawingDiff.Selection(null, """["1","bad-handle"]"""));
    }

    [Fact]
    public async Task Local_write_replays_after_restart_and_rejects_changed_payload()
    {
        using var folder = new TempFolder();
        int calls = 0;
        Task<object> Write() => Task.FromResult<object>(new { calls = ++calls });
        var first = new LocalOperations(folder.Path);
        await first.Write("op", "cad_recipe_save", new { name = "a" }, Write);
        var restarted = new LocalOperations(folder.Path);
        var replay = await restarted.Write("op", "cad_recipe_save", new { name = "a" }, Write);
        Assert.Equal(1, Wire.Element(replay).Number("calls", 0));
        Assert.Equal("completed", Wire.Element(restarted.Status("op")).Text("state"));
        var error = await Assert.ThrowsAsync<CadFault>(() => restarted.Write("op", "cad_recipe_save", new { name = "b" }, Write));
        Assert.Equal("OPERATION_ID_CONFLICT", error.Code);
        Assert.Equal(1, calls);
    }

    private static DrawingItem Line(string id, int y = 0) => new(id, "LINE", "A", [0, y, 0, 5, y, 0]);
    private static DrawingSample Model(params DrawingItem[] lines) => new(4, lines, []);
    private static JsonElement Diff(DrawingSample a, DrawingSample b) => Wire.Element(DrawingDiff.Compare(a, b, 0.001, 0, 100));

    [Fact]
    public void Diff_handles_reversal_grid_duplicates_and_renumbering()
    {
        var reversed = Line("FF") with { Shape = [5.0001, 0, 0, 0, 0, 0] };
        var result = Diff(Model(Line("1"), Line("2")), Model(reversed));
        Assert.Equal(1, result.Number("unchanged", 0));
        Assert.Equal(1, result.GetProperty("counts").Number("ambiguous", 0));
        Assert.False(result.GetProperty("handle_matching").GetBoolean());
    }

    [Fact]
    public void Diff_requires_evidence_for_identity_and_complete_input_for_removals()
    {
        var first = Model(Line("1"), Line("2", 10), Line("3", 20));
        var second = Model(Line("1"), Line("2", 15), Line("4", 30));
        var counts = Diff(first, second).GetProperty("counts");
        foreach (var name in new[] { "added", "removed", "modified" }) Assert.Equal(1, counts.Number(name, 0));
        Assert.Equal(1, Diff(Model(Line("1")), Model(Line("1", 10))).GetProperty("counts").Number("ambiguous", 0));
        var partial = Diff(first, second with { Unsupported = new() { ["INSERT"] = 1 } });
        Assert.False(partial.GetProperty("complete").GetBoolean());
        Assert.False(partial.GetProperty("counts").TryGetProperty("removed", out _));
        Assert.Throws<CadFault>(() => Diff(first, second with { Units = 1 }));
        Assert.Equal(2, Wire.Element(DrawingDiff.Compare(first, second, .01, 1, 1)).Number("next_offset", -1));
    }

    private sealed class Group(bool incomplete)
    {
        public object[] MaterialLists => [new { Name = "Road", Guid = Guid.Empty }];
        public Group GetTotalVolumeResultDataForMaterialList(Guid guid) => this;
        public object[] GetResultsAlongSampleLines() =>
            [new { Station = 0d, VolumeResult = new { CumulativeCutVolume = 2d, CumulativeFillVolume = 3d } },
             new { Station = 20d, VolumeResult = incomplete ? null : new { CumulativeCutVolume = 9d, CumulativeFillVolume = 10d } }];
    }

    [Fact]
    public void Civil_reports_last_cumulative_volumes_and_never_invents_missing_totals()
    {
        var result = Wire.Element(CivilSections.Earthwork(new Group(false))).GetProperty("material_lists")[0];
        Assert.Equal(9, result.GetProperty("totals").GetProperty("cut").GetDouble());
        Assert.Equal(10, result.GetProperty("totals").GetProperty("fill").GetDouble());
        var incomplete = Wire.Element(CivilSections.Earthwork(new Group(true))).GetProperty("material_lists")[0];
        Assert.False(incomplete.GetProperty("complete").GetBoolean());
        Assert.False(incomplete.TryGetProperty("totals", out _));
        Assert.False(Wire.Element(CivilSections.Earthwork(new object())).GetProperty("available").GetBoolean());
        var corridor = new { Baselines = new[] { new { Name = "A", BaselineRegions = new[] { new { StartStation = 12d } } } } };
        Assert.Equal(12, Wire.Element(CivilSections.Baselines(corridor)).GetProperty("items")[0]
            .GetProperty("regions")[0].GetProperty("StartStation").GetDouble());
    }
}
