#!/usr/bin/env python3
"""3MF -> STL converter for the C3D bridge's Snapmaker Orca slice path.

Snapmaker Orca's CLI (2.4.1) crashes on 3MF input carrying plate data
(upstream issue #935: exit -1073741819), while STL input slices fine
(proven live Nov 8, 2026: mount STL exit 0, mount 3MF exit
-1073741819). The bridge therefore feeds STL to Snapmaker Orca and
keeps 3MF for Bambu Studio / OrcaSlicer, which take 3MF fine. The
same conversion also feeds the slice-quantity path
(--load-assemble-list takes STL paths only).

Usage:
  3mf-to-stl.py --in in.3mf --out out.stl [--item-object-id <id>]
                [--plate <n>] [--bed <WxD>]

Prints a one-line JSON summary to stdout; exits non-zero on failure.
Requires: numpy only (no trimesh -- the STL writer is self-contained).

HOW IT READS THE FILE (2026.1204.1796-multi-copy): the converter
parses the 3MF XML directly (ElementTree) instead of loading the
file as a trimesh scene. The scene loader double-applies nested
component transforms on Bambu-style project 3MFs (proven Dec 5,
2026 on the Ryobi Stick Collar 3MF): the collar plate carries two
build items, each an assembly of a ring + a tab, and the scene
merge produced FOUR collar copies' worth of triangles (85,744
instead of 21,436), spanning Z 0..90.65 mm instead of 0..70 mm --
two ghost copies floating ~27 mm up. A slice of that STL weighs
2.3x the direct-3MF slice (234.6 g vs 101.8 g, 453 layers vs 350)
and two copies of it cannot be arranged on a 256 mm bed
(exit -21). The direct parse applies every transform exactly
once: a component's transform maps its object into the parent
object's frame, and a build item's transform maps the object
into the build frame. No transform is applied twice.

MODES:
  - Default (no --item-object-id, no --plate): every build item
    in the file, at its placed position, merged into one STL --
    the same output the old scene merge produced for single-mesh
    files, corrected for nested-component files. Units are scaled
    to millimetres from the 3MF unit attribute (millimetre by
    default).
  - --item-object-id <id>: only the FIRST build item whose
    objectid is <id> (its whole assembly, components resolved),
    at its placed position. This is the slice-quantity path's
    one-instance extraction: the assemble list arranges N copies
    of ONE instance, never N copies of a whole multi-instance
    plate. A build item with an unknown object id is an error.
  - --plate <n>: only the build items on plate <n> of a
    multi-plate project 3MF (1-based; plate 1 is the default
    plate, the one Bambu slices), recentered into that plate's
    own frame so the STL fits the bed exactly as a single-plate
    file's STL does. See PLATE MODE below. --plate and
    --item-object-id are mutually exclusive.

PLATE MODE (2026.1207-u1-plate-slice): Bambu/Orca project 3MFs
store every plate's items in ONE shared build frame, each plate
offset into its own cell of a grid (plate 1 at the origin, plate
2 one pitch to the right, plate 3 one pitch down, ...). The
default merge therefore flattens ALL plates at their placed
positions into one STL -- for the Fancy Ornaments file
(3 plates, 8 items) that STL spans 375.6 x 379.9 mm, far past
the U1's 270 x 270 bed, and Snapmaker Orca fails it with
"plate 1: Nothing to be sliced" (exit -50). Bambu Studio never
sees this: it is handed the original 3MF and slices plate 1
only. Plate mode does the same for the U1 path: it exports
only the requested plate's items, shifted back into the
plate's own frame.

  Membership (first source that names the plate wins):
    1. Metadata/model_settings.config -- each <plate> lists
       <model_instance> elements carrying object_id (the model
       resource id); the older <object identify_id> form under
       <plate> is accepted when it matches a build item.
    2. Metadata/plate_N.json -- bbox_objects ids that match a
       build item's object id (the two-plate fixture's form).
    3. Geometry -- the Nth distinct plate cell in row-major
       order, from the build items' translations.
    4. Bare model (no plate info at all): plate 1 is every
       build item, exactly the default export.
  The plate offset is recovered from the file itself, never
  assumed: plate_N.json carries every object on the plate as a
  bbox in the plate's own frame, so the offset is the
  difference between a selected item's world bbox and its
  plate-frame bbox (matched by bbox SIZE -- the JSON ids are a
  different numbering from the config identify_ids, proven on
  the Snowman + ABC Ornament files, so ids cannot be matched;
  sizes are exact, and every item on one plate shares one
  offset, so any match fixes the plate). Entries named
  wipe_tower are skipped (they are not build items). When no
  JSON entry matches, the offset falls back to the plate grid
  (307.2 mm pitch, plate 1 centred at (128, 128) -- the 256 mm
  Bambu bed layout, verified on the Snowman + Frog files);
  when that cannot apply either, the offset is (0, 0) and the
  items export at their placed positions.
  One limit, documented not hidden: when the SAME object id is
  placed on two plates, both instances are exported unless the
  file's plate grid is consistent (distinct-cell count equals
  plate count), in which case only the instance in plate N's
  cell is kept. A repeated object on an inconsistent grid
  exports both copies and the bed check below is the backstop.

BED CHECK (--bed WxD, millimetres): after the export bounds
are known, a plate wider than W or deeper than D fails with a
clear message naming the plate's size against the bed, instead
of handing Orca an STL it can only refuse with exit -50. The
check applies in every mode when --bed is given; the bridge
passes it (from the printer preset's printable_area) on the
Snapmaker plate path only.

Watertightness is NOT required -- the source 3MF may itself be
non-watertight and the slicer handles that; the only hard gates
are "at least one triangle" and "output written".
"""

