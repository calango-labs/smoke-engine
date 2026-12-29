"""
Headless Blender 5.3+ GLB world authoring & editing tool for Smoke Engine.
Generates the 3-region synthetic reference world (courtyard, rampway, gallery + world_index.glb)
and performs deterministic, semantic-ID-targeted edits without opening a UI or modifying source files.

Usage:
  blender --background --factory-startup --disable-autoexec --python-exit-code 1 \
      --python tools/glb-world/world_author.py -- generate --out <dir> --seed 1337
  blender --background --factory-startup --disable-autoexec --python-exit-code 1 \
      --python tools/glb-world/world_author.py -- edit --input <in.glb> --output <out.glb> --ops <ops.json>
"""

import argparse
import hashlib
import json
import math
import os
import sys
import tempfile

import bpy
from mathutils import Euler, Matrix, Vector

GENERATOR_NAME = "Smoke.BlenderWorldAuthor"
GENERATOR_VERSION = "1.0.0"


def gltf_to_blender_pos(x: float, y: float, z: float) -> Vector:
    """Convert glTF/Smoke Y-up meters (X, Y, Z) to Blender Z-up (X, -Z, Y)."""
    return Vector((float(x), -float(z), float(y)))


def blender_to_gltf_pos(v: Vector) -> list[float]:
    """Convert Blender Z-up (X, Y, Z) to glTF/Smoke Y-up (X, Z, -Y)."""
    return [round(float(v.x), 6), round(float(v.z), 6), round(-float(v.y), 6)]


def clear_scene() -> None:
    bpy.ops.wm.read_factory_settings(use_empty=True)


def set_extras(obj, extras: dict) -> None:
    for k, v in extras.items():
        if isinstance(v, bool):
            obj[k] = bool(v)
        elif isinstance(v, (int, float, str)):
            obj[k] = v
        elif isinstance(v, (list, tuple)) and len(v) == 3:
            obj[k] = [float(v[0]), float(v[1]), float(v[2])]


def make_checker_image(name: str, color_a: tuple, color_b: tuple, size: int = 8):
    img = bpy.data.images.new(name=name, width=size, height=size, alpha=True)
    pixels = []
    for y in range(size):
        for x in range(size):
            c = color_a if ((x + y) % 2 == 0) else color_b
            pixels.extend(c)
    img.pixels = pixels
    img.pack()
    return img


def make_pbr_material(name: str, base_color: tuple, metallic: float = 0.05, roughness: float = 0.8, image=None):
    mat = bpy.data.materials.new(name=name)
    if not mat.node_tree:
        mat.use_nodes = True
    nodes = mat.node_tree.nodes
    links = mat.node_tree.links
    bsdf = nodes.get("Principled BSDF")
    if bsdf is not None:
        bsdf.inputs["Base Color"].default_value = base_color
        bsdf.inputs["Metallic"].default_value = metallic
        bsdf.inputs["Roughness"].default_value = roughness
        if image is not None:
            tex = nodes.new("ShaderNodeTexImage")
            tex.image = image
            links.new(tex.outputs["Color"], bsdf.inputs["Base Color"])
    return mat


def add_box_uvs(mesh) -> None:
    uv_layer = mesh.uv_layers.new(name="UVMap")
    quad_uvs = [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)]
    for poly in mesh.polygons:
        for idx, loop_index in enumerate(poly.loop_indices):
            uv_layer.data[loop_index].uv = quad_uvs[idx % 4]


def create_box_mesh(name: str, sx: float, sy: float, sz: float, material=None, offset_gltf=(0.0, 0.0, 0.0)):
    """Create a box mesh in Blender Z-up whose exported glTF size is (sx, sy, sz)."""
    # glTF (sx, sy, sz) -> Blender dimensions (sx, sz, sy)
    bx, by, bz = sx * 0.5, sz * 0.5, sy * 0.5
    ox, oy, oz = offset_gltf[0], -offset_gltf[2], offset_gltf[1]
    verts = [
        (-bx + ox, -by + oy, -bz + oz),
        ( bx + ox, -by + oy, -bz + oz),
        ( bx + ox,  by + oy, -bz + oz),
        (-bx + ox,  by + oy, -bz + oz),
        (-bx + ox, -by + oy,  bz + oz),
        ( bx + ox, -by + oy,  bz + oz),
        ( bx + ox,  by + oy,  bz + oz),
        (-bx + ox,  by + oy,  bz + oz),
    ]
    faces = [
        (4, 5, 6, 7),  # +Z top (glTF +Y)
        (0, 3, 2, 1),  # -Z bottom
        (0, 1, 5, 4),  # -Y front
        (2, 3, 7, 6),  # +Y back
        (1, 2, 6, 5),  # +X right
        (3, 0, 4, 7),  # -X left
    ]
    mesh = bpy.data.meshes.new(name)
    mesh.from_pydata(verts, [], faces)
    add_box_uvs(mesh)
    mesh.update()
    if material is not None:
        mesh.materials.append(material)
    return mesh


