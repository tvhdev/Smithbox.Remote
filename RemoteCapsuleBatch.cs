using StudioCore.Editors.MapEditor;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace StudioCore.Utilities.Remote;

/// <summary>
///     capsule-path-batch and reach: many ways in one call (one full flood per distinct start, all goals from it) and the set reachable from start points.
/// </summary>
public static partial class RemoteControl
{
    private static JsonNode ReadJsonFile(string fileName)
    {
        if (!File.Exists(fileName))
            throw new RemoteException($"file not found: {fileName}");
        try
        {
            return JsonNode.Parse(File.ReadAllText(fileName));
        }
        catch (System.Text.Json.JsonException e)
        {
            throw new RemoteException($"{fileName}: {e.Message}");
        }
    }

    /// <summary>
    ///     capsule-path-batch file=&lt;ways.json&gt; [maxDrop=4 stepHeight=0.6 slope=50 radius=0.4[,0.6] height= tolerance= yTolerance=1.5] [reverse=true] [pad=25] [filter=&lt;regex&gt;]
    ///     [single=true] [paths=true] [narrow=true|&lt;m&gt;] [simulate=true] [expected=&lt;old.json&gt;] [maxCells=2500000] [maxNodes=2500000] [out=&lt;json&gt;] [limit=40]:
    ///     per way (from, to, name, part) found/length/drops, else the closest point reached and why it is blocked.
    ///     Default: one full flood per distinct start over the field (way points plus pad), all goals with this start from it (shortest way by A*).
    ///     single=true: one A* search per way like capsule-path (field start+goal +- pad), faster with many distinct starts.
    /// </summary>
    private static IEnumerator CapsulePathBatch(JsonObject args, JsonObject result)
    {
        var view = GetView();
        var doc = ReadJsonFile(RequireString(args, "file"));
        var list = doc as JsonArray ?? doc?["ways"] as JsonArray ?? throw new RemoteException("file must be a list or {\"ways\": [...]} with from/to/name per way");
        var player = doc?["player"] as JsonObject;

        var radii = GetString(args, "radius") is string rs
            ? rs.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => float.TryParse(x, NumberStyles.Float, CultureInfo.InvariantCulture, out var r) ? r : throw new RemoteException("radius must be a number or a list like 0.4,0.6")).ToList()
            : new List<float> { player?["radius"] != null ? (float)player["radius"] : 0.4f };
        var height = GetFloat(args, "height", player?["height"] != null ? (float)player["height"] : 1.8f);
        var tol = GetFloat(args, "tolerance", player?["tolerance"] != null ? (float)player["tolerance"] : 0.75f);
        var yTol = GetFloat(args, "yTolerance", 1.5f);
        var stepH = GetFloat(args, "stepHeight", 0.6f);
        var slope = GetFloat(args, "slope", 50);
        var drop = GetFloat(args, "maxDrop", 4);
        var dropCost = GetFloat(args, "dropCost", 1);
        var cover = GetBool(args, "cover", false);
        var strict = GetBool(args, "strict", false);
        var single = GetBool(args, "single", false);
        var res = GetFloat(args, "step", 0.25f);
        var pad = GetFloat(args, "pad", 25);
        var maxCells = (long)GetFloat(args, "maxCells", 2_500_000);
        var maxNodes = (int)GetFloat(args, "maxNodes", 2_500_000);
        var reverse = GetBool(args, "reverse", false);
        var filter = GetString(args, "filter") is string f ? Rx(f) : null;
        var limit = (int)GetFloat(args, "limit", 40);
        var paths = GetBool(args, "paths", false);
        var simulate = GetBool(args, "simulate", false);
        // narrow=true (0.15 m like capsule-path) or narrow=<m>: narrow[] and minClearance per found way
        float? narrow = GetString(args, "narrow") switch
        {
            null or "false" or "0" => null,
            "true" => 0.15f,
            _ => GetFloat(args, "narrow", 0.15f),
        };