import argparse
import json
import os
import struct
import sys
import zipfile
import xml.etree.ElementTree as ET

# 3MF length units, in millimetres.
UNITS_MM = {
    "millimeter": 1.0,
    "millimetre": 1.0,
    "centimeter": 10.0,
    "centimetre": 10.0,
    "meter": 1000.0,
    "metre": 1000.0,
    "inch": 25.4,
    "foot": 304.8,
    "micron": 0.001,
}

# Plate grid (2026.1207-u1-plate-slice): Bambu/Orca project 3MFs
# lay plates out on a grid whose pitch is the plate width plus a
# gap -- 307.2 mm for the 256 mm bed (256 + 51.2), plate 1 centred
# at (128, 128) in the shared build frame. Verified on the
# Snowman (4 plates, 2x2) and Frog (2 plates) files; the ABC
# Ornament file uses a wider pitch for its wider plates, which is
# why the plate-JSON size match above is the primary offset
# source and this grid is only a fallback.
PLATE_PITCH_MM = 307.2
PLATE_CENTER_MM = 128.0
# A plate-JSON bbox matches a build item's world bbox when both
# sides agree to this tolerance (the JSON carries full float
# precision; the converter's float64 bounds agree to ~1e-5).
BBOX_MATCH_TOL_MM = 0.05


def local(tag):
    """Local name of a possibly-namespaced XML tag."""
    return tag.rsplit("}", 1)[-1] if "}" in tag else tag


def find_child(elem, name):
    for child in elem:
        if local(child.tag) == name:
            return child
    return None


def find_children(elem, name):
    return [child for child in elem if local(child.tag) == name]


def parse_transform(text):
    """A 3MF transform attribute (12 floats, row-major 3x4) as a
    4x4 numpy matrix. Missing/empty means identity."""
    import numpy as np

    if not text:
        return np.eye(4)
    vals = [float(v) for v in text.split()]
    if len(vals) != 12:
        raise ValueError("transform has %d values, expected 12" % len(vals))
    m = np.eye(4)
    m[0, 0], m[0, 1], m[0, 2], m[0, 3] = vals[0], vals[1], vals[2], vals[9]
    m[1, 0], m[1, 1], m[1, 2], m[1, 3] = vals[3], vals[4], vals[5], vals[10]
    m[2, 0], m[2, 1], m[2, 2], m[2, 3] = vals[6], vals[7], vals[8], vals[11]
    return m


