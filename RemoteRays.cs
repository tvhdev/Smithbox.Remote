using StudioCore.Editors.MapEditor;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace StudioCore.Utilities.Remote;

/// <summary>
///     rays: many rays in one call (instead of one HTTP call per ray). Input as a list, output in columns.
/// </summary>
public static partial class RemoteControl
{
    private sealed class RayJob
    {
        public Vector3 From, Dir;
        public float Max;
        public bool Segment;       // from/to: free if nothing is hit before the target
        public string IgnorePart;  // part that does not block (target)
    }

    /// <summary>JSON object argument: as an object or as JSON text</summary>
    private static JsonObject ObjectArg(JsonObject args, string name)
    {
        var node = args[name];
        if (node == null)
            return null;
        if (node is JsonValue && GetString(args, name) is string s)
            node = JsonNode.Parse(s);
        return node as JsonObject ?? throw new RemoteException($"'{name}' must be a JSON object");
    }

    /// <summary>Point list from a field: [[x,y,z],...], [{"pos":[..]},...] or "@file.json" (a list or {"points": [...]})</summary>
    private static List<Vector3> PointsOf(JsonObject o, string name)
    {
        var node = o[name] ?? throw new RemoteException($"missing '{name}'");
        if (node is JsonValue && (string)node is string s && s.StartsWith('@'))
        {
            CheckPath(name, s[1..]);
            var doc = ReadJsonFile(s[1..]);
            node = doc as JsonArray ?? doc?["points"] ?? throw new RemoteException($"{s[1..]}: expected a list of points");
        }

        return node is JsonArray arr
            ? arr.Select(e => e is JsonArray a ? Vec3(a) : e is JsonObject po && po["pos"] != null ? Vec3(po["pos"]) : throw new RemoteException($"'{name}': point must be [x,y,z] or {{\"pos\":[..]}}")).ToList()
            : throw new RemoteException($"'{name}' must be a list of points or @file");
    }