        var tasks = new List<(string Name, string Part, Vector3 From, Vector3 To)>();
        foreach (var w in list.OfType<JsonObject>())
        {
            var name = (string)w["name"] ?? "?";
            if (filter != null && !filter.IsMatch(name))
                continue;
            var part = (string)w["part"];
            var from = Vec3(w["from"]);
            var to = Vec3(w["to"]);
            tasks.Add((name, part, from, to));
            if (reverse)
                tasks.Add((name + " [back]", part, to, from));
        }

        if (tasks.Count == 0)
            throw new RemoteException("No ways in the file (or the filter matches none)");

        var collision = EnsureCollision(view, 300);
        while (collision.MoveNext())
            yield return null;

        var watch = Stopwatch.StartNew();
        var ordered = new List<JsonObject>();
        var skipped = 0;

        JsonObject Row((string Name, string Part, Vector3 From, Vector3 To) t, float radius) =>
            new() { ["name"] = radii.Count > 1 ? $"{t.Name} r{radius.ToString(CultureInfo.InvariantCulture)}" : t.Name, ["part"] = t.Part };

        Vector3 CellOf(CapsuleGrid grid, CapsuleSearch search, int id) => grid.Pos(search.Nodes[id].Ix, search.Nodes[id].Iz, search.Nodes[id].Y);

        // A found way: length, drops and on request path, narrow places, simulation
        IEnumerator Found(JsonObject row, CapsuleGrid grid, List<Vector3> feet)
        {
            var length = 0f;
            for (var k = 1; k < feet.Count; k++)
                length += Vector3.Distance(feet[k - 1], feet[k]);
            row["found"] = true;
            row["length"] = Round(length);
            row["drops"] = new JsonArray(grid.DropsOf(feet).Select(d => (JsonNode)new JsonObject
            {
                ["x"] = Round(d.At.X), ["y"] = Round(d.At.Y), ["z"] = Round(d.At.Z), ["landing"] = ToJson(d.Land), ["fall"] = Round(d.Fall),
            }).ToArray());
            if (narrow is float nw)
            {
                var (nl, minClear) = grid.NarrowOf(feet, nw);
                row["minClearance"] = Round(minClear);
                row["narrow"] = nl;
            }

            if (paths)
                row["path"] = CapsuleGrid.SamplePath(feet);
            if (simulate)
            {
                var sim = new JsonObject();
                var run = grid.Simulate(feet, sim);
                while (run.MoveNext())
                    yield return null;
                row["simulate"] = sim;
            }
        }

        // Start cell, or the error for the row(s) of this start
        string StartError(CapsuleGrid grid, Vector3 start, Vector3 lo, out int sx, out int sz, out float sy)
        {
            if (!grid.FindStart(start, out sx, out sz, out sy))
            {
                var cx = Math.Clamp((int)MathF.Round((start.X - lo.X) / res), 0, grid.Nx - 1);
                var cz = Math.Clamp((int)MathF.Round((start.Z - lo.Z) / res), 0, grid.Nz - 1);
                return grid.FloorsAt(cx, cz).Any(y => y <= start.Y + 0.5f) ? "the capsule does not fit at the start" : "no floor at the start";
            }

            if (strict && (sx != (int)MathF.Round((start.X - lo.X) / res) || sz != (int)MathF.Round((start.Z - lo.Z) / res) || MathF.Abs(sy - start.Y) > stepH))
                return "the start is not on valid floor (strict)";
            return null;
        }

        void Shift(JsonObject row, CapsuleGrid grid, Vector3 start, int sx, int sz, float sy)
        {
            var p = grid.Pos(sx, sz, sy);
            var shift = MathF.Sqrt((p.X - start.X) * (p.X - start.X) + (p.Z - start.Z) * (p.Z - start.Z));
            if (shift > 0.3f)
                row["startShift"] = Round(shift);   // the start had to be moved to the nearest cell where the capsule fits
        }