class ThreeMf:
    """A parsed 3MF: resource objects (mesh or components) per
    file, and the root build items in order."""

    def __init__(self, path):
        self.zf = zipfile.ZipFile(path)
        self.unit = "millimeter"
        self.unit_scale = 1.0
        # (file, object id) -> {"mesh": (verts, faces) | None,
        #                       "components": [(objectid, path, matrix)]}
        self.objects = {}
        # [(objectid, matrix)] in <build> order.
        self.build_items = []
        self._parse()

    def _read_xml(self, name):
        with self.zf.open(name) as fh:
            return ET.fromstring(fh.read())

    def _parse(self):
        root = self._read_xml("3D/3dmodel.model")
        unit = root.get("unit")
        if unit:
            self.unit = unit
            self.unit_scale = UNITS_MM.get(unit.lower(), 1.0)
        resources = find_child(root, "resources")
        if resources is not None:
            for obj in find_children(resources, "object"):
                self._parse_object("3D/3dmodel.model", obj)
        # Sub-model files (Bambu production extension: components
        # reference them via p:path). Any .model entry may carry
        # resource objects.
        for info in self.zf.infolist():
            name = info.filename
            if not name.lower().endswith(".model") or name == "3D/3dmodel.model":
                continue
            try:
                doc = self._read_xml(name)
            except Exception:
                continue
            resources = find_child(doc, "resources")
            if resources is None:
                continue
            for obj in find_children(resources, "object"):
                self._parse_object(name, obj)
        build = find_child(root, "build")
        if build is not None:
            for item in find_children(build, "item"):
                oid = item.get("objectid")
                if not oid:
                    continue
                self.build_items.append(
                    (oid, parse_transform(item.get("transform"))))

    def _parse_object(self, filename, obj_elem):
        oid = obj_elem.get("id")
        if not oid:
            return
        key = (filename, oid)
        if key in self.objects:
            return
        mesh = find_child(obj_elem, "mesh")
        if mesh is not None:
            verts = []
            vertices = find_child(mesh, "vertices")
            if vertices is not None:
                for v in find_children(vertices, "vertex"):
                    verts.append((float(v.get("x", 0)), float(v.get("y", 0)),
                                  float(v.get("z", 0))))
            faces = []
            triangles = find_child(mesh, "triangles")
            if triangles is not None:
                for t in find_children(triangles, "triangle"):
                    faces.append((int(t.get("v1")), int(t.get("v2")),
                                  int(t.get("v3"))))
            self.objects[key] = {"mesh": (verts, faces), "components": []}
            return
        components = find_child(obj_elem, "components")
        comps = []
        if components is not None:
            for comp in find_children(components, "component"):
                target = comp.get("objectid")
                if not target:
                    continue
                path = None
                for attr_name, attr_val in comp.attrib.items():
                    if local(attr_name) == "path":
                        path = attr_val
                        break
                comps.append((target, path,
                              parse_transform(comp.get("transform"))))
        self.objects[key] = {"mesh": None, "components": comps}

    def resolve_object(self, filename, oid, seen=None):
        """The (vertices, faces) of one resource object in its own
        local frame, components expanded exactly once. Returns a
        list of (verts, faces) meshes (one per leaf mesh)."""
        import numpy as np

        if seen is None:
            seen = set()
        key = (filename, oid)
        if key in seen:
            raise ValueError("cyclic component reference at object %s" % oid)
        seen = seen | {key}
        obj = self.objects.get(key)
        if obj is None:
            raise ValueError("object %s not found in %s" % (oid, filename))
        if obj["mesh"] is not None:
            return [obj["mesh"]]
        out = []
        for target, path, matrix in obj["components"]:
            target_file = filename
            if path:
                target_file = path.lstrip("/")
            for verts, faces in self.resolve_object(target_file, target, seen):
                if not verts:
                    continue
                arr = np.array(verts, dtype=float)
                ones = np.ones((arr.shape[0], 1))
                moved = (matrix @ np.hstack([arr, ones]).T).T[:, :3]
                out.append((moved.tolist(), faces))
        return out

    def build_item_meshes(self, index):
        """The meshes of one build item in build (world) frame:
        its object resolved, then the item transform applied."""
        import numpy as np

        oid, matrix = self.build_items[index]
        out = []
        for verts, faces in self.resolve_object("3D/3dmodel.model", oid):
            if not verts:
                continue
            arr = np.array(verts, dtype=float) * self.unit_scale
            ones = np.ones((arr.shape[0], 1))
            moved = (matrix @ np.hstack([arr, ones]).T).T[:, :3]
            out.append((moved.tolist(), faces))
        return out