def create_ramp_mesh(name: str, width: float, length: float, height: float, material=None):
    """Create a ramp climbing from glTF (z=0, y=0) to (z=-length, y=height)."""
    hw = width * 0.5
    # glTF (x, y, z) -> Blender (x, -z, y)
    # z=0 -> by=0; z=-length -> by=+length; y=height -> bz=height
    verts = [
        (-hw, 0.0, 0.0),
        ( hw, 0.0, 0.0),
        ( hw, length, height),
        (-hw, length, height),
        (-hw, length, 0.0),
        ( hw, length, 0.0),
    ]
    faces = [
        (0, 1, 2, 3),  # Top walkable slope
        (5, 4, 3, 2),  # Back vertical face
    ]
    mesh = bpy.data.meshes.new(name)
    mesh.from_pydata(verts, [], faces)
    add_box_uvs(mesh)
    mesh.update()
    if material is not None:
        mesh.materials.append(material)
    return mesh


def create_uv_sphere_mesh(name: str, radius: float, segments: int, rings: int, material=None):
    bpy.ops.mesh.primitive_uv_sphere_add(segments=segments, ring_count=rings, radius=radius, location=(0, 0, 0))
    obj = bpy.context.active_object
    mesh = obj.data
    mesh.name = name
    mesh.polygons.foreach_set("use_smooth", [True] * len(mesh.polygons))
    mesh.update()
    if material is not None:
        mesh.materials.append(material)
    bpy.data.objects.remove(obj, do_unlink=True)
    return mesh


def add_mesh_object(name: str, mesh, gltf_pos=(0.0, 0.0, 0.0), extras=None, parent=None, rot_y_rad=0.0, scale=(1.0, 1.0, 1.0)):
    obj = bpy.data.objects.new(name, mesh)
    bpy.context.scene.collection.objects.link(obj)
    obj.location = gltf_to_blender_pos(*gltf_pos)
    obj.rotation_euler = Euler((0.0, 0.0, rot_y_rad), "XYZ")
    obj.scale = Vector((scale[0], scale[2], scale[1]))
    if parent is not None:
        obj.parent = parent
    if extras:
        set_extras(obj, extras)
    return obj


def add_empty_object(name: str, gltf_pos=(0.0, 0.0, 0.0), extras=None, parent=None, rot_y_rad=0.0, scale=(1.0, 1.0, 1.0)):
    obj = bpy.data.objects.new(name, None)
    bpy.context.scene.collection.objects.link(obj)
    obj.location = gltf_to_blender_pos(*gltf_pos)
    obj.rotation_euler = Euler((0.0, 0.0, rot_y_rad), "XYZ")
    obj.scale = Vector((scale[0], scale[2], scale[1]))
    if parent is not None:
        obj.parent = parent
    if extras:
        set_extras(obj, extras)
    return obj


def export_glb(filepath: str) -> None:
    os.makedirs(os.path.dirname(os.path.abspath(filepath)), exist_ok=True)
    bpy.ops.export_scene.gltf(
        filepath=filepath,
        export_format="GLB",
        export_yup=True,
        export_extras=True,
        export_materials="EXPORT",
        export_texcoords=True,
        export_normals=True,
        export_animations=False,
    )


def sha256_file(path: str) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(65536), b""):
            h.update(chunk)
    return h.hexdigest()