        foreach (var radius in radii)
        {
            var rows = new Dictionary<int, JsonObject>();

            if (single)
            {
                for (var i = 0; i < tasks.Count; i++)
                {
                    var t = tasks[i];
                    var row = Row(t, radius);
                    rows[i] = row;
                    var lo = Vector3.Min(t.From, t.To) - new Vector3(pad, 15, pad);
                    var hi = Vector3.Max(t.From, t.To) + new Vector3(pad, 10 + height, pad);
                    var cells = (long)(MathF.Ceiling((hi.X - lo.X) / res) + 1) * (long)(MathF.Ceiling((hi.Z - lo.Z) / res) + 1);
                    if (cells > maxCells)
                    {
                        row["found"] = false;
                        row["error"] = $"field too big ({cells} cells, maxCells={maxCells}): shorten the way or raise maxCells";
                        skipped++;
                        continue;
                    }

                    var grid = new CapsuleGrid(view.FirstPersonCollision.Current, lo, hi, res, radius, height, stepH, slope, drop, dropCost, cover);
                    if (StartError(grid, t.From, lo, out var sx, out var sz, out var sy) is string err)
                    {
                        row["found"] = false;
                        row["error"] = err;
                        continue;
                    }

                    var to = t.To;
                    float HDist(Vector3 p) => MathF.Sqrt((p.X - to.X) * (p.X - to.X) + (p.Z - to.Z) * (p.Z - to.Z));
                    var search = new CapsuleSearch();
                    var run = grid.Search(new[] { (sx, sz, sy) }, p => HDist(p) <= tol && MathF.Abs(p.Y - to.Y) < yTol, p => MathF.Max(0, HDist(p) - tol), maxNodes, search);
                    while (run.MoveNext())
                        yield return null;

                    if (search.Goal >= 0)
                    {
                        var found = Found(row, grid, grid.PathTo(search, search.Goal));
                        while (found.MoveNext())
                            yield return null;
                    }
                    else
                    {
                        var q = CellOf(grid, search, search.Best);
                        row["found"] = false;
                        row["closest"] = ToJson(q);
                        row["closestDistance"] = Round(Vector3.Distance(q, to));
                        row["blocked"] = grid.Blocked(q, to, search.Truncated ? "maxNodes reached" : "goal not reachable");
                    }

                    row["explored"] = search.Expanded;
                    Shift(row, grid, t.From, sx, sz, sy);
                    if (i % 20 == 19)
                        TrimMemory();
                    yield return null;
                }
            }
            else
            {
                var groups = tasks.Select((t, i) => (t, i)).GroupBy(x => $"{x.t.From.X:F2},{x.t.From.Y:F2},{x.t.From.Z:F2}").ToList();
                foreach (var g in groups)
                {
                    var start = g.First().t.From;
                    var pts = g.Select(x => x.t.To).Append(start).ToList();
                    var lo = new Vector3(pts.Min(p => p.X) - pad, pts.Min(p => p.Y) - 15, pts.Min(p => p.Z) - pad);
                    var hi = new Vector3(pts.Max(p => p.X) + pad, pts.Max(p => p.Y) + 10 + height, pts.Max(p => p.Z) + pad);
                    var cells = (long)(MathF.Ceiling((hi.X - lo.X) / res) + 1) * (long)(MathF.Ceiling((hi.Z - lo.Z) / res) + 1);

                    if (cells > maxCells)
                    {
                        foreach (var (t, i) in g)
                        {
                            var row = Row(t, radius);
                            row["found"] = false;
                            row["error"] = $"field too big ({cells} cells, maxCells={maxCells}): shorten the way or raise maxCells";
                            rows[i] = row;
                            skipped++;
                        }

                        continue;
                    }

                    var grid = new CapsuleGrid(view.FirstPersonCollision.Current, lo, hi, res, radius, height, stepH, slope, drop, dropCost, cover);
                    if (StartError(grid, start, lo, out var sx, out var sz, out var sy) is string err)
                    {
                        foreach (var (t, i) in g)
                        {
                            var row = Row(t, radius);
                            row["found"] = false;
                            row["error"] = err;
                            rows[i] = row;
                        }

                        continue;
                    }

                    var search = new CapsuleSearch();
                    var run = grid.Search(new[] { (sx, sz, sy) }, null, _ => 0f, maxNodes, search);
                    while (run.MoveNext())
                        yield return null;

                    // Nodes by cell, for the target tolerance
                    var byCell = new Dictionary<(int, int), List<int>>();
                    for (var id = 0; id < search.Nodes.Count; id++)
                    {
                        var nd = search.Nodes[id];
                        if (!byCell.TryGetValue((nd.Ix, nd.Iz), out var l))
                            byCell[(nd.Ix, nd.Iz)] = l = new List<int>(2);
                        l.Add(id);
                    }

                    foreach (var (t, i) in g)
                    {
                        var row = Row(t, radius);
                        var tcx = (int)MathF.Round((t.To.X - lo.X) / res);
                        var tcz = (int)MathF.Round((t.To.Z - lo.Z) / res);
                        var n = (int)MathF.Ceiling(tol / res);
                        var best = -1;
                        for (var dx = -n; dx <= n; dx++)
                        for (var dz = -n; dz <= n; dz++)
                        {
                            if (!byCell.TryGetValue((tcx + dx, tcz + dz), out var ids))
                                continue;
                            foreach (var id in ids)
                            {
                                var p = CellOf(grid, search, id);
                                var h = MathF.Sqrt((p.X - t.To.X) * (p.X - t.To.X) + (p.Z - t.To.Z) * (p.Z - t.To.Z));
                                if (h <= tol && MathF.Abs(p.Y - t.To.Y) < yTol && (best < 0 || search.Nodes[id].G < search.Nodes[best].G))
                                    best = id;
                            }
                        }

                        if (best >= 0)
                        {
                            var found = Found(row, grid, grid.PathTo(search, best));
                            while (found.MoveNext())
                                yield return null;
                        }
                        else
                        {
                            var near = 0;
                            var nearD = float.MaxValue;
                            for (var id = 0; id < search.Nodes.Count; id++)
                            {
                                var d = Vector3.Distance(CellOf(grid, search, id), t.To);
                                if (d < nearD)
                                {
                                    nearD = d;
                                    near = id;
                                }
                            }

                            var q = CellOf(grid, search, near);
                            row["found"] = false;
                            row["closest"] = ToJson(q);
                            row["closestDistance"] = Round(nearD);
                            row["blocked"] = grid.Blocked(q, t.To, search.Truncated ? "maxNodes reached" : "goal not reachable");
                        }

                        row["explored"] = search.Expanded;
                        Shift(row, grid, start, sx, sz, sy);
                        rows[i] = row;
                    }

                    grid = null;
                    search = null;
                    byCell = null;
                    TrimMemory();
                    yield return null;
                }
            }

            ordered.AddRange(tasks.Select((_, i) => rows[i]));
        }