def merge_meshes(meshes):
    """Concatenate (verts, faces) meshes into one vertex/face
    list. Returns (vertices, faces)."""
    vertices = []
    faces = []
    for verts, tris in meshes:
        base = len(vertices)
        vertices.extend(verts)
        for a, b, c in tris:
            faces.append((a + base, b + base, c + base))
    return vertices, faces


def write_binary_stl(path, vertices, faces):
    """Write a binary STL (84-byte header + 50 bytes per
    triangle). Vertices are millimetres; the face normal is
    computed from the winding, as the 3MF source carries no
    normals."""
    import math

    with open(path, "wb") as fh:
        fh.write(b"\0" * 80)
        fh.write(struct.pack("<I", len(faces)))
        for a, b, c in faces:
            ax, ay, az = vertices[a]
            bx, by, bz = vertices[b]
            cx, cy, cz = vertices[c]
            ux, uy, uz = bx - ax, by - ay, bz - az
            vx, vy, vz = cx - ax, cy - ay, cz - az
            nx = uy * vz - uz * vy
            ny = uz * vx - ux * vz
            nz = ux * vy - uy * vx
            length = math.sqrt(nx * nx + ny * ny + nz * nz)
            if length > 0:
                nx, ny, nz = nx / length, ny / length, nz / length
            else:
                nx = ny = nz = 0.0
            fh.write(struct.pack("<12fH",
                                 nx, ny, nz,
                                 ax, ay, az,
                                 bx, by, bz,
                                 cx, cy, cz,
                                 0))


# ---- Plate mode (2026.1207-u1-plate-slice) ----

def read_config_plates(zf):
    """Metadata/model_settings.config plates in plater order.
    Each plate is a list of (object_id, identify_id) from its
    <model_instance> elements; the older <object identify_id>
    form under <plate> is accepted as (identify_id,
    identify_id). [] when the config is absent or unparsable
    (a bare model, or a fixture that lists plates by metadata
    only)."""
    try:
        raw = zf.read("Metadata/model_settings.config")
    except KeyError:
        return []
    try:
        doc = ET.fromstring(raw)
    except Exception:
        return []
    plates = []
    for el in doc.iter():
        if local(el.tag) != "plate":
            continue
        items = []
        plater_id = None
        for node in el.iter():
            tag = local(node.tag)
            if tag == "metadata" and node.get("key") in ("plater_id", "plate_id"):
                try:
                    plater_id = int(node.get("value"))
                except (TypeError, ValueError):
                    pass
            elif tag == "model_instance":
                oid = None
                iid = None
                for meta in node:
                    if local(meta.tag) != "metadata":
                        continue
                    if meta.get("key") == "object_id":
                        oid = meta.get("value")
                    elif meta.get("key") == "identify_id":
                        iid = meta.get("value")
                if oid:
                    items.append((oid, iid))
            elif tag == "object":
                iid = node.get("identify_id") or node.get("id")
                if iid:
                    items.append((iid, iid))
        plates.append((plater_id, items))
    # Document order is plater order in every real file seen;
    # sort by plater_id when every plate carries one, so a
    # reordered config still numbers plates right.
    if plates and all(p[0] is not None for p in plates):
        plates.sort(key=lambda p: p[0])
    return [items for (_pid, items) in plates]