def generate_world(out_dir: str, seed: int) -> dict:
    os.makedirs(out_dir, exist_ok=True)

    # 1. Courtyard region
    clear_scene()
    stone_img = make_checker_image("StoneAlbedo", (0.71, 0.75, 0.78, 1.0), (0.47, 0.51, 0.57, 1.0))
    stone_dup = make_checker_image("StoneAlbedoDuplicate", (0.71, 0.75, 0.78, 1.0), (0.47, 0.51, 0.57, 1.0))

    mat_floor = make_pbr_material("FloorStone", (0.72, 0.74, 0.78, 1.0), 0.05, 0.85, stone_img)
    mat_wall = make_pbr_material("WallConcrete", (0.45, 0.48, 0.52, 1.0), 0.05, 0.90)
    mat_pillar = make_pbr_material("PillarTrim", (0.80, 0.68, 0.42, 1.0), 0.25, 0.55, stone_img)
    mat_gate = make_pbr_material("GateMetal", (0.85, 0.28, 0.20, 1.0), 0.65, 0.35)
    mat_dome = make_pbr_material("DomeMarble", (0.88, 0.86, 0.82, 1.0), 0.10, 0.40, stone_dup)

    floor_mesh = create_box_mesh("CourtyardFloorMesh", 16.0, 1.0, 20.0, mat_floor)
    wall_mesh = create_box_mesh("DividerWallMesh", 1.2, 3.0, 11.0, mat_wall)
    pillar_mesh = create_box_mesh("SharedPillarMesh", 0.8, 3.2, 0.8, mat_pillar, offset_gltf=(0.15, 1.6, 0.0))
    gate_mesh = create_box_mesh("GateMesh", 5.6, 3.0, 0.8, mat_gate)
    hazard_mesh = create_box_mesh("HazardBoxMesh", 2.0, 1.8, 2.0, mat_gate)
    dome_mesh = create_uv_sphere_mesh("DomeStatueMesh", radius=1.0, segments=32, rings=20, material=mat_dome)

    add_mesh_object("CourtyardFloor", floor_mesh, (0.0, -0.5, 0.0),
                    {"semanticId": "courtyard.floor", "role": "walkable_surface", "navWalkable": True, "collision": True})
    add_mesh_object("DividerWall", wall_mesh, (-2.8, 1.5, -1.5),
                    {"semanticId": "courtyard.divider_wall", "role": "obstacle", "collision": True})
    add_mesh_object("EastWall", wall_mesh, (3.4, 1.5, -2.5),
                    {"semanticId": "courtyard.east_wall", "role": "obstacle", "collision": True})
    add_empty_object("SpawnMarker", (0.0, 0.0, 6.0),
                     {"semanticId": "courtyard.spawn", "role": "spawn", "region": "courtyard"})
    add_mesh_object("DirectGate", gate_mesh, (0.3, 1.5, -4.0),
                    {"semanticId": "courtyard.gate", "role": "gate", "interaction": "toggle", "collision": False, "dynamicGate": True})
    add_empty_object("ConsoleMarker", (2.0, 0.0, 2.0),
                     {"semanticId": "courtyard.console", "role": "interaction", "interaction": "open"})
    add_mesh_object("HazardZone", hazard_mesh, (4.5, 0.9, 4.5),
                    {"semanticId": "courtyard.hazard", "role": "exclusion_zone", "collision": True})

    # 3-level hierarchy with empty root, empty pivot with scale, and shared pillar mesh
    rig_root = add_empty_object("RigRoot", (-6.0, 0.0, 5.0),
                                {"semanticId": "courtyard.rig_root", "role": "group"}, rot_y_rad=math.pi * 0.25)
    rig_pivot = add_empty_object("RigPivot", (0.5, 0.0, 0.25),
                                 {"semanticId": "courtyard.rig_pivot", "role": "pivot"}, parent=rig_root, scale=(1.1, 1.1, 1.1))
    add_mesh_object("PillarInstanceA", pillar_mesh, (0.25, 0.0, 0.0),
                    {"semanticId": "courtyard.pillar_a", "role": "prop", "collision": False}, parent=rig_pivot)
    add_mesh_object("PillarInstanceB", pillar_mesh, (6.2, 0.0, -6.5),
                    {"semanticId": "courtyard.pillar_b", "role": "prop", "collision": False})
    add_mesh_object("DomeStatue", dome_mesh, (6.0, 1.0, 0.0),
                    {"semanticId": "courtyard.dome_statue", "role": "decorative", "collision": False})
    add_empty_object("PortalToRampway", (0.0, 0.0, -10.0),
                     {"semanticId": "portal.courtyard_to_rampway", "role": "portal",
                      "targetRegion": "rampway", "targetPortal": "portal.rampway_from_courtyard"})

    courtyard_path = os.path.join(out_dir, "courtyard.glb")
    export_glb(courtyard_path)

    # 2. Rampway region
    clear_scene()
    stone_img = make_checker_image("StoneAlbedo", (0.71, 0.75, 0.78, 1.0), (0.47, 0.51, 0.57, 1.0))
    mat_ramp = make_pbr_material("RampStone", (0.65, 0.67, 0.72, 1.0), 0.05, 0.85, stone_img)
    mat_pillar = make_pbr_material("PillarTrim", (0.80, 0.68, 0.42, 1.0), 0.25, 0.55, stone_img)
    mat_barrier = make_pbr_material("BarrierRed", (0.88, 0.22, 0.18, 1.0), 0.20, 0.60)

    lower_mesh = create_box_mesh("LowerDeckMesh", 14.0, 1.0, 8.0, mat_ramp)
    under_mesh = create_box_mesh("UnderChamberMesh", 8.0, 1.0, 12.0, mat_ramp)
    slope_mesh = create_ramp_mesh("RampSlopeMesh", 6.0, 6.0, 3.0, mat_ramp)
    upper_mesh = create_box_mesh("UpperLandingMesh", 14.0, 0.6, 6.0, mat_ramp)
    pillar_mesh = create_box_mesh("SharedPillarMesh", 0.8, 3.2, 0.8, mat_pillar, offset_gltf=(0.15, 1.6, 0.0))
    barrier_mesh = create_box_mesh("RampBarrierMesh", 6.4, 2.4, 1.0, mat_barrier)

    add_mesh_object("RampLowerDeck", lower_mesh, (0.0, -0.5, -14.0),
                    {"semanticId": "rampway.lower_deck", "role": "walkable_surface", "navWalkable": True, "collision": True})
    add_mesh_object("RampUnderChamber", under_mesh, (0.0, -0.5, -24.0),
                    {"semanticId": "rampway.under_chamber", "role": "walkable_surface", "navWalkable": True, "collision": True})
    add_mesh_object("RampSlope", slope_mesh, (0.0, 0.0, -18.0),
                    {"semanticId": "rampway.slope", "role": "walkable_surface", "navWalkable": True, "collision": True})
    add_mesh_object("RampUpperLanding", upper_mesh, (0.0, 2.7, -27.0),
                    {"semanticId": "rampway.upper_deck", "role": "walkable_surface", "navWalkable": True, "collision": True})
    add_mesh_object("RampSharedPillar", pillar_mesh, (-5.5, 0.0, -14.0),
                    {"semanticId": "rampway.pillar_shared", "role": "prop", "collision": False})
    add_mesh_object("RampBarrier", barrier_mesh, (5.5, 1.2, -15.0),
                    {"semanticId": "rampway.barrier", "role": "obstacle", "collision": True})
    add_empty_object("RampUnderGoalCheck", (0.0, 0.0, -27.0),
                     {"semanticId": "rampway.under_goal", "role": "waypoint"})
    add_empty_object("RampUpperGoal", (0.0, 3.0, -27.0),
                     {"semanticId": "rampway.upper_landing", "role": "objective"})
    add_empty_object("PortalFromCourtyard", (0.0, 0.0, -10.0),
                     {"semanticId": "portal.rampway_from_courtyard", "role": "portal",
                      "targetRegion": "courtyard", "targetPortal": "portal.courtyard_to_rampway"})
    add_empty_object("PortalToGallery", (0.0, 3.0, -30.0),
                     {"semanticId": "portal.rampway_to_gallery", "role": "portal",
                      "targetRegion": "gallery", "targetPortal": "portal.gallery_from_rampway"})

    rampway_path = os.path.join(out_dir, "rampway.glb")
    export_glb(rampway_path)

    # 3. Gallery region
    clear_scene()
    gal_img = make_checker_image("GalleryTile", (0.24, 0.47, 0.69, 1.0), (0.18, 0.37, 0.57, 1.0))
    mat_gal_floor = make_pbr_material("GalleryFloorMat", (0.55, 0.65, 0.78, 1.0), 0.10, 0.65, gal_img)
    mat_gal_arch = make_pbr_material("GalleryArchMat", (0.25, 0.55, 0.80, 1.0), 0.35, 0.45)
    mat_gal_door = make_pbr_material("GalleryDoorMat", (0.90, 0.65, 0.15, 1.0), 0.50, 0.40)

    gal_floor = create_box_mesh("GalleryFloorMesh", 16.0, 0.6, 20.0, mat_gal_floor)
    gal_arch = create_box_mesh("GalleryArchMesh", 2.4, 4.2, 1.2, mat_gal_arch)
    gal_door = create_box_mesh("GalleryDoorMesh", 3.0, 2.8, 0.5, mat_gal_door)

    add_mesh_object("GalleryFloor", gal_floor, (0.0, 2.7, -40.0),
                    {"semanticId": "gallery.floor", "role": "walkable_surface", "navWalkable": True, "collision": True})
    add_mesh_object("GalleryExclusiveArch", gal_arch, (-5.0, 5.1, -40.0),
                    {"semanticId": "gallery.arch", "role": "prop", "collision": False})
    add_mesh_object("GalleryLogicalDoor", gal_door, (4.5, 4.4, -38.0),
                    {"semanticId": "gallery.door", "role": "door", "interaction": "open", "collision": False})
    add_empty_object("GalleryTerminal", (2.5, 3.0, -42.0),
                     {"semanticId": "gallery.terminal", "role": "interaction", "interaction": "activate"})
    add_empty_object("GalleryExitObjective", (0.0, 3.0, -46.0),
                     {"semanticId": "gallery.exit", "role": "objective", "interaction": "complete"})
    add_empty_object("PortalFromRampway", (0.0, 3.0, -30.0),
                     {"semanticId": "portal.gallery_from_rampway", "role": "portal",
                      "targetRegion": "rampway", "targetPortal": "portal.rampway_to_gallery"})

    gallery_path = os.path.join(out_dir, "gallery.glb")
    export_glb(gallery_path)

    # 4. World Index GLB (empty marker hierarchy referencing the 3 region GLBs)
    clear_scene()
    root = add_empty_object("WorldRoot", (0.0, 0.0, 0.0),
                            {"semanticId": "world.root", "role": "world_index", "seed": int(seed),
                             "generator": GENERATOR_NAME, "generatorVersion": GENERATOR_VERSION})
    add_empty_object("Region_Courtyard", (0.0, 0.0, 0.0),
                     {"semanticId": "region.courtyard", "role": "region_ref", "regionId": "courtyard",
                      "sourceFile": "courtyard.glb", "boundsMin": [-9.0, -1.0, -10.0], "boundsMax": [9.0, 7.0, 10.0]},
                     parent=root)
    add_empty_object("Region_Rampway", (0.0, 0.0, 0.0),
                     {"semanticId": "region.rampway", "role": "region_ref", "regionId": "rampway",
                      "sourceFile": "rampway.glb", "boundsMin": [-9.0, -1.0, -30.0], "boundsMax": [9.0, 8.0, -10.0]},
                     parent=root)
    add_empty_object("Region_Gallery", (0.0, 0.0, 0.0),
                     {"semanticId": "region.gallery", "role": "region_ref", "regionId": "gallery",
                      "sourceFile": "gallery.glb", "boundsMin": [-9.0, 1.5, -50.0], "boundsMax": [9.0, 10.0, -30.0]},
                     parent=root)

    index_path = os.path.join(out_dir, "world_index.glb")
    export_glb(index_path)

    return {
        "status": "ok",
        "generator": GENERATOR_NAME,
        "generatorVersion": GENERATOR_VERSION,
        "blenderVersion": bpy.app.version_string,
        "seed": seed,
        "files": {
            "index": index_path,
            "courtyard": courtyard_path,
            "rampway": rampway_path,
            "gallery": gallery_path,
        },
        "sha256": {
            "world_index.glb": sha256_file(index_path),
            "courtyard.glb": sha256_file(courtyard_path),
            "rampway.glb": sha256_file(rampway_path),
            "gallery.glb": sha256_file(gallery_path),
        },
        "controlIds": [
            "courtyard.spawn",
            "courtyard.gate",
            "courtyard.pillar_a",
            "courtyard.pillar_b",
            "courtyard.dome_statue",
            "rampway.barrier",
            "rampway.upper_landing",
            "gallery.door",
            "gallery.exit",
        ],
    }


