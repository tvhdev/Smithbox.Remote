using StudioCore.Application;
using StudioCore.Editors.MapEditor;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;

namespace StudioCore.Utilities.Remote;

/// <summary>
///     walkable: walkable area of the current collision within the box (Recast like the Smithbox navmesh generator), with islands and optionally reachability from a start point.
/// </summary>
public static partial class RemoteControl
{
    /// <summary>
    ///     walkable min=x,y,z max=x,y,z [radius=0.4] [height=1.8] [climb=0.45] [slope=50] [cell=0.2] [seed=x,y,z] [limit=20] [draw=true]:
    ///     Recast over the triangles of the collision within the box (plus 2 m margin): polygons of the walkable area, connected islands (area,
    ///     box), with seed= which island contains the start point and the area of that island. BB dimensions: capsule radius/height/step as defaults, UNVERIFIED against the game.
    /// </summary>
    private static IEnumerator Walkable(JsonObject args, JsonObject result)
    {
        var view = GetView();
        var (lo, hi) = Region3(args);
        var radius = GetFloat(args, "radius", 0.4f);
        var height = GetFloat(args, "height", 1.8f);
        var climb = GetFloat(args, "climb", 0.45f);
        var slope = GetFloat(args, "slope", 50f);
        var cell = GetFloat(args, "cell", 0.2f);
        var limit = (int)GetFloat(args, "limit", 20);
        var pad = new Vector3(2f);

        var collision = EnsureCollision(view, 300);
        while (collision.MoveNext())
            yield return null;
        var set = view.FirstPersonCollision.Current;

        var tris = new List<Vector3>();
        set.Overlap(lo - pad, hi + pad, (mesh, t, a, b, c) =>
        {
            tris.Add(a);
            tris.Add(b);
            tris.Add(c);
        });
        yield return null;

        if (tris.Count == 0)
            throw new RemoteException("No collision triangles in the box");

        var parameters = new NavGenParameters
        {
            CellSize = cell, CellHeight = cell / 2, MaxSlope = slope, AgentHeight = height, AgentRadius = radius, MaxClimb = climb,
            FaceSize = 0, SnapToCollision = true, Spill = 0, Links = false,
        };
        var watch = Stopwatch.StartNew();
        var gen = NavigationGenerator.GeneratePolygons(tris, parameters);
        if (!gen.Ok)
            throw new RemoteException($"walkable: {gen.Error} ({tris.Count / 3} triangles)");

        // Polygons within the box (centre point), areas from the top view
        var polys = gen.Polygons.Where(p =>
        {
            var c = p.Aggregate(Vector3.Zero, (s, v) => s + v) / p.Count;
            return c.X >= lo.X && c.X <= hi.X && c.Z >= lo.Z && c.Z <= hi.Z && c.Y >= lo.Y && c.Y <= hi.Y;
        }).ToList();

        float AreaXZ(List<Vector3> p)
        {
            double s = 0;
            for (var i = 0; i < p.Count; i++)
            {
                var a = p[i];
                var b = p[(i + 1) % p.Count];
                s += a.X * b.Z - b.X * a.Z;
            }

            return (float)Math.Abs(s / 2);
        }

        // Islands: polygons that share an edge
        var parent = Enumerable.Range(0, polys.Count).ToArray();
        int Find(int x)
        {
            while (parent[x] != x)
                x = parent[x] = parent[parent[x]];
            return x;
        }

        (long, long, long) Q(Vector3 v) => ((long)MathF.Round(v.X * 20), (long)MathF.Round(v.Y * 20), (long)MathF.Round(v.Z * 20));
        var edgeOwner = new Dictionary<((long, long, long), (long, long, long)), int>();
        for (var i = 0; i < polys.Count; i++)
        {
            var p = polys[i];
            for (var k = 0; k < p.Count; k++)
            {
                var a = Q(p[k]);
                var b = Q(p[(k + 1) % p.Count]);
                var key = a.CompareTo(b) < 0 ? (a, b) : (b, a);
                if (edgeOwner.TryGetValue(key, out var j))
                    parent[Find(i)] = Find(j);
                else
                    edgeOwner[key] = i;
            }
        }

        var islands = polys.Select((p, i) => (p, root: Find(i))).GroupBy(x => x.root).Select(g =>
        {
            var pts = g.SelectMany(x => x.p).ToList();
            return new
            {
                Root = g.Key, Polys = g.Count(), Area = g.Sum(x => AreaXZ(x.p)),
                Min = pts.Aggregate(new Vector3(float.MaxValue), Vector3.Min), Max = pts.Aggregate(new Vector3(float.MinValue), Vector3.Max),
                Members = g.Select(x => x.p).ToList(),
            };
        }).OrderByDescending(i => i.Area).ToList();

        result["inputTriangles"] = tris.Count / 3;
        result["polygons"] = polys.Count;
        result["area"] = Math.Round(islands.Sum(i => i.Area), 1);
        result["islandCount"] = islands.Count;
        result["islands"] = new JsonArray(islands.Take(limit).Select(i => (JsonNode)new JsonObject
        {
            ["area"] = Math.Round(i.Area, 1), ["polygons"] = i.Polys, ["min"] = ToJson(i.Min), ["max"] = ToJson(i.Max),
        }).ToArray());
        result["params"] = new JsonObject { ["radius"] = radius, ["height"] = height, ["climb"] = climb, ["slope"] = slope, ["cell"] = cell };
        result["ms"] = watch.ElapsedMilliseconds;

        if (GetVector(args, "seed") is Vector3 seed)
        {
            // Island whose polygon is closest to the start point (top view), up to 1 m
            var best = (Island: -1, Dist: float.MaxValue);
            for (var n = 0; n < islands.Count; n++)
                foreach (var p in islands[n].Members)
                {
                    var c = p.Aggregate(Vector3.Zero, (s, v) => s + v) / p.Count;
                    var d = MathF.Sqrt((c.X - seed.X) * (c.X - seed.X) + (c.Z - seed.Z) * (c.Z - seed.Z)) + MathF.Abs(c.Y - seed.Y) * 2;
                    if (d < best.Dist)
                        best = (n, d);
                }

            result["seed"] = best.Island >= 0 && best.Dist < 4
                ? new JsonObject { ["island"] = best.Island, ["area"] = Math.Round(islands[best.Island].Area, 1), ["share"] = Math.Round(islands[best.Island].Area / Math.Max(1, islands.Sum(i => i.Area)), 3) }
                : new JsonObject { ["island"] = null, ["note"] = "no walkable polygon within about 4 m of the seed" };
        }

        if (GetBool(args, "draw", false))
        {
            var n = 0;
            foreach (var p in polys.Take(1500))
                for (var k = 0; k < p.Count; k++, n++)
                    DrawAddShape("walkable", "line", ("a", ToJson(p[k] + new Vector3(0, 0.05f, 0))), ("b", ToJson(p[(k + 1) % p.Count] + new Vector3(0, 0.05f, 0))), ("color", "green"), ("width", 1));
            result["drawn"] = n;
        }
    }
}