def read_plate_json(zf, plate):
    """Metadata/plate_N.json bbox_objects as [(id, name, bbox)]
    with bbox [x0, y0, x1, y1] in the plate's own frame. []
    when the entry is absent or unparsable."""
    try:
        raw = zf.read("Metadata/plate_%d.json" % plate)
    except KeyError:
        return []
    try:
        doc = json.loads(raw.decode("utf-8"))
    except Exception:
        return []
    objs = doc.get("bbox_objects")
    if not isinstance(objs, list):
        return []
    out = []
    for o in objs:
        if not isinstance(o, dict):
            continue
        bbox = o.get("bbox")
        if not isinstance(bbox, list) or len(bbox) < 4:
            continue
        try:
            b = [float(v) for v in bbox[:4]]
        except (TypeError, ValueError):
            continue
        out.append((str(o.get("id", "")), str(o.get("name", "")), b))
    return out


def plate_json_indices(zf):
    """The plate numbers that carry a Metadata/plate_N.json
    (statistics files excluded)."""
    out = set()
    for info in zf.infolist():
        name = info.filename
        if not name.startswith("Metadata/plate_") or not name.endswith(".json"):
            continue
        if "statistics" in name:
            continue
        try:
            out.add(int(name[len("Metadata/plate_"):-len(".json")]))
        except ValueError:
            continue
    return out


def cell_of(matrix):
    """The plate-grid cell a build item's translation sits in:
    (row, col) from the 307.2 mm grid centred on plate 1 at
    (128, 128). A placed item is never more than half a pitch
    from its cell centre, so the rounding is unambiguous."""
    import math

    tx = matrix[0, 3]
    ty = matrix[1, 3]
    col = int(math.floor((tx - PLATE_CENTER_MM) / PLATE_PITCH_MM + 0.5))
    row = int(math.floor((PLATE_CENTER_MM - ty) / PLATE_PITCH_MM + 0.5))
    return (row, col)


def cell_offset(cell):
    """The (x, y) build-frame offset of a plate-grid cell."""
    row, col = cell
    return (PLATE_PITCH_MM * col, -PLATE_PITCH_MM * row)


def plate_count(model, config_plates, zf):
    """How many plates the file carries. The config plates and
    plate_N.json entries are authoritative -- a file whose
    plates sit on a wider pitch than the 307.2 mm grid (e.g.
    408 mm) spreads its items over more grid cells than it
    has plates, so the distinct-cell count must never raise
    the count above what config/JSON name. Only a bare model
    (no config plates, no plate JSON) falls back to distinct
    geometry cells. At least 1."""
    n = len(config_plates)
    n = max(n, max(plate_json_indices(zf), default=0))
    if n == 0:
        cells = {cell_of(m) for (_oid, m) in model.build_items}
        n = len(cells)
    return max(n, 1)


def select_plate_items(model, plate, config_plates, zf):
    """Build-item indices on plate `plate` (1-based). Raises
    ValueError naming the problem when the plate does not
    exist or carries no objects."""
    count = plate_count(model, config_plates, zf)
    if plate < 1 or plate > count:
        raise ValueError("3MF has %d plate(s); plate %d does not exist."
                         % (count, plate))
    # 1. model_settings.config membership (the real Bambu form).
    if 0 < plate <= len(config_plates):
        ids = {oid for (oid, _iid) in config_plates[plate - 1]}
        if ids:
            picked = [i for i, (oid, _m) in enumerate(model.build_items)
                      if oid in ids]
            if picked:
                return _disambiguate(model, picked, plate, count)
    # 2. plate_N.json ids that match a build item (the fixture form).
    entries = read_plate_json(zf, plate)
    jids = {e[0] for e in entries if e[0]}
    if jids:
        picked = [i for i, (oid, _m) in enumerate(model.build_items)
                  if oid in jids]
        if picked:
            return _disambiguate(model, picked, plate, count)
    # 3. Geometry: the Nth distinct plate cell, row-major.
    cells = sorted({cell_of(m) for (_oid, m) in model.build_items})
    if 0 < plate <= len(cells):
        target = cells[plate - 1]
        picked = [i for i, (_oid, m) in enumerate(model.build_items)
                  if cell_of(m) == target]
        if picked:
            return picked
    # 4. Bare model: plate 1 is every build item.
    if plate == 1 and model.build_items:
        return list(range(len(model.build_items)))
    raise ValueError("3MF plate %d carries no objects." % plate)


