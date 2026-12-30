"""Exercise the Release MCP host and independently reopen its output with ezdxf."""
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import uuid

import ezdxf


def main(root):
    exe = "CadMcp.Host.exe" if os.name == "nt" else "CadMcp.Host"
    host = Path(__file__).resolve().parents[1] / "src/CadMcp.Host/bin/Release/net8.0-windows" / exe
    env = dict(os.environ, CAD_MCP_PROFILE="offline", CAD_MCP_PYTHON=sys.executable, CAD_MCP_WORKFLOW_DIR=str(root / "storage"))
    with subprocess.Popen([host], stdin=subprocess.PIPE, stdout=subprocess.PIPE, env=env,
                          text=True, encoding="utf-8") as process:
        def request(method, params, notify=False):
            msg = dict(jsonrpc="2.0", method=method, params=params)
            if not notify:
                msg["id"] = 1
            print(json.dumps(msg), file=process.stdin, flush=True)
            if not notify:
                reply = json.loads(process.stdout.readline())
                assert "result" in reply, reply
                return reply["result"]

        def call(tool, error=None, **args):
            if tool in ("cad_recipe_save", "cad_dxf_write"):
                args.setdefault("operation_id", uuid.uuid4().hex)
            result = request("tools/call", dict(name=tool, arguments=args))
            data = json.loads(result["content"][0]["text"])
            assert bool(result.get("isError")) == bool(error), data
            if error:
                assert data["code"] == error, data
            return data

        request("initialize", dict(protocolVersion="2025-06-18", capabilities={},
                                   clientInfo=dict(name="offline-check", version="1")))
        request("notifications/initialized", {}, True)
        names = {tool["name"] for tool in request("tools/list", {})["tools"]}
        assert "cad_sessions" not in names and "cad_dxf_write" in names
        before, after = root / "План 1.dxf", root / "План 2.dxf"
        plan = json.dumps([
            dict(op="line", start=[0, 0], end=[10, 0], layer="Стены"),
            dict(op="circle", center=[2, 3], radius=5),
            dict(op="text", position=[1, 1], height=2, text="Ось"),
            dict(op="polyline", points=[[0, 0], [1, 0], [0, 2]], closed=True)
        ])
        recipe = dict(operation_id="save", name="ring", defaults_json='{"r":2}',
                      operations_json='[{"op":"circle","center":[0,0],"radius":{"$param":"r"}}]')
        call("cad_recipe_save", **recipe)
        assert call("cad_recipe_save", **recipe)["saved"]
        call("cad_recipe_save", "OPERATION_ID_CONFLICT", **dict(recipe, name="other"))
        expanded = call("cad_recipe", name="ring", parameters_json='{"r":5}')
        assert json.loads(expanded["operations_json"])[0]["radius"] == 5
        call("cad_dxf_write", operation_id="first", output_path=str(before), operations_json=plan)
        status = call("cad_operation_status", session_id="local", document_id="local", operation_id="first")
        assert status["state"] == "completed", status
        original = before.read_bytes()
        call("cad_dxf_write", "OUTPUT_EXISTS", output_path=str(before), operations_json=plan)
        page = call("cad_dxf_read", path=str(before), limit=2)
        assert page["next_offset"] == 2 and page["entities"][0]["layer"] == "Стены"
        assert call("cad_dxf_read", path=str(before), offset=2)["entities"][0]["text"] == "Ось"
        edits = [dict(op="move", handle=page["entities"][0]["handle"], displacement=[1, 2]),
                 dict(op="erase", handle=page["entities"][1]["handle"])]
        call("cad_dxf_write", output_path=str(after), source_path=str(before), operations_json=json.dumps(edits))
        assert before.read_bytes() == original
        model = ezdxf.readfile(after).modelspace()
        assert len(model) == 3 and tuple(model[0].dxf.start) == (1, 2, 0)
        diff = call("cad_drawing_diff", before_path=str(before), after_path=str(after))
        assert diff["counts"] == {"modified": 1, "removed": 1}, diff
        bad = root / "bad.dxf"
        call("cad_dxf_write", "DXF_FAILED", output_path=str(bad), operations_json='[{"op":"unknown"}]')
        assert not bad.exists()
        call("cad_drawing_diff", "DXF_ONLY", before_path="a.dwg", after_path="b.dwg")
        process.stdin.close()
        assert process.wait(timeout=15) == 0
        print("Offline DXF creation, readback, edits, diff and failure handling passed.")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as directory:
        main(Path(directory))
