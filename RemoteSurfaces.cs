using StudioCore.Editors.MapEditor;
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
    ///     surfaces name=&lt;part|regex&gt; [min=x,y,z max=x,y,z] [normal=any|up|down|+x|-x|+z|-z|x,y,z] [bin=0.05] [limit=12]
    ///     [edges=open] [components=true] [types=MapPiece,Object]: per part the planes per direction (position along the normal, area, extent),
    ///     with edges=open the open edges (edges of only one triangle), with components=true the connected pieces (smallest first).
    /// </summary>
    private static IEnumerator Surfaces(JsonObject args, JsonObject result)
    {
        var view = GetView();
        var pattern = new Regex(RequireString(args, "name"), RegexOptions.IgnoreCase);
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

        var scene = new MeshScene(view, null, types);
        var items = scene.Items.Where(i => pattern.IsMatch(i.Ent.Name)).Take(20).ToList();
        if (items.Count == 0)
            throw new RemoteException("No part matches 'name' among the loaded render meshes");

        var outParts = new JsonArray();
        foreach (var item in items)
        {
            var tree = scene.TreeOf(item);
            if (tree == null)
            {
                outParts.Add(new JsonObject { ["part"] = item.Ent.Name, ["error"] = "model not readable" });
                continue;
            }

            // Triangles in world position, optionally within the box
            var tris = new List<(Vector3 A, Vector3 B, Vector3 C, Vector3 N, float Area)>();
            for (var t = 0; t < tree.TriangleCount; t++)
            {
                var inward = NormalPointsInward(tree, t, item.World);
                var a = Vector3.Transform(tree.Corners[t * 3], item.World);
                var b = Vector3.Transform(tree.Corners[t * 3 + 1], item.World);
                var c = Vector3.Transform(tree.Corners[t * 3 + 2], item.World);
                var cr = Vector3.Cross(b - a, c - a);
                var len = cr.Length();
                if (len < 1e-9f)
                    continue;
                if (boxMin != null && boxMax != null)
                {
                    var ctr = (a + b + c) / 3;
                    if (ctr.X < boxMin.Value.X || ctr.Y < boxMin.Value.Y || ctr.Z < boxMin.Value.Z ||
                        ctr.X > boxMax.Value.X || ctr.Y > boxMax.Value.Y || ctr.Z > boxMax.Value.Z)
                        continue;
                }

                tris.Add((a, b, c, inward ? -cr / len : cr / len, len / 2));
            }

            var entry = new JsonObject { ["part"] = item.Ent.Name, ["model"] = item.Model, ["triangles"] = tris.Count };

            // Planes per direction
            var planes = new List<JsonObject>();
            foreach (var (name, d) in dirs)
            {
                var groups = new Dictionary<int, (double Area, int Count, Vector3 Min, Vector3 Max, double Off)>();
                foreach (var tr in tris)
                {
                    if (Vector3.Dot(tr.N, d) < 0.95f)
                        continue;
                    var off = Vector3.Dot(d, (tr.A + tr.B + tr.C) / 3);
                    var key = (int)MathF.Round(off / bin);
                    var mn = Vector3.Min(tr.A, Vector3.Min(tr.B, tr.C));
                    var mx = Vector3.Max(tr.A, Vector3.Max(tr.B, tr.C));
                    groups[key] = groups.TryGetValue(key, out var g)
                        ? (g.Area + tr.Area, g.Count + 1, Vector3.Min(g.Min, mn), Vector3.Max(g.Max, mx), g.Off + off * tr.Area)
                        : (tr.Area, 1, mn, mx, off * tr.Area);
                }

                foreach (var (key, g) in groups)
                    planes.Add(new JsonObject
                    {
                        ["normal"] = name, ["offset"] = Math.Round(g.Off / g.Area, 3), ["area"] = Math.Round(g.Area, 3), ["triangles"] = g.Count,
                        ["min"] = ToJson(g.Min), ["max"] = ToJson(g.Max),
                    });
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

            outParts.Add(entry);
            yield return null;
        }

        result["bin"] = bin;
        result["parts"] = outParts;
        result["note"] = "Planes: triangles whose normal (by winding, inward-pointing normals flipped) deviates at most about 18 degrees from the direction, grouped by position along the normal in bin steps; " +
                         "area in m2; components sorted by area ascending (loose pieces first), welding 1 mm";
    }
}