def _disambiguate(model, picked, plate, count):
    """When the same object id is placed on two plates, keep
    only the instance in plate N's cell -- but only when the
    file's grid is consistent (distinct-cell count equals
    plate count), so a wide-pitch file is never split on the
    wrong grid. Otherwise keep every match (the old merge
    behaviour for that object; the bed check is the backstop)."""
    oids = [model.build_items[i][0] for i in picked]
    if len(set(oids)) == len(oids):
        return picked
    cells = sorted({cell_of(m) for (_oid, m) in model.build_items})
    if len(cells) != count or plate > len(cells):
        return picked
    target = cells[plate - 1]
    kept = [i for i in picked if cell_of(model.build_items[i][1]) == target]
    return kept if kept else picked


def plate_offset(model, picked, json_entries):
    """The (x, y) build-frame offset of the selected plate:
    the difference between a selected item's world bbox and
    its plate-frame bbox from plate_N.json, matched by bbox
    size (the JSON ids are a different numbering from the
    config identify_ids, so ids cannot be matched; sizes are
    exact, and every item on one plate shares one offset).
    Wipe-tower entries are skipped -- they are not build
    items. The offset is the one MOST items agree on (offsets
    clustered to 0.1 mm): two items with the same size, e.g.
    the same letter twice on one plate, can match each
    other's JSON entry, so a single outlier must not veto
    the rest. When no cluster has at least two items (and
    there is not exactly one offset), or no JSON entry
    matches, the plate-grid offset of the first item is used
    instead."""
    import numpy as np

    offs = []
    for i in picked:
        meshes = model.build_item_meshes(i)
        verts, _faces = merge_meshes(meshes)
        if not verts:
            continue
        arr = np.array(verts, dtype=float)
        lo = arr.min(axis=0)
        hi = arr.max(axis=0)
        w = hi[0] - lo[0]
        h = hi[1] - lo[1]
        for (_eid, name, bbox) in json_entries:
            if "wipe" in name.lower():
                continue
            jw = bbox[2] - bbox[0]
            jh = bbox[3] - bbox[1]
            if (abs(w - jw) <= BBOX_MATCH_TOL_MM
                    and abs(h - jh) <= BBOX_MATCH_TOL_MM):
                offs.append((lo[0] - bbox[0], lo[1] - bbox[1]))
                break
    if offs:
        clusters = {}
        for o in offs:
            clusters.setdefault((round(o[0], 1), round(o[1], 1)), []).append(o)
        best = max(clusters.values(), key=len)
        if len(best) >= 2 or len(offs) == 1:
            ox = sum(o[0] for o in best) / len(best)
            oy = sum(o[1] for o in best) / len(best)
            return (ox, oy)
    _oid, mat = model.build_items[picked[0]]
    return cell_offset(cell_of(mat))


def parse_bed(value):
    """Parse --bed WxD (millimetres) -> (width, depth).
    Raises ValueError on a bad value."""
    parts = value.split("x")
    if len(parts) != 2:
        raise ValueError("invalid --bed value '%s' (expected WxD in mm, e.g. 270x270)"
                         % value)
    try:
        w = float(parts[0])
        d = float(parts[1])
    except ValueError:
        raise ValueError("invalid --bed value '%s' (expected WxD in mm, e.g. 270x270)"
                         % value)
    if w <= 0 or d <= 0:
        raise ValueError("invalid --bed value '%s' (bed dimensions must be positive)"
                         % value)
    return (w, d)


def fail(message):
    print(json.dumps({"ok": False, "error": message}), file=sys.stderr)
    return 2


