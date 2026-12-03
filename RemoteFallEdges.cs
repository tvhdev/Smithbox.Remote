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
    ///     [seed=x,y,z;...] only edges on ground the capsule reaches from the seeds; [along=&lt;file|json&gt; dist=5] only edges near paths;
    ///     [wall=true wallDist=0.5 wallHeights=0.3,0.9,1.5 gap=0.5] drops edges with a wall or railing behind them and gaps the capsule does not fall into.
    /// </summary>
    private static IEnumerator FallEdges(JsonObject args, JsonObject result)
    {
        var view = GetView();

        // along=: only edges near paths (polylines from capsule-path-batch paths=true, capsule-path or [[x,y,z],..] lists)
        var paths = AlongPaths(args);
        var alongDist = GetFloat(args, "dist", 5);
        var (lo, hi) = paths != null && GetVector(args, "min") == null
            ? (paths.SelectMany(p => p.Points).Aggregate(new Vector3(float.MaxValue), Vector3.Min) - new Vector3(alongDist),
               paths.SelectMany(p => p.Points).Aggregate(new Vector3(float.MinValue), Vector3.Max) + new Vector3(alongDist))
            : Region3(args);
        var pathIndex = paths != null ? new PathIndex(paths, alongDist) : null;
        var wall = GetBool(args, "wall", false);
        var wallDist = GetFloat(args, "wallDist", 0.5f);
        var gap = GetFloat(args, "gap", 0.5f);
        var wallHeights = (GetString(args, "wallHeights") ?? "0.3,0.9,1.5").Split(',').Select(v => float.Parse(v, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        int farEdges = 0, wallEdges = 0, gapEdges = 0;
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

        var kept = new List<(Vector3 A, Vector3 B, float Drop, string Part, int Mesh, int VA, int VB, string Path)>();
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
                string nearPath = null;
                if (pathIndex != null && (nearPath = pathIndex.Nearest(mid)) == null)
                {
                    farEdges++;
                    continue;
                }

                edgesTotal++;
                var perp = Vector2.Normalize(new Vector2(flat.Y, -flat.X));
                var toThird = new Vector2(pos[e.C].X - a.X, pos[e.C].Z - a.Z);
                if (Vector2.Dot(perp, toThird) > 0)
                    perp = -perp;      // outward, away from the triangle
                var origin = new Vector3(mid.X + perp.X * probe, mid.Y + rise, mid.Z + perp.Y * probe);
                var drop = set.RayCast(origin, -Vector3.UnitY, 5000, out var hit) ? mid.Y - hit.Point.Y : float.PositiveInfinity;
                if (drop < minDrop)
                    continue;
                if (wall)
                {
                    // Wall or railing in the body band behind the edge: no fall
                    var out3 = new Vector3(perp.X, 0, perp.Y);
                    if (wallHeights.Any(h => set.RayCast(new Vector3(mid.X, mid.Y + h, mid.Z) - out3 * 0.05f, out3, wallDist + 0.05f, out _)))
                    {
                        wallEdges++;
                        continue;
                    }

                    // Gap: gap m further there is floor again at edge height (+-0.6 m), the capsule does not fall in
                    var o2 = new Vector3(mid.X + perp.X * gap, mid.Y + rise, mid.Z + perp.Y * gap);
                    if (set.RayCast(o2, -Vector3.UnitY, rise + 0.6f, out _))
                    {
                        gapEdges++;
                        continue;
                    }
                }

                kept.Add((a, b, drop, mesh.PartName, meshNo, k.Item1, k.Item2, nearPath));
            }

            if (slice.Due)
            {
                slice.Before();
                yield return null;
                slice.After();
            }
        }

        // seed=: only edges on ground the capsule can reach from the seeds (flood as in reach, with maxDrop), not on unreachable parts
        var seedList = GetPoints(args, "seed");
        if (seedList != null)
        {
            var capRadius = GetFloat(args, "radius", 0.4f);
            var capHeight = GetFloat(args, "height", 1.8f);
            var res = GetFloat(args, "step", 0.25f);
            var pad2 = GetFloat(args, "pad", 25);
            var flo = Vector3.Min(lo, new Vector3(seedList.Min(p => p.X), seedList.Min(p => p.Y) - 15, seedList.Min(p => p.Z))) - new Vector3(pad2, 0, pad2);
            var fhi = Vector3.Max(hi, new Vector3(seedList.Max(p => p.X), seedList.Max(p => p.Y) + 10 + capHeight, seedList.Max(p => p.Z))) + new Vector3(pad2, 0, pad2);
            var fieldCells = (long)(MathF.Ceiling((fhi.X - flo.X) / res) + 1) * (long)(MathF.Ceiling((fhi.Z - flo.Z) / res) + 1);
            if (fieldCells > (long)GetFloat(args, "maxCells", 2_500_000))
                throw new RemoteException($"Flood field {fieldCells} cells: give a smaller min/max or pad, or raise maxCells");

            var grid = new CapsuleGrid(set, flo, fhi, res, capRadius, capHeight, GetFloat(args, "stepHeight", 0.6f), GetFloat(args, "slope", 50),
                GetFloat(args, "maxDrop", 4), GetFloat(args, "dropCost", 1));
            var starts = new List<(int, int, float)>();
            foreach (var sd in seedList)
                if (grid.FindStart(sd, out var sx, out var sz, out var sy))
                    starts.Add((sx, sz, sy));
            if (starts.Count == 0)
                throw new RemoteException("No seed has walkable ground where the capsule fits");

            var search = new CapsuleSearch();
            var flood = grid.Search(starts, null, _ => 0f, (int)GetFloat(args, "maxNodes", 2_500_000), search);
            while (flood.MoveNext())
                yield return null;

            var byCell = new Dictionary<(int, int), List<float>>();
            foreach (var nd in search.Nodes)
            {
                if (!byCell.TryGetValue((nd.Ix, nd.Iz), out var ys))
                    byCell[(nd.Ix, nd.Iz)] = ys = new List<float>(2);
                ys.Add(nd.Y);
            }

            bool Reached(Vector3 m)
            {
                var cx = (int)MathF.Round((m.X - flo.X) / res);
                var cz = (int)MathF.Round((m.Z - flo.Z) / res);
                var r = (int)MathF.Ceiling(0.6f / res);
                for (var dx = -r; dx <= r; dx++)
                for (var dz = -r; dz <= r; dz++)
                    if (byCell.TryGetValue((cx + dx, cz + dz), out var ys) && ys.Any(y => MathF.Abs(y - m.Y) <= 0.6f))
                        return true;
                return false;
            }

            var before = kept.Count;
            kept.RemoveAll(e => !Reached((e.A + e.B) / 2));
            result["seedFlood"] = new JsonObject
            {
                ["states"] = search.Nodes.Count, ["truncated"] = search.Truncated, ["edgesWithoutReach"] = before - kept.Count,
                ["field"] = new JsonObject { ["min"] = ToJson(flo), ["max"] = ToJson(fhi) },
            };

            grid = null;
            search = null;
            byCell = null;
            TrimMemory();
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
                Paths = es.Select(e => e.Path).Where(x => x != null).Distinct().Take(5).ToList(),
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
            ["paths"] = paths != null ? new JsonArray(r.Paths.Select(x => (JsonNode)x).ToArray()) : null,
        }).ToArray());
        if (paths != null)
            result["along"] = new JsonObject { ["paths"] = paths.Count, ["dist"] = alongDist, ["edgesFar"] = farEdges, ["box"] = new JsonObject { ["min"] = ToJson(lo), ["max"] = ToJson(hi) } };
        if (wall)
            result["wall"] = new JsonObject { ["wallEdges"] = wallEdges, ["gapEdges"] = gapEdges, ["wallDist"] = wallDist, ["gap"] = gap, ["heights"] = new JsonArray(wallHeights.Select(h => (JsonNode)h).ToArray()) };
        result["note"] = "Edge run = connected fall edges of one collision file; dropMax/voidEdges: edges with no ground below (abyss) have no numeric value. " +
                         (seedList == null ? "Without seed= no reachability (also edges on unreachable surfaces); " : "") + "minDrop 3 = dangerous, building the fall-protection walls uses the same idea";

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
                ["a"] = ToJson(e.A), ["b"] = ToJson(e.B), ["drop"] = float.IsFinite(e.Drop) ? Round(e.Drop) : null, ["part"] = e.Part, ["path"] = e.Path,
            }).ToArray()).ToJsonString());
            result["out"] = outFile;
        }
    }

    /// <summary>along=: file or JSON; every list of at least two [x,y,z] is a polyline, named by the nearest "name" field above it</summary>
    private static List<(string Name, List<Vector3> Points)> AlongPaths(JsonObject args)
    {
        var node = args["along"];
        if (node == null)
            return null;
        if (node is JsonValue v && v.TryGetValue<string>(out var text))
        {
            var t = text.TrimStart();
            node = JsonNode.Parse(t.StartsWith('[') || t.StartsWith('{') ? t : File.ReadAllText(text));
        }

        var list = new List<(string, List<Vector3>)>();
        void Walk(JsonNode n, string name)
        {
            if (n is JsonObject o)
            {
                var nm = o["name"] is JsonValue nv && nv.TryGetValue<string>(out var sn) ? sn : name;
                foreach (var kv in o)
                    Walk(kv.Value, nm);
            }
            else if (n is JsonArray arr)
            {
                if (arr.Count >= 2 && arr.All(e => e is JsonArray q && q.Count == 3 && q.All(x => x is JsonValue xv && xv.TryGetValue<double>(out _))))
                    list.Add((name ?? $"#{list.Count}", arr.Select(e => new Vector3((float)(double)e[0], (float)(double)e[1], (float)(double)e[2])).ToList()));
                else
                    foreach (var e in arr)
                        Walk(e, name);
            }
        }

        Walk(node, null);
        if (list.Count == 0)
            throw new RemoteException("along: no polyline found (need lists of at least two [x,y,z], e.g. capsule-path-batch out= with paths=true)");
        return list;
    }

    /// <summary>Path segments in a horizontal cell grid, for "is a point at most dist from a path"</summary>
    private sealed class PathIndex
    {
        private readonly float Cell, Dist;
        private readonly Dictionary<(int, int), List<(Vector3 A, Vector3 B, string Name)>> Cells = new();

        public PathIndex(List<(string Name, List<Vector3> Points)> paths, float dist)
        {
            Dist = dist;
            Cell = Math.Max(dist, 1f);
            foreach (var (name, pts) in paths)
            for (var i = 0; i + 1 < pts.Count; i++)
            {
                var (a, b) = (pts[i], pts[i + 1]);
                var x0 = (int)MathF.Floor((MathF.Min(a.X, b.X) - dist) / Cell);
                var x1 = (int)MathF.Floor((MathF.Max(a.X, b.X) + dist) / Cell);
                var z0 = (int)MathF.Floor((MathF.Min(a.Z, b.Z) - dist) / Cell);
                var z1 = (int)MathF.Floor((MathF.Max(a.Z, b.Z) + dist) / Cell);
                for (var x = x0; x <= x1; x++)
                for (var z = z0; z <= z1; z++)
                {
                    if (!Cells.TryGetValue((x, z), out var l))
                        Cells[(x, z)] = l = new List<(Vector3, Vector3, string)>();
                    l.Add((a, b, name));
                }
            }
        }

        /// <summary>Name of the nearest path within dist (3D distance to the segment), else null</summary>
        public string Nearest(Vector3 p)
        {
            if (!Cells.TryGetValue(((int)MathF.Floor(p.X / Cell), (int)MathF.Floor(p.Z / Cell)), out var l))
                return null;
            string best = null;
            var bd = Dist;
            foreach (var (a, b, name) in l)
            {
                var ab = b - a;
                var len2 = ab.LengthSquared();
                var t = len2 > 1e-12f ? Math.Clamp(Vector3.Dot(p - a, ab) / len2, 0, 1) : 0;
                var d = Vector3.Distance(p, a + ab * t);
                if (d <= bd)
                    (bd, best) = (d, name);
            }

            return best;
        }
    }
}
