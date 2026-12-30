"""Bundled offline DXF adapter. Only data is accepted on stdin."""
import json
import math
import sys
from collections import Counter

try:
    import ezdxf
except ImportError:
    print(json.dumps(dict(error="DXF_BACKEND_MISSING", message="Install ezdxf 1.4.5 in the configured Python interpreter")))
    sys.exit()


def require(test, message):
    if not test:
        raise ValueError(message)


def point(value):
    require(isinstance(value, list) and len(value) in (2, 3)
            and all(type(n) in (float, int) and math.isfinite(n) for n in value), "Expected [x,y] or [x,y,z]")
    return value if len(value) == 3 else value + [0]


def edit(doc, op):
    model = doc.modelspace()
    kind = op["op"]
    fields = {
        "line": {"start", "end"}, "circle": {"center", "radius"},
        "polyline": {"points", "closed"}, "text": {"text", "height", "position"},
        "move": {"handle", "displacement"}, "erase": {"handle"},
    }
    require(kind in fields, "Unsupported DXF operation")
    allowed = fields[kind] | {"op"}
    attrs = {}
    if kind in ("move", "erase"):
        require(set(op) == allowed, "Expected a model handle and operation fields")
        entity = doc.entitydb.get(op["handle"].upper())
        require(entity is not None and entity.is_alive and entity.dxf.owner == model.layout_key,
                "Handle is not a top-level model entity")
        require(entity.dxftype() in ("LINE", "CIRCLE", "ARC", "LWPOLYLINE", "TEXT"), "Unsupported edit type")
        if kind == "erase":
            model.delete_entity(entity)
        else:
            entity.translate(*point(op["displacement"]))
        return
    require(set(op) <= (allowed | {"layer"}), "Unknown DXF field")
    layer = op.get("layer", "0")
    require(isinstance(layer, str) and 0 < len(layer.strip()) <= 255 and layer.isprintable(), "Invalid layer")
    if layer not in doc.layers:
        doc.layers.add(layer)
    attrs["layer"] = layer
    if kind == "line":
        start, end = point(op["start"]), point(op["end"])
        require(start != end, "Zero length line")
        model.add_line(start, end, dxfattribs=attrs)
    elif kind == "circle":
        r = op["radius"]
        require(type(r) in (int, float) and math.isfinite(r) and r > 0, "Invalid radius")
        model.add_circle(point(op["center"]), r, dxfattribs=attrs)
    elif kind == "polyline":
        pts = [point(p) for p in op["points"]]
        closed = op.get("closed", False)
        require(isinstance(closed, bool) and (3 if closed else 2) <= len(pts) <= 10000
                and all(p[2] == 0 for p in pts), "Expected XY vertices at Z=0")
        model.add_lwpolyline([p[:2] for p in pts], close=closed, dxfattribs=attrs)
    else:
        text, height = op["text"], op["height"]
        require(isinstance(text, str) and text and text.isprintable(), "Expected single-line text")
        require(type(height) in (int, float) and math.isfinite(height) and height > 0, "Invalid height")
        model.add_text(text, height=height, dxfattribs=attrs).set_placement(point(op["position"]))


def observe(entity):
    d = entity.dxf
    kind = entity.dxftype()
    text = None
    if kind == "LINE":
        shape = [*d.start, *d.end]
    elif kind == "CIRCLE":
        shape = [*entity.ocs().to_wcs(d.center), d.radius, *d.extrusion]
    elif kind == "ARC":
        shape = [*entity.ocs().to_wcs(d.center), *entity.start_point, *entity.end_point, *d.extrusion]
    elif kind == "MTEXT":
        shape = [*d.insert, d.char_height, math.radians(entity.get_rotation()), *d.extrusion]
        text = entity.text
    elif kind == "TEXT":
        shape = [*entity.ocs().to_wcs(d.insert), d.height, math.radians(d.rotation), *d.extrusion]
        text = d.text
    elif kind == "LWPOLYLINE" and len(entity) <= 10000:
        shape = [int(entity.closed), *d.extrusion]
        for vertex, (_, _, bulge) in zip(entity.vertices_in_wcs(), entity.get_points("xyb")):
            shape.extend([*vertex, bulge])
    else:
        return None
    return dict(handle=d.handle, type=kind, layer=d.layer, shape=shape, text=text)


def run(request):
    source = request.get("source")
    doc = ezdxf.readfile(source) if source else ezdxf.new("R2013", units=request["units"])
    model = doc.modelspace()
    require(len(model) <= 20000, "Model exceeds 20000 entities")
    if request.get("operations"):
        for op in request["operations"]:
            edit(doc, op)
        expected = len(model)
        doc.saveas("output.dxf")
        doc = ezdxf.readfile("output.dxf")
        model = doc.modelspace()
        require(len(model) == expected, "DXF count mismatch after reopen")
    require(len(model) <= 20000, "Model exceeds 20000 entities")
    unsupported = Counter()
    entities = []
    size = 0
    for entity in model:
        item = observe(entity)
        if item is None:
            unsupported[entity.dxftype()] += 1
            continue
        size += len(item["shape"]) + len(item["text"] or "") + len(item["layer"])
        require(size <= 500000, "Model exceeds geometry budget")
        entities.append(item)
    return dict(units=doc.units, entities=entities, unsupported=unsupported)


try:
    print(json.dumps(run(json.load(sys.stdin.buffer)), allow_nan=False))
except Exception as exc:
    print(json.dumps(dict(error="DXF_FAILED", message=str(exc)[:500])))