def main():
    parser = argparse.ArgumentParser(description="Convert a 3MF model to STL.")
    parser.add_argument("--in", dest="in_path", required=True,
                        help="input 3MF file")
    parser.add_argument("--out", dest="out_path", required=True,
                        help="output STL file")
    parser.add_argument("--item-object-id", dest="item_object_id", default=None,
                        help="export only the first build item with this "
                             "object id (one instance); default exports "
                             "every build item")
    parser.add_argument("--plate", dest="plate", type=int, default=None,
                        help="export only the build items on plate N "
                             "(1-based); they are recentered into that "
                             "plate's own frame")
    parser.add_argument("--bed", dest="bed", default=None,
                        help="fail when the exported STL is wider (X) or "
                             "deeper (Y) than WxD millimetres, e.g. 270x270")
    args = parser.parse_args()

    if args.item_object_id is not None and args.plate is not None:
        return fail("--plate and --item-object-id cannot be used together.")
    if args.plate is not None and args.plate < 1:
        return fail("--plate numbers start at 1.")
    bed = None
    if args.bed is not None:
        try:
            bed = parse_bed(args.bed)
        except ValueError as exc:
            return fail(str(exc))

    try:
        import numpy  # noqa: F401  (transforms + bounds below)
    except ImportError as exc:
        return fail("numpy is not installed: %s" % exc)

    try:
        model = ThreeMf(args.in_path)
    except Exception as exc:
        return fail("could not load 3MF: %s" % exc)

    plate_offset_mm = None
    try:
        if args.item_object_id is not None:
            picked = None
            for index, (oid, _matrix) in enumerate(model.build_items):
                if oid == args.item_object_id:
                    picked = index
                    break
            if picked is None:
                return fail("no build item with object id %s"
                            % args.item_object_id)
            meshes = model.build_item_meshes(picked)
            item_note = args.item_object_id
        elif args.plate is not None:
            config_plates = read_config_plates(model.zf)
            try:
                picked = select_plate_items(model, args.plate,
                                            config_plates, model.zf)
            except ValueError as exc:
                return fail(str(exc))
            json_entries = read_plate_json(model.zf, args.plate)
            ox, oy = plate_offset(model, picked, json_entries)
            plate_offset_mm = [ox, oy]
            meshes = []
            for index in picked:
                for verts, faces in model.build_item_meshes(index):
                    shifted = [(x - ox, y - oy, z) for (x, y, z) in verts]
                    meshes.append((shifted, faces))
            item_note = None
        else:
            meshes = []
            for index in range(len(model.build_items)):
                meshes.extend(model.build_item_meshes(index))
            item_note = None
        vertices, faces = merge_meshes(meshes)
    except ValueError as exc:
        return fail("could not resolve 3MF geometry: %s" % exc)
    except Exception as exc:
        return fail("could not resolve 3MF geometry: %s" % exc)

    if len(faces) == 0:
        return fail("3MF contains no triangles")

    if bed is not None:
        import numpy as np

        bounds = np.array(vertices, dtype=float)
        lo = bounds.min(axis=0)
        hi = bounds.max(axis=0)
        width = hi[0] - lo[0]
        depth = hi[1] - lo[1]
        if width > bed[0] or depth > bed[1]:
            plate_n = args.plate if args.plate is not None else 1
            return fail("Plate %d is %.1f mm wide x %.1f mm deep, but the "
                        "bed is %.0f x %.0f mm -- the plate does not fit, "
                        "so it was not sliced."
                        % (plate_n, width, depth, bed[0], bed[1]))

    try:
        write_binary_stl(args.out_path, vertices, faces)
    except Exception as exc:
        return fail("could not write STL: %s" % exc)

    import numpy as np

    bounds = np.array(vertices, dtype=float)
    lo = bounds.min(axis=0).tolist()
    hi = bounds.max(axis=0).tolist()
    summary = {"ok": True,
               "triangles": int(len(faces)),
               "bounds_mm": [lo, hi],
               "bytes": os.path.getsize(args.out_path),
               "unit": model.unit,
               "build_items": len(model.build_items)}
    if item_note is not None:
        summary["item_object_id"] = item_note
    if args.plate is not None:
        summary["plate"] = args.plate
        summary["plate_build_items"] = len(picked)
        summary["plate_offset_mm"] = plate_offset_mm
    print(json.dumps(summary))
    return 0


if __name__ == "__main__":
    sys.exit(main())