def find_unique_by_semantic_id(semantic_id: str):
    matches = [obj for obj in bpy.data.objects if obj.get("semanticId") == semantic_id]
    if len(matches) == 0:
        raise ValueError(f"SELECTION_NOT_FOUND: No object with semanticId '{semantic_id}'.")
    if len(matches) > 1:
        raise ValueError(f"SELECTION_AMBIGUOUS: Found {len(matches)} objects with semanticId '{semantic_id}'.")
    return matches[0]


def edit_glb(input_path: str, output_path: str, ops_path: str) -> dict:
    in_abs = os.path.abspath(input_path)
    out_abs = os.path.abspath(output_path)
    if os.path.normcase(in_abs) == os.path.normcase(out_abs):
        raise ValueError("IMMUTABLE_SOURCE: Output path must differ from input path.")

    with open(ops_path, "r", encoding="utf-8-sig") as f:
        spec = json.load(f)

    base_sha = sha256_file(in_abs)
    expected_base = spec.get("expectedBaseSha256")
    if expected_base and expected_base.lower() != base_sha.lower():
        raise ValueError(f"BASE_VERSION_MISMATCH: expected {expected_base}, actual {base_sha}.")

    clear_scene()
    bpy.ops.import_scene.gltf(filepath=in_abs)

    applied = []
    for op in spec.get("operations", []):
        kind = op.get("op")
        if kind == "move":
            obj = find_unique_by_semantic_id(op["semanticId"])
            space = op.get("space", "world")
            pos = op.get("position")
            rot_y_deg = op.get("rotationYDegrees")
            before_pos = blender_to_gltf_pos(obj.matrix_world.translation)
            if pos is not None:
                b_pos = gltf_to_blender_pos(pos[0], pos[1], pos[2])
                if space == "world" and obj.parent is not None:
                    obj.location = obj.parent.matrix_world.inverted() @ b_pos
                else:
                    obj.location = b_pos
            if rot_y_deg is not None:
                obj.rotation_euler = Euler((0.0, 0.0, math.radians(float(rot_y_deg))), "XYZ")
            bpy.context.view_layer.update()
            after_pos = blender_to_gltf_pos(obj.matrix_world.translation)
            applied.append({"op": "move", "semanticId": op["semanticId"], "space": space, "before": before_pos, "after": after_pos})

        elif kind == "set_extra":
            obj = find_unique_by_semantic_id(op["semanticId"])
            set_extras(obj, {op["key"]: op["value"]})
            applied.append({"op": "set_extra", "semanticId": op["semanticId"], "key": op["key"], "value": op["value"]})

        elif kind == "duplicate":
            src = find_unique_by_semantic_id(op["semanticId"])
            new_id = op["newSemanticId"]
            if any(o.get("semanticId") == new_id for o in bpy.data.objects):
                raise ValueError(f"DUPLICATE_TARGET_ID: semanticId '{new_id}' already exists.")
            dup = src.copy()
            if op.get("copyMeshData", False) and src.data is not None:
                dup.data = src.data.copy()
            bpy.context.scene.collection.objects.link(dup)
            dup.name = op.get("newName", f"{src.name}_Copy")
            dup["semanticId"] = new_id
            if "position" in op:
                p = op["position"]
                dup.location = gltf_to_blender_pos(p[0], p[1], p[2])
            applied.append({"op": "duplicate", "sourceId": op["semanticId"], "newSemanticId": new_id})

        elif kind == "add_box":
            new_id = op["semanticId"]
            if any(o.get("semanticId") == new_id for o in bpy.data.objects):
                raise ValueError(f"DUPLICATE_TARGET_ID: semanticId '{new_id}' already exists.")
            size = op.get("size", [1.0, 1.0, 1.0])
            pos = op.get("position", [0.0, 0.0, 0.0])
            mat = make_pbr_material(f"Mat_{new_id}", (0.7, 0.7, 0.7, 1.0))
            mesh = create_box_mesh(f"Mesh_{new_id}", size[0], size[1], size[2], mat)
            extras = dict(op.get("extras", {}))
            extras["semanticId"] = new_id
            add_mesh_object(op.get("name", new_id), mesh, tuple(pos), extras)
            applied.append({"op": "add_box", "semanticId": new_id})

        elif kind == "remove":
            obj = find_unique_by_semantic_id(op["semanticId"])
            bpy.data.objects.remove(obj, do_unlink=True)
            applied.append({"op": "remove", "semanticId": op["semanticId"]})

        elif kind == "edit_material":
            obj = find_unique_by_semantic_id(op["semanticId"])
            if obj.data is None or not hasattr(obj.data, "materials") or len(obj.data.materials) == 0:
                raise ValueError(f"NO_MATERIAL: Object '{op['semanticId']}' has no material.")
            scope = op.get("scope", "instance")
            if scope == "instance":
                # Clone mesh & material locally so unselected instances sharing the mesh/material stay untouched!
                if obj.data.users > 1:
                    obj.data = obj.data.copy()
                mat = obj.data.materials[0].copy()
                mat.name = f"{mat.name}_Override_{op['semanticId']}"
                obj.data.materials[0] = mat
            else:
                mat = obj.data.materials[0]
            bsdf = mat.node_tree.nodes.get("Principled BSDF") if mat.use_nodes else None
            if bsdf is not None:
                if "baseColor" in op:
                    c = op["baseColor"]
                    bsdf.inputs["Base Color"].default_value = (float(c[0]), float(c[1]), float(c[2]), float(c[3] if len(c) > 3 else 1.0))
                if "roughness" in op:
                    bsdf.inputs["Roughness"].default_value = float(op["roughness"])
                if "metallic" in op:
                    bsdf.inputs["Metallic"].default_value = float(op["metallic"])
            applied.append({"op": "edit_material", "semanticId": op["semanticId"], "scope": scope, "materialName": mat.name})

        else:
            raise ValueError(f"UNSUPPORTED_OP: Unknown operation '{kind}'.")

    # Export atomically via temp file in destination directory
    out_dir = os.path.dirname(out_abs)
    os.makedirs(out_dir, exist_ok=True)
    fd, tmp_path = tempfile.mkstemp(prefix=".glb_edit_", suffix=".glb", dir=out_dir)
    os.close(fd)
    try:
        export_glb(tmp_path)
        os.replace(tmp_path, out_abs)
    except Exception:
        if os.path.exists(tmp_path):
            os.remove(tmp_path)
        raise

    return {
        "status": "ok",
        "blenderVersion": bpy.app.version_string,
        "inputPath": in_abs,
        "outputPath": out_abs,
        "baseSha256": base_sha,
        "outputSha256": sha256_file(out_abs),
        "appliedOperations": applied,
        "totalObjects": len(bpy.data.objects),
    }


