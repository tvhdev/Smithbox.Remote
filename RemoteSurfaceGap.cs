using StudioCore.Editors.MapEditor;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace StudioCore.Utilities.Remote;

/// <summary>
///     surface-gap: distance of a part's surfaces to the render meshes of its neighbours (gap, flush, sunk).
/// </summary>
public static partial class RemoteControl
{
    // Distance classes in metres (lower bound, name); anything below is "sunk", no hit is "nothing"
    private static readonly (float Lo, string Name)[] GapBins =
    {
        (0f, "0-1.2cm"), (0.012f, "1.2-2.5cm"), (0.025f, "2.5-5cm"), (0.05f, "5-10cm"), (0.10f, "10-100cm"),
    };

    /// <summary>
    ///     surface-gap name=&lt;part|regex&gt; [side=both|front|back|-y|+y|-x|+x|-z|+z|x,y,z] [step=0.25] [max=1.0] [min=-0.3]
    ///     [skip=&lt;regex&gt;] [types=MapPiece,Object] [limit=10] [maxSamples=30000] [timeout=120]: per part, points on the triangles (grid step), one ray per point
    ///     along the surface normal (front = triangle normal by winding, back = opposite, both = both) or in a fixed
    ///     direction (then only triangles whose normal by winding points in that direction); start at min (negative = behind the surface), range max.
    ///     Output per part and side: area, distribution of distances, hit parts with area, smallest distance.
    /// </summary>
    private static IEnumerator SurfaceGap(JsonObject args, JsonObject result)
    {
        var view = GetView();
        var pattern = new Regex(RequireString(args, "name"), RegexOptions.IgnoreCase);
        var side = (GetString(args, "side") ?? "both").ToLowerInvariant();
        var step = Math.Max(0.02f, GetFloat(args, "step", 0.25f));
        var max = GetFloat(args, "max", 1.0f);
        var min = GetFloat(args, "min", -0.3f);
        var skip = GetString(args, "skip") is string sk ? new Regex(sk, RegexOptions.IgnoreCase) : null;
        var limit = (int)GetFloat(args, "limit", 10);
        var maxSamples = Math.Max(1000f, GetFloat(args, "maxSamples", 30000));
        var types = ParseTypes(GetString(args, "types"), "MapPiece", "Object", "DummyObject");

        Vector3? fixedDir = side switch
        {
            "both" or "front" or "back" => null,
            "-y" => -Vector3.UnitY, "+y" => Vector3.UnitY, "-x" => -Vector3.UnitX, "+x" => Vector3.UnitX,
            "-z" => -Vector3.UnitZ, "+z" => Vector3.UnitZ,
            _ => GetVector(args, "side") ?? throw new RemoteException("side must be both, front, back, -y, +y, -x, +x, -z, +z or x,y,z"),
        };
        if (fixedDir is Vector3 fd)
            fixedDir = Vector3.Normalize(fd);

        var scene = new MeshScene(view, null, types);
        var targets = scene.Items.Where(i => pattern.IsMatch(i.Ent.Name)).Take(limit).ToList();
        if (targets.Count == 0)
            throw new RemoteException("No part matches 'name' among the loaded render meshes");

        var slice = new Slicer();
        var timeoutS = GetFloat(args, "timeout", 120);
        var teilweise = false;
        var parts = new JsonArray();
        var watch = Stopwatch.StartNew();

        foreach (var item in targets)
        {
            var tree = scene.TreeOf(item);
            if (tree == null)
            {
                parts.Add(new JsonObject { ["part"] = item.Ent.Name, ["error"] = "model not readable" });
                continue;
            }

            // Ray directions of this call: (name, direction per triangle)
            var sides = fixedDir != null ? new[] { side } : side == "both" ? new[] { "front", "back" } : new[] { side };
            var stats = sides.ToDictionary(s => s, _ => new GapStats());

            // Grid step such that a part gets at most maxSamples points per direction (huge triangles like terrain)
            var totalArea = 0f;
            for (var t = 0; t < tree.TriangleCount; t++)
            {
                var ta = Vector3.Transform(tree.Corners[t * 3], item.World);
                var tb = Vector3.Transform(tree.Corners[t * 3 + 1], item.World);
                var tc = Vector3.Transform(tree.Corners[t * 3 + 2], item.World);
                totalArea += Vector3.Cross(tb - ta, tc - ta).Length() / 2;
            }

            var stepItem = Math.Max(step, MathF.Sqrt(2 * totalArea / maxSamples));

            for (var t = 0; t < tree.TriangleCount && !teilweise; t++)
            {
                if (watch.Elapsed.TotalSeconds > timeoutS)
                {
                    teilweise = true;
                    break;
                }

                var a = Vector3.Transform(tree.Corners[t * 3], item.World);
                var b = Vector3.Transform(tree.Corners[t * 3 + 1], item.World);
                var c = Vector3.Transform(tree.Corners[t * 3 + 2], item.World);
                var cross = Vector3.Cross(b - a, c - a);
                var area2 = cross.Length();
                if (area2 < 1e-9f)
                    continue;
                var n = cross / area2;
                if (NormalPointsInward(tree, t, item.World))
                    n = -n;
                var area = area2 / 2;

                // Samples: grid over the triangle area, at least the centroid
                var m = Math.Min(400, Math.Max(1, (int)MathF.Ceiling(MathF.Sqrt(2 * area) / stepItem)));
                var points = new List<Vector3>();
                if (m == 1)
                {
                    points.Add((a + b + c) / 3);
                }
                else
                {
                    for (var i = 0; i < m; i++)
                    {
                        for (var j = 0; j < m - i; j++)
                        {
                            // Centres of the sub-triangles (upright and inverted)
                            var u = (i + 1f / 3f) / m;
                            var v = (j + 1f / 3f) / m;
                            points.Add(a + (b - a) * u + (c - a) * v);
                            if (i + j < m - 1)
                            {
                                u = (i + 2f / 3f) / m;
                                v = (j + 2f / 3f) / m;
                                points.Add(a + (b - a) * u + (c - a) * v);
                            }
                        }
                    }
                }

                var w = area / points.Count;

                foreach (var s in sides)
                {
                    Vector3 dir;
                    if (fixedDir is Vector3 f)
                    {
                        // only surfaces that point (by winding) in that direction: top sides are excluded for -y
                        if (Vector3.Dot(n, f) < 0.5f)
                            continue;
                        dir = f;
                    }
                    else
                    {
                        dir = s == "back" ? -n : n;
                    }

                    var st = stats[s];
                    foreach (var p in points)
                    {
                        var origin = p + dir * min;
                        var found = scene.RayCast(origin, dir, max - min + 1e-4f,
                            it => it == item || (skip != null && skip.IsMatch(it.Ent.Name)), false, out var hit);
                        st.Area += w;
                        st.Samples++;
                        if (!found)
                        {
                            st.Nothing += w;
                            continue;
                        }

                        var gap = hit.Distance + min;      // distance from the surface; negative = hit behind the surface (sunk)
                        if (gap < st.MinGap)
                            st.MinGap = gap;
                        var bin = gap < 0 ? "sunk" : GapBins.Last(g => gap >= g.Lo).Name;
                        st.Bins[bin] = st.Bins.GetValueOrDefault(bin) + w;
                        var hitName = hit.Item.Ent.Name;
                        st.Hit[hitName] = st.Hit.GetValueOrDefault(hitName) + w;
                        if (gap < 0)
                            st.SunkHit[hitName] = st.SunkHit.GetValueOrDefault(hitName) + w;
                    }

                    if (slice.Due)
                    {
                        slice.Before();
                        yield return null;
                        slice.After();
                    }
                }
            }

            var entry = new JsonObject { ["part"] = item.Ent.Name, ["model"] = item.Model, ["step"] = Math.Round(stepItem, 3) };
            foreach (var s in sides)
            {
                var st = stats[s];
                var o = new JsonObject
                {
                    ["area"] = Math.Round(st.Area, 2),
                    ["samples"] = st.Samples,
                    ["nothing"] = Math.Round(st.Nothing, 2),
                    ["sunk"] = Math.Round(st.Bins.GetValueOrDefault("sunk"), 2),
                    ["minGap"] = st.MinGap < float.MaxValue ? Round(st.MinGap) : null,
                };
                foreach (var g in GapBins)
                    o[g.Name] = Math.Round(st.Bins.GetValueOrDefault(g.Name), 2);
                o["hit"] = new JsonObject(st.Hit.OrderByDescending(h => h.Value).Take(8)
                    .Select(h => new KeyValuePair<string, JsonNode>(h.Key, Math.Round(h.Value, 2))));
                if (st.SunkHit.Count > 0)
                    o["sunkIn"] = new JsonObject(st.SunkHit.OrderByDescending(h => h.Value).Take(8)
                        .Select(h => new KeyValuePair<string, JsonNode>(h.Key, Math.Round(h.Value, 2))));
                entry[s] = o;
            }

            parts.Add(entry);
        }

        result["side"] = side;
        result["step"] = step;
        result["range"] = new JsonArray(min, max);
        result["parts"] = parts;
        result["ms"] = watch.ElapsedMilliseconds;
        if (teilweise)
            result["partial"] = $"timeout {timeoutS} s reached: only the triangles up to then (raise timeout= or maxSamples/step)";
        result["note"] = "Areas in m2; distances: 0-1.2cm = flush/coplanar, sunk = neighbour lies behind the surface (surface is embedded), " +
                         "nothing = no neighbour up to max; area 0 for a fixed direction = no surface points (by winding) that way; front/back refer to the winding of the triangles (two-sided meshes: look at both)";
    }