        TrimMemory();
        var foundCount = ordered.Count(r => (bool)r["found"]);
        result["count"] = ordered.Count;
        result["found"] = foundCount;
        result["notFound"] = ordered.Count - foundCount;
        result["skipped"] = skipped;
        result["ms"] = watch.ElapsedMilliseconds;
        result["memory"] = MemoryInfo();
        result["params"] = new JsonObject
        {
            ["maxDrop"] = drop, ["stepHeight"] = stepH, ["slope"] = slope, ["radius"] = new JsonArray(radii.Select(r => (JsonNode)r).ToArray()), ["height"] = height,
            ["tolerance"] = tol, ["yTolerance"] = yTol, ["pad"] = pad, ["reverse"] = reverse, ["step"] = res, ["cover"] = cover, ["strict"] = strict, ["single"] = single,
            ["narrow"] = narrow, ["paths"] = paths, ["simulate"] = simulate,
        };
        result["notFoundNames"] = new JsonArray(ordered.Where(r => !(bool)r["found"]).Take(200).Select(r => (JsonNode)(string)r["name"]).ToArray());
        if (simulate)
            result["simulateNotArrived"] = new JsonArray(ordered.Where(r => r["simulate"] is JsonObject s && (string)s["status"] != "arrived")
                .Take(200).Select(r => (JsonNode)$"{r["name"]}: {r["simulate"]["status"]}").ToArray());

        if (GetString(args, "expected") is string expectedFile)
            result["diff"] = CompareWays(ordered, ReadJsonFile(expectedFile), GetFloat(args, "lengthTolerance", 1), expectedFile);

        if (GetString(args, "out") is string outFile)
        {
            var dir = Path.GetDirectoryName(outFile);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(outFile, new JsonArray(ordered.Select(r => (JsonNode)r.DeepClone()).ToArray()).ToJsonString());
            result["out"] = outFile;
        }

