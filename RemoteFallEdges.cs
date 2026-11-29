using StudioCore.Application;
using StudioCore.Editors.MapEditor;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;

namespace StudioCore.Utilities.Remote;

/// <summary>
///     fall-edges: outer edges of walkable collision with a drop behind them (fall edges), within the box.
/// </summary>
public static partial class RemoteControl
{
    /// <summary>
    ///     fall-edges min=x,y,z max=x,y,z [minDrop=3] [probe=0.25] [rise=0.5] [normalY=0.5] [limit=50] [draw=true] [out=&lt;file.json&gt;]:
    ///     outer edges (edge of only one walkable triangle, normal Y &gt;= normalY) of the collision (current one, also from collision-load), behind which
    ///     the ground (from edge height + rise, probe m behind the edge) is at least minDrop m lower or missing. Result as edge runs
    ///     (connected edges), with draw=true as lines in the layer fall-edges.
    /// </summary>
    private static IEnumerator FallEdges(JsonObject args, JsonObject result)
    {
        var view = GetView();
        var (lo, hi) = Region3(args);
        var minDrop = GetFloat(args, "minDrop", 3);
        var probe = GetFloat(args, "probe", 0.25f);
        var rise = GetFloat(args, "rise", 0.5f);
        var normalY = GetFloat(args, "normalY", 0.5f);
        var limit = (int)GetFloat(args, "limit", 50);
        var pad = new Vector3(1.5f);

        var collision = EnsureCollision(view, 300);
        while (collision.MoveNext())
            yield return null;
        var set = view.FirstPersonCollision.Current;

        var kept = new List<(Vector3 A, Vector3 B, float Drop, string Part, int Mesh, int VA, int VB)>();
        var scratch = new List<int>();
        var slice = new Slicer();
        var meshNo = 0;
        var edgesTotal = 0;

        foreach (var mesh in set.Meshes)
        {
            meshNo++;
            if (!FirstPersonTriangleTree.BoxBox(lo - pad, hi + pad, mesh.Tree.Min, mesh.Tree.Max))
                continue;

            scratch.Clear();
            mesh.Tree.Overlap(lo - pad, hi + pad, scratch);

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

            // edge -> (count, third vertex of the first triangle)
            var edges = new Dictionary<(int, int), (int Count, int C)>();
            foreach (var t in scratch)
            {
                var a = W(mesh.Tree.Corners[t * 3]);
                var b = W(mesh.Tree.Corners[t * 3 + 1]);
                var c = W(mesh.Tree.Corners[t * 3 + 2]);
                if (a == b || b == c || a == c)
                    continue;
                if (MathF.Abs(mesh.Tree.Normal(t).Y) < normalY)
                    continue;      // only walkable triangles contribute edges
                foreach (var (u, v, w) in new[] { (a, b, c), (b, c, a), (c, a, b) })
                {
                    var k = u < v ? (u, v) : (v, u);
                    edges[k] = edges.TryGetValue(k, out var e) ? (e.Count + 1, e.C) : (1, w);
                }
            }

            foreach (var (k, e) in edges)
            {
                if (e.Count != 1)
                    continue;
                var a = pos[k.Item1];
                var b = pos[k.Item2];
                var mid = (a + b) / 2;
                if (mid.X < lo.X || mid.Y < lo.Y || mid.Z < lo.Z || mid.X > hi.X || mid.Y > hi.Y || mid.Z > hi.Z)
                    continue;
                var d = b - a;
                var flat = new Vector2(d.X, d.Z);
                if (flat.LengthSquared() < 0.0025f)
                    continue;      // vertical edge
                edgesTotal++;
                var perp = Vector2.Normalize(new Vector2(flat.Y, -flat.X));
                var toThird = new Vector2(pos[e.C].X - a.X, pos[e.C].Z - a.Z);
                if (Vector2.Dot(perp, toThird) > 0)
                    perp = -perp;      // outward, away from the triangle
                var origin = new Vector3(mid.X + perp.X * probe, mid.Y + rise, mid.Z + perp.Y * probe);
                var drop = set.RayCast(origin, -Vector3.UnitY, 5000, out var hit) ? mid.Y - hit.Point.Y : float.PositiveInfinity;
                if (drop >= minDrop)
                    kept.Add((a, b, drop, mesh.PartName, meshNo, k.Item1, k.Item2));
            }

            if (slice.Due)
            {
                slice.Before();
                yield return null;
                slice.After();
            }
        }

        // Edge runs: edges of the same collision that share a vertex
        var parent = Enumerable.Range(0, kept.Count).ToArray();
        int Find(int x)
        {
            while (parent[x] != x)
                x = parent[x] = parent[parent[x]];
            return x;
        }

        var byVertex = new Dictionary<(int, int), int>();
        for (var i = 0; i < kept.Count; i++)
        {
            foreach (var v in new[] { kept[i].VA, kept[i].VB })
            {
                var key = (kept[i].Mesh, v);
                if (byVertex.TryGetValue(key, out var j))
                    parent[Find(i)] = Find(j);
                else
                    byVertex[key] = i;
            }
        }

        var runs = kept.Select((e, i) => (e, root: Find(i))).GroupBy(x => x.root).Select(g =>
        {
            var es = g.Select(x => x.e).ToList();
            var mn = es.Aggregate(new Vector3(float.MaxValue), (m, e) => Vector3.Min(m, Vector3.Min(e.A, e.B)));
            var mx = es.Aggregate(new Vector3(float.MinValue), (m, e) => Vector3.Max(m, Vector3.Max(e.A, e.B)));
            var finite = es.Where(e => float.IsFinite(e.Drop)).Select(e => e.Drop).ToList();
            return new
            {
                Edges = es.Count, Length = es.Sum(e => Vector3.Distance(e.A, e.B)), Min = mn, Max = mx, Part = es[0].Part,
                DropMin = finite.Count > 0 ? finite.Min() : float.PositiveInfinity, DropMax = finite.Count > 0 ? finite.Max() : float.PositiveInfinity,
                Void = es.Count(e => !float.IsFinite(e.Drop)), First = es[0],
            };
        }).OrderByDescending(r => r.Length).ToList();

        result["edgesChecked"] = edgesTotal;
        result["edgesFall"] = kept.Count;
        result["runCount"] = runs.Count;
        result["lengthTotal"] = Math.Round(runs.Sum(r => r.Length), 1);
        result["runs"] = new JsonArray(runs.Take(limit).Select(r => (JsonNode)new JsonObject
        {
            ["part"] = r.Part, ["edges"] = r.Edges, ["length"] = Math.Round(r.Length, 2),
            ["dropMin"] = float.IsFinite(r.DropMin) ? Round(r.DropMin) : null, ["dropMax"] = float.IsFinite(r.DropMax) ? Round(r.DropMax) : null,
            ["voidEdges"] = r.Void, ["min"] = ToJson(r.Min), ["max"] = ToJson(r.Max), ["from"] = ToJson(r.First.A), ["to"] = ToJson(r.First.B),
        }).ToArray());
        result["note"] = "Edge run = connected fall edges of one collision file; dropMax/voidEdges: edges with no ground below (abyss) have no numeric value. " +
                         "Without reachability (also edges on unreachable surfaces); minDrop 3 = dangerous, building the fall-protection walls uses the same idea";

        if (GetBool(args, "draw", false))
        {
            foreach (var e in kept.Take(2000))
                DrawAddShape("fall-edges", "line", ("a", ToJson(e.A)), ("b", ToJson(e.B)), ("color", "red"), ("width", 3));
            result["drawn"] = Math.Min(kept.Count, 2000);
        }

        if (GetString(args, "out") is string outFile)
        {
            var dir = Path.GetDirectoryName(outFile);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(outFile, new JsonArray(kept.Select(e => (JsonNode)new JsonObject
            {
                ["a"] = ToJson(e.A), ["b"] = ToJson(e.B), ["drop"] = float.IsFinite(e.Drop) ? Round(e.Drop) : null, ["part"] = e.Part,
            }).ToArray()).ToJsonString());
            result["out"] = outFile;
        }
    }
}
