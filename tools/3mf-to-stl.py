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
  - Default (no --item-object-id): every build item in the file,
    at its placed position, merged into one STL -- the same output
    the old scene merge produced for single-mesh files, corrected
    for nested-component files. Units are scaled to millimetres
    from the 3MF unit attribute (millimetre by default).
  - --item-object-id <id>: only the FIRST build item whose
    objectid is <id> (its whole assembly, components resolved),
    at its placed position. This is the slice-quantity path's
    one-instance extraction: the assemble list arranges N copies
    of ONE instance, never N copies of a whole multi-instance
    plate. A build item with an unknown object id is an error.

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
    args = parser.parse_args()

    try:
        import numpy  # noqa: F401  (transforms + bounds below)
    except ImportError as exc:
        print(json.dumps({"ok": False,
                          "error": "numpy is not installed: %s" % exc}),
              file=sys.stderr)
        return 2

    try:
        model = ThreeMf(args.in_path)
    except Exception as exc:
        print(json.dumps({"ok": False,
                          "error": "could not load 3MF: %s" % exc}),
              file=sys.stderr)
        return 2

    try:
        if args.item_object_id is not None:
            picked = None
            for index, (oid, _matrix) in enumerate(model.build_items):
                if oid == args.item_object_id:
                    picked = index
                    break
            if picked is None:
                print(json.dumps({"ok": False,
                                  "error": "no build item with object id %s"
                                           % args.item_object_id}),
                      file=sys.stderr)
                return 2
            meshes = model.build_item_meshes(picked)
            item_note = args.item_object_id
        else:
            meshes = []
            for index in range(len(model.build_items)):
                meshes.extend(model.build_item_meshes(index))
            item_note = None
        vertices, faces = merge_meshes(meshes)
    except Exception as exc:
        print(json.dumps({"ok": False,
                          "error": "could not resolve 3MF geometry: %s" % exc}),
              file=sys.stderr)
        return 2

    if len(faces) == 0:
        print(json.dumps({"ok": False,
                          "error": "3MF contains no triangles"}),
              file=sys.stderr)
        return 2

    try:
        write_binary_stl(args.out_path, vertices, faces)
    except Exception as exc:
        print(json.dumps({"ok": False,
                          "error": "could not write STL: %s" % exc}),
              file=sys.stderr)
        return 2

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
    print(json.dumps(summary))
    return 0


if __name__ == "__main__":
    sys.exit(main())
