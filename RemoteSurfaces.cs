using SoulsFormats;
using StudioCore.Editors.MapEditor;
using StudioCore.Application;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace StudioCore.Utilities.Remote;

/// <summary>
///     surfaces: the planes of a part (position, area, extent), open edges and loose pieces, from the FLVER triangles in world position.
/// </summary>
public static partial class RemoteControl
{
    /// <summary>
    ///     surfaces (name=&lt;part|regex&gt; | model=&lt;map&gt;/&lt;model&gt;) [frame=world|local] [min=x,y,z max=x,y,z] [normal=any|up|down|+x|-x|+z|-z|x,y,z] [bin=0.05] [limit=12]
    ///     [edges=open] [components=true] [byMesh=true] [pair=&lt;regex&gt; pairMax=50] [types=MapPiece,Object]: per part the planes per direction (position along the normal, area, extent),
    ///     with edges=open the open edges (edges of only one triangle), with components=true the connected pieces (smallest first);
    ///     byMesh=true planes per mesh with material and texture, pair= the triangles of other parts inside this part's box.
    /// </summary>
    private static IEnumerator Surfaces(JsonObject args, JsonObject result)
    {
        var view = GetView();
        var bin = Math.Max(0.001f, GetFloat(args, "bin", 0.05f));
        var limit = (int)GetFloat(args, "limit", 12);
        var types = ParseTypes(GetString(args, "types"), "MapPiece", "Object", "DummyObject");
        var boxMin = GetVector(args, "min");
        var boxMax = GetVector(args, "max");
        var wantEdges = GetString(args, "edges") == "open";
        var wantComps = GetBool(args, "components", false);

        // Directions: list of normals; any = six axis directions
        var normalArg = (GetString(args, "normal") ?? "any").ToLowerInvariant();
        var dirs = new List<(string Name, Vector3 D)>();
        void AddDir(string n, Vector3 d) => dirs.Add((n, d));
        switch (normalArg)
        {
            case "any":
                AddDir("+y", Vector3.UnitY); AddDir("-y", -Vector3.UnitY); AddDir("+x", Vector3.UnitX); AddDir("-x", -Vector3.UnitX);
                AddDir("+z", Vector3.UnitZ); AddDir("-z", -Vector3.UnitZ);
                break;
            case "up": AddDir("+y", Vector3.UnitY); break;
            case "down": AddDir("-y", -Vector3.UnitY); break;
            case "+x": AddDir("+x", Vector3.UnitX); break;
            case "-x": AddDir("-x", -Vector3.UnitX); break;
            case "+y": AddDir("+y", Vector3.UnitY); break;
            case "-y": AddDir("-y", -Vector3.UnitY); break;
            case "+z": AddDir("+z", Vector3.UnitZ); break;
            case "-z": AddDir("-z", -Vector3.UnitZ); break;
            default:
                AddDir(normalArg, Vector3.Normalize(GetVector(args, "normal") ?? throw new RemoteException("normal must be any, up, down, +x, -x, +y, -y, +z, -z or x,y,z")));
                break;
        }

        var local = (GetString(args, "frame") ?? "world").ToLowerInvariant() switch
        {
            "world" => false,
            "local" => true,
            _ => throw new RemoteException("frame must be world or local"),
        };
        var byMesh = GetBool(args, "byMesh", false);
        var pairRx = GetString(args, "pair") is string pr ? Rx(pr) : null;
        var pairMax = (int)GetFloat(args, "pairMax", 50);
        var project = view.Editor.Project;

        // Sources: placed parts (name=) or an original model without a part (model=<map>/<model>, always in the model frame)
        var scene = new MeshScene(view, null, types);
        var sources = new List<(string Name, string Model, MeshItem Item, FLVER2 Flver)>();
        if (GetString(args, "model") is string modelArg)
        {
            var sl = modelArg.Replace('\\', '/').Split('/');
            if (sl.Length != 2 || !sl.All(x => Regex.IsMatch(x, "^[A-Za-z0-9_]+$")))
                throw new RemoteException("model must be <map>/<model>, e.g. m21_00_00_00/m001234 or obj/o240025");
            if (pairRx != null)
                throw new RemoteException("pair= needs placed parts (name=), not model=");
            local = true;
            sources.Add((modelArg, sl[1], null, ReadFlver(project, sl[0] == "obj" ? null : sl[0], sl[1]) ?? throw new RemoteException($"Model {modelArg} not readable")));
        }
        else
        {
            var pattern = Rx(RequireString(args, "name"));
            var items = scene.Items.Where(i => pattern.IsMatch(i.Ent.Name)).Take(20).ToList();
            if (items.Count == 0)
                throw new RemoteException("No part matches 'name' among the loaded render meshes");
            foreach (var item in items)
                sources.Add((item.Ent.Name, item.Model, item, SurfaceFlver(project, item)));
        }

        var outParts = new JsonArray();
        foreach (var (srcName, srcModel, item, flver) in sources)
        {
            if (flver == null)
            {
                outParts.Add(new JsonObject { ["part"] = srcName, ["error"] = "model not readable" });
                continue;
            }

            var m = local || item == null ? Matrix4x4.Identity : item.World;

            // Triangles in the chosen frame, optionally within the box; normal = front side (FLVER winding: the cross product points inward)
            var tris = new List<(Vector3 A, Vector3 B, Vector3 C, Vector3 N, float Area, int Mesh)>();
            foreach (var (la, lb, lc, mesh) in FlverTrianglesByMesh(flver))
            {
                var a = Vector3.Transform(la, m);
                var b = Vector3.Transform(lb, m);
                var c = Vector3.Transform(lc, m);
                var len = Vector3.Cross(b - a, c - a).Length();
                if (len < 1e-9f)
                    continue;
                if (boxMin != null && boxMax != null)
                {
                    var ctr = (a + b + c) / 3;
                    if (ctr.X < boxMin.Value.X || ctr.Y < boxMin.Value.Y || ctr.Z < boxMin.Value.Z ||
                        ctr.X > boxMax.Value.X || ctr.Y > boxMax.Value.Y || ctr.Z > boxMax.Value.Z)
                        continue;
                }

                var n = -FaceNormal(la, lb, lc, m);
                tris.Add((a, b, c, n, len / 2, mesh));
            }

            var entry = new JsonObject { ["part"] = srcName, ["model"] = srcModel, ["frame"] = local ? "local" : "world", ["triangles"] = tris.Count };

            // Planes per direction
            var planes = new List<JsonObject>();
            foreach (var (name, d) in dirs)
            {
                var groups = new Dictionary<(int, int), (double Area, int Count, Vector3 Min, Vector3 Max, double Off)>();
                foreach (var tr in tris)
                {
                    if (Vector3.Dot(tr.N, d) < 0.95f)
                        continue;
                    var off = Vector3.Dot(d, (tr.A + tr.B + tr.C) / 3);
                    var key = ((int)MathF.Round(off / bin), byMesh ? tr.Mesh : -1);
                    var mn = Vector3.Min(tr.A, Vector3.Min(tr.B, tr.C));
                    var mx = Vector3.Max(tr.A, Vector3.Max(tr.B, tr.C));
                    groups[key] = groups.TryGetValue(key, out var g)
                        ? (g.Area + tr.Area, g.Count + 1, Vector3.Min(g.Min, mn), Vector3.Max(g.Max, mx), g.Off + off * tr.Area)
                        : (tr.Area, 1, mn, mx, off * tr.Area);
                }

                foreach (var (key, g) in groups)
                {
                    var plane = new JsonObject
                    {
                        ["normal"] = name, ["offset"] = Math.Round(g.Off / g.Area, 3), ["area"] = Math.Round(g.Area, 3), ["triangles"] = g.Count,
                        ["min"] = ToJson(g.Min), ["max"] = ToJson(g.Max),
                    };
                    if (byMesh)
                        AddMeshInfo(plane, flver, key.Item2);
                    planes.Add(plane);
                }
            }

            entry["planes"] = new JsonArray(planes.OrderByDescending(p => (double)p["area"]).Take(limit).Select(p => (JsonNode)p).ToArray());
            entry["planeCount"] = planes.Count;

            if (wantEdges || wantComps)
            {
                // Welded vertices
                var weld = new Dictionary<(long, long, long), int>();
                var pos = new List<Vector3>();
                int W(Vector3 p)
                {
                    var k = ((long)MathF.Round(p.X / 1e-3f), (long)MathF.Round(p.Y / 1e-3f), (long)MathF.Round(p.Z / 1e-3f));
                    if (!weld.TryGetValue(k, out var i))
                    {
                        i = pos.Count;
                        pos.Add(p);
                        weld[k] = i;
                    }

                    return i;
                }

                var idx = tris.Select(tr => (W(tr.A), W(tr.B), W(tr.C))).ToList();

                if (wantEdges)
                {
                    var edges = new Dictionary<(int, int), int>();
                    foreach (var (a, b, c) in idx)
                    {
                        if (a == b || b == c || a == c)
                            continue;
                        foreach (var (u, v) in new[] { (a, b), (b, c), (c, a) })
                        {
                            var k = u < v ? (u, v) : (v, u);
                            edges[k] = edges.GetValueOrDefault(k) + 1;
                        }
                    }

                    var open = edges.Where(e => e.Value == 1).Select(e => (e.Key.Item1, e.Key.Item2, Len: Vector3.Distance(pos[e.Key.Item1], pos[e.Key.Item2]))).ToList();
                    entry["openEdges"] = new JsonObject
                    {
                        ["count"] = open.Count, ["length"] = Math.Round(open.Sum(e => e.Len), 2),
                        ["longest"] = new JsonArray(open.OrderByDescending(e => e.Len).Take(limit).Select(e => (JsonNode)new JsonObject
                        {
                            ["a"] = ToJson(pos[e.Item1]), ["b"] = ToJson(pos[e.Item2]), ["length"] = Round(e.Len),
                        }).ToArray()),
                    };
                }

                if (wantComps)
                {
                    var parent = Enumerable.Range(0, pos.Count).ToArray();
                    int Find(int x)
                    {
                        while (parent[x] != x)
                            x = parent[x] = parent[parent[x]];
                        return x;
                    }

                    foreach (var (a, b, c) in idx)
                    {
                        parent[Find(a)] = Find(b);
                        parent[Find(b)] = Find(c);
                    }

                    var comps = new Dictionary<int, (double Area, int Count, Vector3 Min, Vector3 Max)>();
                    for (var t = 0; t < tris.Count; t++)
                    {
                        var r = Find(idx[t].Item1);
                        var tr = tris[t];
                        var mn = Vector3.Min(tr.A, Vector3.Min(tr.B, tr.C));
                        var mx = Vector3.Max(tr.A, Vector3.Max(tr.B, tr.C));
                        comps[r] = comps.TryGetValue(r, out var g) ? (g.Area + tr.Area, g.Count + 1, Vector3.Min(g.Min, mn), Vector3.Max(g.Max, mx)) : (tr.Area, 1, mn, mx);
                    }

                    entry["componentCount"] = comps.Count;
                    entry["components"] = new JsonArray(comps.Values.OrderBy(g => g.Area).Take(limit).Select(g => (JsonNode)new JsonObject
                    {
                        ["area"] = Math.Round(g.Area, 3), ["triangles"] = g.Count, ["min"] = ToJson(g.Min), ["max"] = ToJson(g.Max),
                    }).ToArray());
                }
            }

            if (byMesh)
            {
                var meshes = new JsonArray();
                foreach (var grp in tris.GroupBy(t => t.Mesh).OrderBy(g => g.Key))
                {
                    var me = new JsonObject { ["triangles"] = grp.Count(), ["area"] = Math.Round(grp.Sum(t => (double)t.Area), 3) };
                    AddMeshInfo(me, flver, grp.Key);
                    meshes.Add(me);
                }

                entry["meshes"] = meshes;
            }

            if (pairRx != null)
            {
                // Triangles of the partner parts inside this part's box (min/max, else the model box with frame=local, else the world box)
                var pMin = boxMin ?? (local ? item.LMin : item.WMin);
                var pMax = boxMax ?? (local ? item.LMax : item.WMax);
                var toFrame = local ? item.Inv : Matrix4x4.Identity;
                var pairs = new JsonArray();
                // Preselection by world box, so pairMax only counts parts that touch the box
                var corners = new[] { pMin, pMax }.SelectMany(x => new[] { pMin, pMax }.SelectMany(y => new[] { pMin, pMax }.Select(z => new Vector3(x.X, y.Y, z.Z))))
                    .Select(v => local ? Vector3.Transform(v, item.World) : v).ToArray();
                var wbMin = corners.Aggregate(Vector3.Min);
                var wbMax = corners.Aggregate(Vector3.Max);
                var near = scene.Items.Where(i => i != item && pairRx.IsMatch(i.Ent.Name) &&
                                                  i.WMax.X >= wbMin.X && i.WMax.Y >= wbMin.Y && i.WMax.Z >= wbMin.Z &&
                                                  i.WMin.X <= wbMax.X && i.WMin.Y <= wbMax.Y && i.WMin.Z <= wbMax.Z).ToList();
                if (near.Count > pairMax)
                    entry["pairNote"] = $"only the first {pairMax} of {near.Count} touching parts; raise pairMax=";
                foreach (var other in near.Take(pairMax))
                {
                    var of = SurfaceFlver(project, other);
                    if (of == null)
                    {
                        pairs.Add(new JsonObject { ["part"] = other.Ent.Name, ["error"] = "model not readable" });
                        continue;
                    }

                    var om = other.World * toFrame;
                    var inBox = 0;
                    double area = 0;
                    var depth = 0f;
                    string depthSide = null;
                    Vector3? deepest = null;
                    var normals = new Dictionary<string, double>();
                    foreach (var (la, lb, lc, _) in FlverTrianglesByMesh(of))
                    {
                        var a = Vector3.Transform(la, om);
                        var b = Vector3.Transform(lb, om);
                        var c = Vector3.Transform(lc, om);
                        var ctr = (a + b + c) / 3;
                        if (ctr.X < pMin.X || ctr.Y < pMin.Y || ctr.Z < pMin.Z || ctr.X > pMax.X || ctr.Y > pMax.Y || ctr.Z > pMax.Z)
                            continue;
                        var ar = Vector3.Cross(b - a, c - a).Length() / 2;
                        if (ar < 1e-9f)
                            continue;
                        inBox++;
                        area += ar;
                        var n = -FaceNormal(la, lb, lc, om);
                        var ax = MathF.Abs(n.X) >= MathF.Abs(n.Y) && MathF.Abs(n.X) >= MathF.Abs(n.Z) ? (n.X >= 0 ? "+x" : "-x")
                            : MathF.Abs(n.Y) >= MathF.Abs(n.Z) ? (n.Y >= 0 ? "+y" : "-y") : (n.Z >= 0 ? "+z" : "-z");
                        normals[ax] = normals.GetValueOrDefault(ax) + ar;
                        foreach (var v in new[] { a, b, c })
                        {
                            if (v.X < pMin.X || v.Y < pMin.Y || v.Z < pMin.Z || v.X > pMax.X || v.Y > pMax.Y || v.Z > pMax.Z)
                                continue;
                            var sides = new[] { (v.X - pMin.X, "-x"), (pMax.X - v.X, "+x"), (v.Y - pMin.Y, "-y"), (pMax.Y - v.Y, "+y"), (v.Z - pMin.Z, "-z"), (pMax.Z - v.Z, "+z") };
                            var (dd, side) = sides.MinBy(t => t.Item1);
                            if (dd > depth)
                                (depth, depthSide, deepest) = (dd, side, v);
                        }
                    }

                    pairs.Add(new JsonObject
                    {
                        ["part"] = other.Ent.Name, ["model"] = other.Model, ["inBox"] = inBox, ["area"] = Math.Round(area, 3),
                        ["depth"] = Round(depth), ["depthSide"] = depthSide, ["deepest"] = deepest is Vector3 dv ? ToJson(dv) : null,
                        ["normals"] = new JsonObject(normals.OrderByDescending(kv => kv.Value).Select(kv => KeyValuePair.Create(kv.Key, (JsonNode)Math.Round(kv.Value, 3)))),
                    });
                }

                entry["box"] = new JsonObject { ["min"] = ToJson(pMin), ["max"] = ToJson(pMax) };
                entry["pair"] = new JsonArray(pairs.Where(p => p["inBox"] == null || (int)p["inBox"] > 0).Select(p => p.DeepClone()).ToArray());
                entry["pairChecked"] = pairs.Count;
            }

            outParts.Add(entry);
            yield return null;
        }

        result["bin"] = bin;
        result["parts"] = outParts;
        result["note"] = "Planes: triangles whose front side (FLVER winding, as view-parts backfaces=true) deviates at most about 18 degrees from the direction, grouped by position along the normal in bin steps; " +
                         "area in m2 (frame=local: in model units, without scale); components sorted by area ascending (loose pieces first), welding 1 mm; " +
                         "byMesh: planes per mesh with material/texture; pair: triangles of the partner with their centroid in the box, depth = deepest vertex to the nearest box side (depthSide)";
    }