        result["ways"] = new JsonArray(ordered.Take(limit).Select(r => (JsonNode)r.DeepClone()).ToArray());
        if (ordered.Count > limit)
            result["waysNote"] = $"only the first {limit} of {ordered.Count} ways inline; all in out=<file>";
    }

    /// <summary>
    ///     Regression against an earlier out= file (list of rows, or a result with ways[]): per name found, length (more than lengthTolerance), drop count,
    ///     narrow count, minClearance (more than 0.1 m) and simulate.status where both sides have them; names only on one side
    /// </summary>
    private static JsonObject CompareWays(List<JsonObject> now, JsonNode expectedDoc, float lengthTol, string file)
    {
        var old = (expectedDoc as JsonArray ?? expectedDoc?["ways"] as JsonArray ?? throw new RemoteException($"{file}: expected a list of ways (an earlier out= file)"))
            .OfType<JsonObject>().GroupBy(r => (string)r["name"] ?? "?").ToDictionary(g => g.Key, g => g.First());
        var changed = new JsonArray();
        var seen = new HashSet<string>();

        void Add(string name, string field, JsonNode was, JsonNode isNow) =>
            changed.Add(new JsonObject { ["name"] = name, ["field"] = field, ["was"] = was?.DeepClone(), ["now"] = isNow?.DeepClone() });

        foreach (var r in now)
        {
            var name = (string)r["name"] ?? "?";
            seen.Add(name);
            if (!old.TryGetValue(name, out var o))
                continue;
            if ((bool?)o["found"] != (bool?)r["found"])
            {
                Add(name, "found", o["found"], r["found"]);
                continue;
            }

            if (o["length"] != null && r["length"] != null && Math.Abs((double)o["length"] - (double)r["length"]) > lengthTol)
                Add(name, "length", o["length"], r["length"]);
            if ((o["drops"] as JsonArray)?.Count is int od && (r["drops"] as JsonArray)?.Count is int nd && od != nd)
                Add(name, "drops", od, nd);
            if ((o["narrow"] as JsonArray)?.Count is int on && (r["narrow"] as JsonArray)?.Count is int nn && on != nn)
                Add(name, "narrow", on, nn);
            if (o["minClearance"] != null && r["minClearance"] != null && Math.Abs((double)o["minClearance"] - (double)r["minClearance"]) > 0.1)
                Add(name, "minClearance", o["minClearance"], r["minClearance"]);
            if (o["simulate"]?["status"] is JsonNode os && r["simulate"]?["status"] is JsonNode ns && (string)os != (string)ns)
                Add(name, "simulate", os, ns);
        }

        return new JsonObject
        {
            ["file"] = file,
            ["changed"] = changed.Count,
            ["changes"] = changed,
            ["onlyBefore"] = new JsonArray(old.Keys.Where(k => !seen.Contains(k)).Select(k => (JsonNode)k).ToArray()),
            ["onlyNow"] = new JsonArray(seen.Where(k => !old.ContainsKey(k)).Select(k => (JsonNode)k).ToArray()),
        };
    }

    /// <summary>
    ///     Returns the memory after a large grid: full collection with Large Object Heap compaction (otherwise grids and node lists keep up to 40 GB in the process).
    /// </summary>
    internal static void TrimMemory()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Aggressive, true, true);
        GC.WaitForPendingFinalizers();
    }

    internal static JsonObject MemoryInfo() => new()
    {
        ["managedMB"] = GC.GetTotalMemory(false) / 1048576,
        ["privateMB"] = Process.GetCurrentProcess().PrivateMemorySize64 / 1048576,
        ["workingSetMB"] = Process.GetCurrentProcess().WorkingSet64 / 1048576,
    };

    /// <summary>
    ///     reach seed=x,y,z[;x,y,z] [maxDrop=4 stepHeight=0.6 slope=50 radius=0.4 height=1.8] [pad=25 | min= max=] [maxNodes=2500000] [out=&lt;json&gt;]: everything the capsule
    ///     reaches from the seed points (full flood, state = cell + height): count, area, box; with out= all reached foot points.
    /// </summary>
    private static IEnumerator Reach(JsonObject args, JsonObject result)
    {
        var view = GetView();
        var seeds = GetPoints(args, "seed") ?? throw new RemoteException("Give seed=x,y,z (several separated by ;)");
        var radius = GetFloat(args, "radius", 0.4f);
        var height = GetFloat(args, "height", 1.8f);
        var stepH = GetFloat(args, "stepHeight", 0.6f);
        var slope = GetFloat(args, "slope", 50);
        var drop = GetFloat(args, "maxDrop", 4);
        var dropCost = GetFloat(args, "dropCost", 1);
        var res = GetFloat(args, "step", 0.25f);
        var pad = GetFloat(args, "pad", 25);
        var maxNodes = (int)GetFloat(args, "maxNodes", 2_500_000);

        var lo = GetVector(args, "min") ?? new Vector3(seeds.Min(p => p.X) - pad, seeds.Min(p => p.Y) - 15, seeds.Min(p => p.Z) - pad);
        var hi = GetVector(args, "max") ?? new Vector3(seeds.Max(p => p.X) + pad, seeds.Max(p => p.Y) + 10 + height, seeds.Max(p => p.Z) + pad);
        (lo, hi) = (Vector3.Min(lo, hi), Vector3.Max(lo, hi));
        var cells = (long)(MathF.Ceiling((hi.X - lo.X) / res) + 1) * (long)(MathF.Ceiling((hi.Z - lo.Z) / res) + 1);
        if (cells > (long)GetFloat(args, "maxCells", 2_500_000))
            throw new RemoteException($"Field {cells} cells: give a smaller min=/max= or raise maxCells");

        var collision = EnsureCollision(view, 300);
        while (collision.MoveNext())
            yield return null;

        var watch = Stopwatch.StartNew();
        var grid = new CapsuleGrid(view.FirstPersonCollision.Current, lo, hi, res, radius, height, stepH, slope, drop, dropCost);
        var starts = new List<(int, int, float)>();
        var notFoundSeeds = new JsonArray();
        foreach (var s in seeds)
        {
            if (grid.FindStart(s, out var sx, out var sz, out var sy))
                starts.Add((sx, sz, sy));
            else
                notFoundSeeds.Add(ToJson(s));
        }

        if (starts.Count == 0)
            throw new RemoteException("No seed has walkable ground where the capsule fits");

        var search = new CapsuleSearch();
        var run = grid.Search(starts, null, _ => 0f, maxNodes, search);
        while (run.MoveNext())
            yield return null;

        var pts = search.Nodes.Select(n => grid.Pos(n.Ix, n.Iz, n.Y)).ToList();
        result["states"] = pts.Count;
        result["areaM2"] = Math.Round(pts.Count * (double)res * res, 1);
        result["expanded"] = search.Expanded;
        result["truncated"] = search.Truncated;
        result["min"] = ToJson(pts.Aggregate(new Vector3(float.MaxValue), Vector3.Min));
        result["max"] = ToJson(pts.Aggregate(new Vector3(float.MinValue), Vector3.Max));
        result["field"] = new JsonObject { ["min"] = ToJson(lo), ["max"] = ToJson(hi), ["cells"] = cells };
        result["seedsWithoutGround"] = notFoundSeeds;
        result["ms"] = watch.ElapsedMilliseconds;
        result["params"] = new JsonObject { ["maxDrop"] = drop, ["stepHeight"] = stepH, ["slope"] = slope, ["radius"] = radius, ["height"] = height, ["step"] = res };
        // Nearer than 1 cell to the field border: the flood may have run out of field
        var border = pts.Count(p => p.X < lo.X + 2 * res || p.X > hi.X - 2 * res || p.Z < lo.Z + 2 * res || p.Z > hi.Z - 2 * res);
        result["atFieldBorder"] = border;
        grid = null;
        search = null;
        TrimMemory();
        result["memory"] = MemoryInfo();

        if (GetString(args, "out") is string outFile)
        {
            var dir = Path.GetDirectoryName(outFile);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(outFile, new JsonArray(pts.Select(p => (JsonNode)new JsonArray(Math.Round(p.X, 2), Math.Round(p.Y, 2), Math.Round(p.Z, 2))).ToArray()).ToJsonString());
            result["out"] = outFile;
        }
    }
}