    /// <summary>
    ///     Rays from grid=, pairs= or fan= (instead of a list); extra = additional columns per ray (grid row/column, pair indices, fan angle)
    /// </summary>
    private static List<RayJob> GeneratedRays(JsonObject args, Dictionary<string, JsonArray> extra, JsonObject result)
    {
        var jobs = new List<RayJob>();
        JsonArray X(string name) => extra.TryGetValue(name, out var a) ? a : extra[name] = new JsonArray();

        if (ObjectArg(args, "grid") is JsonObject g)
        {
            var plane = ((string)g["plane"] ?? "y").ToLowerInvariant();
            var at = (float)(g["at"] ?? throw new RemoteException("grid needs 'at' (plane position)"));
            var min = g["min"] as JsonArray ?? throw new RemoteException("grid needs min [a,b]");
            var max = g["max"] as JsonArray ?? throw new RemoteException("grid needs max [a,b]");
            var step = g["step"] != null ? (float)g["step"] : 0.25f;
            var range = g["range"] != null ? (float)g["range"] : 100f;
            // Plane y: axes (x, z), plane x: (z, y), plane z: (x, y); default direction into the plane (-axis)
            Vector3 P(float a, float b) => plane switch
            {
                "y" => new Vector3(a, at, b),
                "x" => new Vector3(at, b, a),
                "z" => new Vector3(a, b, at),
                _ => throw new RemoteException("grid plane must be x, y or z"),
            };
            var dir = g["dir"] is JsonArray d ? Vector3.Normalize(Vec3(d)) : plane switch { "y" => -Vector3.UnitY, "x" => -Vector3.UnitX, _ => -Vector3.UnitZ };
            float a0 = (float)min[0], b0 = (float)min[1], a1 = (float)max[0], b1 = (float)max[1];
            var cols = (int)MathF.Floor((a1 - a0) / step + 1e-4f) + 1;
            var rows = (int)MathF.Floor((b1 - b0) / step + 1e-4f) + 1;
            if ((long)cols * rows > 2_000_000)
                throw new RemoteException($"grid {cols} x {rows}: more than 2,000,000 rays");
            for (var r = 0; r < rows; r++)
            for (var c = 0; c < cols; c++)
            {
                jobs.Add(new RayJob { From = P(a0 + c * step, b0 + r * step), Dir = dir, Max = range });
                X("row").Add(r);
                X("col").Add(c);
            }

            result["grid"] = new JsonObject
            {
                ["plane"] = plane, ["rows"] = rows, ["cols"] = cols, ["step"] = step, ["dir"] = ToJson(dir),
                ["axes"] = plane switch { "y" => "col = x, row = z", "x" => "col = z, row = y", _ => "col = x, row = y" },
            };
        }
        else if (ObjectArg(args, "pairs") is JsonObject pr)
        {
            var a = PointsOf(pr, "from");
            var b = PointsOf(pr, "to");
            var maxD = pr["maxDist"] != null ? (float)pr["maxDist"] : float.MaxValue;
            for (var i = 0; i < a.Count; i++)
            for (var k = 0; k < b.Count; k++)
            {
                var v = b[k] - a[i];
                var len = v.Length();
                if (len > maxD || len < 1e-4f)
                    continue;
                jobs.Add(new RayJob { From = a[i], Dir = v / len, Max = len, Segment = true });
                X("fromIndex").Add(i);
                X("toIndex").Add(k);
            }
        }
        else if (ObjectArg(args, "fan") is JsonObject fn)
        {
            var pts = PointsOf(fn, "points");
            var dirs = fn["dirs"] != null ? (int)(float)fn["dirs"] : 16;
            var heights = fn["heights"] is JsonArray hs ? hs.Select(h => (float)h).ToList() : new List<float> { 1f };
            var range = fn["max"] != null ? (float)fn["max"] : 1.5f;
            for (var i = 0; i < pts.Count; i++)
            foreach (var h in heights)
            for (var k = 0; k < dirs; k++)
            {
                var ang = 2 * MathF.PI * k / dirs;
                jobs.Add(new RayJob { From = pts[i] + new Vector3(0, h, 0), Dir = new Vector3(MathF.Sin(ang), 0, MathF.Cos(ang)), Max = range });
                X("point").Add(i);
                X("height").Add(h);
                X("angle").Add(MathF.Round(360f * k / dirs, 2));
            }
        }

        return jobs;
    }