    /// <summary>
    ///     Time slices for long commands: compute for as long as one frame takes (at least 300 ms, at most 5 s), so that rendering
    ///     (several seconds per frame under llvmpipe) does not slow the command down
    /// </summary>
    private sealed class Slicer
    {
        private readonly Stopwatch Work = Stopwatch.StartNew();
        private readonly Stopwatch Frame = new();
        private double BudgetMs = 300;

        public bool Due => Work.ElapsedMilliseconds > BudgetMs;

        public void Before() => Frame.Restart();

        public void After()
        {
            BudgetMs = Math.Clamp(Frame.ElapsedMilliseconds * 1.5, 300, 5000);
            Work.Restart();
        }
    }

    /// <summary>
    ///     Does the winding normal of the triangle point inward? A short ray (0.5 m) along the normal from just above the surface then hits
    ///     the opposite side of the same model (thin slabs, walls). Open surfaces and concave outsides stay unchanged.
    /// </summary>
    private static bool NormalPointsInward(FirstPersonTriangleTree tree, int t, Matrix4x4 world)
    {
        var a = tree.Corners[t * 3];
        var b = tree.Corners[t * 3 + 1];
        var c = tree.Corners[t * 3 + 2];
        var n = Vector3.Cross(b - a, c - a);
        if (n.LengthSquared() < 1e-14f)
            return false;
        n = Vector3.Normalize(n);
        var scale = (new Vector3(world.M11, world.M12, world.M13).Length() + new Vector3(world.M21, world.M22, world.M23).Length() +
                     new Vector3(world.M31, world.M32, world.M33).Length()) / 3;
        if (scale < 1e-6f)
            scale = 1;
        var origin = (a + b + c) / 3 + n * (0.002f / scale);
        return tree.RayCast(origin, n, 0.5f / scale, out _, out _);
    }

    private sealed class GapStats
    {
        public double Area, Nothing;
        public int Samples;
        public float MinGap = float.MaxValue;
        public readonly Dictionary<string, double> Bins = new();
        public readonly Dictionary<string, double> Hit = new();
        public readonly Dictionary<string, double> SunkHit = new();
    }
}