    /// <summary>FLVER of the placed part; for copied parts from the source map</summary>
    private static FLVER2 SurfaceFlver(ProjectEntry project, MeshItem item) =>
        ReadFlver(project, item.Map, item.Model) ??
        (Origins.TryGetValue(item.Ent, out var origin) && origin[0] != item.Map ? ReadFlver(project, origin[0], item.Model) : null);

    /// <summary>Like FlverTriangles, with the mesh index per triangle</summary>
    private static List<(Vector3 A, Vector3 B, Vector3 C, int Mesh)> FlverTrianglesByMesh(FLVER2 flver)
    {
        var tris = new List<(Vector3, Vector3, Vector3, int)>();
        for (var mi = 0; mi < flver.Meshes.Count; mi++)
        {
            var mesh = flver.Meshes[mi];
            var fset = mesh.FaceSets.FirstOrDefault();
            if (fset == null)
                continue;
            var idx = fset.Triangulate(mesh.Vertices.Count < ushort.MaxValue);
            for (var i = 0; i + 2 < idx.Count; i += 3)
            {
                if (idx[i] >= mesh.Vertices.Count || idx[i + 1] >= mesh.Vertices.Count || idx[i + 2] >= mesh.Vertices.Count)
                    continue;
                tris.Add((mesh.Vertices[idx[i]].Position, mesh.Vertices[idx[i + 1]].Position, mesh.Vertices[idx[i + 2]].Position, mi));
            }
        }

        return tris;
    }