    /// <summary>
    ///     rays (file=&lt;rays.json&gt; | rays=[...] | grid={..} | pairs={..} | fan={..}) [target=collision|mesh|both] [skip=&lt;regex&gt;] [types=MapPiece,Object,...]
    ///     [out=&lt;result.json&gt;] [all=false] [hits=all maxHits=16] [cull=back|report]. Per ray: {"from":[x,y,z],"to":[x,y,z]} (line of sight), {"from":..,"dir":..,"max":100}
    ///     (first hit) or {"x":..,"z":..,"y":1000} (ground: straight down, max 5000); optional "part" = part that does not count.
    /// </summary>
    private static IEnumerator Rays(JsonObject args, JsonObject result)
    {
        var view = GetView();
        var extra = new Dictionary<string, JsonArray>();
        var generated = GeneratedRays(args, extra, result);

        JsonNode listNode;
        if (args["grid"] != null || args["pairs"] != null || args["fan"] != null)
            listNode = new JsonArray();
        else if (GetString(args, "file") is string file && file.Length > 0)
        {
            if (!File.Exists(file))
                throw new RemoteException($"file not found: {file}");
            listNode = JsonNode.Parse(File.ReadAllText(file));
        }
        else
        {
            var node = args["rays"] ?? throw new RemoteException("Give file=<rays.json> or rays=[...]");
            listNode = node is JsonValue && GetString(args, "rays") is string s ? JsonNode.Parse(s) : node;
        }

        if (listNode is not JsonArray list)
            throw new RemoteException("The rays must be a JSON list");

        var jobs = new List<RayJob>(list.Count);
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] is not JsonObject o)
                throw new RemoteException($"Ray {i} is not an object");

            var job = new RayJob { IgnorePart = GetString(o, "part") };
            if (GetVector(o, "from") is Vector3 from)
            {
                job.From = from;
                if (GetVector(o, "to") is Vector3 to)
                {
                    var d = to - from;
                    job.Max = d.Length();
                    job.Dir = job.Max > 1e-6f ? d / job.Max : Vector3.UnitY;
                    job.Segment = true;
                }
                else if (GetVector(o, "dir") is Vector3 dir && dir.LengthSquared() > 1e-8f)
                {
                    job.Dir = Vector3.Normalize(dir);
                    job.Max = GetFloat(o, "max", 100);
                }
                else
                {
                    throw new RemoteException($"Ray {i} needs 'to' or 'dir'");
                }
            }
            else if (o["x"] != null && o["z"] != null)
            {
                job.From = new Vector3(GetFloat(o, "x", 0), GetFloat(o, "y", 1000), GetFloat(o, "z", 0));
                job.Dir = -Vector3.UnitY;
                job.Max = 5000;
            }
            else
            {
                throw new RemoteException($"Ray {i} needs 'from' (with 'to' or 'dir') or 'x' and 'z'");
            }

            jobs.Add(job);
        }

        jobs.AddRange(generated);
        if (jobs.Count == 0)
            throw new RemoteException("No rays (empty list, or grid/pairs/fan produced none)");

        var target = (GetString(args, "target") ?? "collision").ToLowerInvariant();
        if (target is not ("collision" or "mesh" or "both"))
            throw new RemoteException("target must be collision, mesh or both");
        var useCollision = target != "mesh";
        var useMesh = target != "collision";
        var skip = GetString(args, "skip") is string sk ? Rx(sk) : null;
        var outFile = GetString(args, "out");
        var all = GetBool(args, "all", false);
        var hitsAll = GetString(args, "hits") == "all";
        var maxHits = (int)GetFloat(args, "maxHits", 16);
        var cull = GetString(args, "cull");
        if (cull is not (null or "back" or "report"))
            throw new RemoteException("cull must be back or report");
        var backs = new List<MeshHit>();

        if (outFile == null && jobs.Count > 5000)
            throw new RemoteException($"{jobs.Count} rays: give out=<result.json> (inline only up to 5000)");

        FirstPersonCollisionSet set = null;
        if (useCollision)
        {
            var collision = EnsureCollision(view, 300);
            while (collision.MoveNext())
                yield return null;
            set = view.FirstPersonCollision.Current;
        }

        MeshScene scene = null;
        if (useMesh)
        {
            var types = ParseTypes(GetString(args, "types"), "MapPiece", "Object", "DummyObject", "Enemy", "DummyEnemy");
            scene = new MeshScene(view, null, types);
        }

        var n = jobs.Count;
        var cols = new Dictionary<string, JsonArray>();
        JsonArray Col(string name) => cols.TryGetValue(name, out var a) ? a : cols[name] = new JsonArray();

        var watch = Stopwatch.StartNew();
        var slice = new Slicer();
        var blockedC = 0;
        var blockedM = 0;
        var backThrough = 0;

        // Hit and clearance per ray; a hit before "max - 0.05" (segment) or within "max" (direction) blocks
        for (var i = 0; i < n; i++)
        {
            var j = jobs[i];
            var reach = j.Segment ? j.Max - 0.05f : j.Max;

            if (useCollision)
            {
                var hitFound = false;
                FirstPersonHit hit = default;
                var origin = j.From;
                var travelled = 0f;
                // skip hits in the ignored part (like los part=)
                for (var k = 0; k < 16; k++)
                {
                    if (!set.RayCast(origin, j.Dir, Math.Max(0.001f, j.Max - travelled), out hit))
                        break;
                    if (j.IgnorePart != null && hit.Mesh?.PartName == j.IgnorePart)
                    {
                        travelled += hit.Distance + 0.01f;
                        origin = hit.Point + j.Dir * 0.01f;
                        continue;
                    }

                    hit.Distance += travelled;
                    hitFound = true;
                    break;
                }

                var blocked = hitFound && (!j.Segment || hit.Distance < reach);
                if (blocked)
                    blockedC++;
                Col("free").Add(!blocked);
                Col("dist").Add(hitFound ? Round(hit.Distance) : null);
                Col("part").Add(hitFound ? hit.Mesh?.PartName : null);
                Col("point").Add(hitFound ? Short(hit.Point) : null);
                Col("normal").Add(hitFound ? Short(hit.Normal) : null);
                if (all)
                    Col("material").Add(hitFound ? hit.Material : null);
                if (hitsAll)
                {
                    // All hits along the ray (layers): [distance, part]
                    var layers = new JsonArray();
                    var o = j.From;
                    var done = 0f;
                    for (var k = 0; k < maxHits && set.RayCast(o, j.Dir, Math.Max(0.001f, j.Max - done), out var hk); k++)
                    {
                        layers.Add(new JsonArray(Round(done + hk.Distance), hk.Mesh?.PartName));
                        done += hk.Distance + 0.005f;
                        o = j.From + j.Dir * done;
                    }

                    Col("hits").Add(layers);
                }
            }

            if (useMesh)
            {
                Func<MeshItem, bool> skipItem = it => (skip != null && skip.IsMatch(it.Ent.Name)) || (j.IgnorePart != null && it.Ent.Name == j.IgnorePart);
                backs.Clear();
                MeshHit h;
                var found = cull == "back"
                    ? scene.RayCastCulled(j.From, j.Dir, j.Max, skipItem, backs, out h)
                    : scene.RayCast(j.From, j.Dir, j.Max, skipItem, false, out h);
                var blocked = found && (!j.Segment || h.Distance < reach);
                if (blocked)
                    blockedM++;
                Col("freeRender").Add(!blocked);
                Col("distRender").Add(found ? Round(h.Distance) : null);
                Col("partRender").Add(found ? h.Item.Ent.Name : null);
                Col("pointRender").Add(found ? Short(h.Point) : null);
                Col("normalRender").Add(found ? Short(h.Normal) : null);
                if (cull == "report")
                {
                    Col("backRender").Add(found ? h.Back : null);
                    Col("faceRender").Add(found ? Short(h.Face) : null);
                }
                else if (cull == "back")
                {
                    // Back faces the ray passed through, as in game: [distance, part]
                    Col("backRender").Add(backs.Count > 0 ? new JsonArray(backs.Select(b => (JsonNode)new JsonArray(Round(b.Distance), b.Item.Ent.Name)).ToArray()) : null);
                    if (backs.Count > 0)
                        backThrough++;
                }

                if (hitsAll)
                {
                    var layers = new JsonArray();
                    var done = 0f;
                    for (var k = 0; k < maxHits && scene.RayCast(j.From + j.Dir * done, j.Dir, j.Max - done, skipItem, false, out var hk); k++)
                    {
                        layers.Add(new JsonArray(Round(done + hk.Distance), hk.Item.Ent.Name, hk.Back));
                        done += hk.Distance + 0.005f;
                    }

                    Col("hitsRender").Add(layers);
                }
            }

            if (slice.Due)
            {
                slice.Before();
                yield return null;
                slice.After();
            }
        }

        result["count"] = n;
        result["target"] = target;
        result["ms"] = watch.ElapsedMilliseconds;
        if (useCollision)
            result["blocked"] = blockedC;
        if (useMesh)
            result["blockedRender"] = blockedM;
        if (cull == "back")
            result["throughBack"] = backThrough;
        foreach (var (name, col) in extra)
            cols[name] = col;

        if (outFile != null)
        {
            var dir = Path.GetDirectoryName(outFile);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var doc = new JsonObject { ["count"] = n };
            foreach (var (name, col) in cols)
                doc[name] = col;
            File.WriteAllText(outFile, doc.ToJsonString());
            result["out"] = outFile;
        }
        else
        {
            foreach (var (name, col) in cols)
                result[name] = col;
        }
    }

    private static JsonArray Short(Vector3 v) => new(Math.Round(v.X, 2), Math.Round(v.Y, 2), Math.Round(v.Z, 2));
}