def main() -> int:
    argv = sys.argv
    if "--" in argv:
        argv = argv[argv.index("--") + 1 :]
    else:
        argv = []

    parser = argparse.ArgumentParser(description="Smoke Engine headless Blender GLB world tool")
    sub = parser.add_subparsers(dest="cmd", required=True)

    p_gen = sub.add_parser("generate")
    p_gen.add_argument("--out", required=True)
    p_gen.add_argument("--seed", type=int, default=1337)
    p_gen.add_argument("--report", default=None)

    p_edit = sub.add_parser("edit")
    p_edit.add_argument("--input", required=True)
    p_edit.add_argument("--output", required=True)
    p_edit.add_argument("--ops", required=True)
    p_edit.add_argument("--report", default=None)

    args = parser.parse_args(argv)
    try:
        if args.cmd == "generate":
            result = generate_world(args.out, args.seed)
        else:
            result = edit_glb(args.input, args.output, args.ops)

        text = json.dumps(result, indent=2)
        if args.report:
            os.makedirs(os.path.dirname(os.path.abspath(args.report)), exist_ok=True)
            with open(args.report, "w", encoding="utf-8") as f:
                f.write(text)
        print(text)
        return 0
    except Exception as exc:
        err = {"status": "error", "error": str(exc)}
        print(json.dumps(err, indent=2), file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