    /// <summary>Winding normal (cross product in model space) in the target frame, normalized; points inward, the front side is the opposite</summary>
    private static Vector3 FaceNormal(Vector3 a, Vector3 b, Vector3 c, Matrix4x4 m)
    {
        if (!Matrix4x4.Invert(m, out var inv))
            return Vector3.UnitY;
        var n = Vector3.TransformNormal(Vector3.Cross(b - a, c - a), Matrix4x4.Transpose(inv));
        return n.LengthSquared() > 0 ? Vector3.Normalize(n) : Vector3.UnitY;
    }

    private static void AddMeshInfo(JsonObject o, FLVER2 flver, int mesh)
    {
        o["mesh"] = mesh;
        if (mesh < 0 || mesh >= flver.Meshes.Count)
            return;
        var mi = flver.Meshes[mesh].MaterialIndex;
        if (mi < 0 || mi >= flver.Materials.Count)
            return;
        var mat = flver.Materials[mi];
        o["material"] = mat.Name;
        var tex = mat.Textures.FirstOrDefault(t => t.ParamName?.Contains("Diffuse", StringComparison.OrdinalIgnoreCase) == true) ?? mat.Textures.FirstOrDefault();
        o["texture"] = tex?.Path?.Split('\\', '/').Last();
    }
}
