using StudioCore.Application;
using StudioCore.Editors.MapEditor;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace StudioCore.Utilities.Remote;

/// <summary>
///     view-parts: which parts are visible from a camera (ray grid against the render meshes, with occlusion), with image share,
///     distance and image position. No screenshot, works without textures too.
/// </summary>
public static partial class RemoteControl
{
    private sealed class ViewAcc
    {
        public MeshItem Item;
        public int Pixels;
        public double SumDist, SumX, SumY;
        public float MinDist = float.MaxValue;
        public Vector3 Min = new(float.MaxValue), Max = new(float.MinValue);
        public int BackPixels;
        public Dictionary<string, int> Behind;
    }

    /// <summary>
    ///     view-parts (pose=&lt;pose.json&gt; | poses=&lt;list.json|[...]&gt; | pos=x,y,z (lookat=x,y,z | dir=x,y,z | yaws=0,90,.. [pitch=0]) | camera=current) [fov=40] [grid=160x90]
    ///     [aspect=] [maxdist=200] [types=MapPiece,Object,...] [filter=&lt;regex&gt;] [limit=30] [px=x,y[;x,y] size=1920x1080] [backfaces=true]:
    ///     per part image share (occluded parts do not count), distance, image position, world box of the hits; with px= the part under image pixels.
    ///     backfaces=true: count without back faces as the game draws (the ray continues through back faces); per part backPercent and behind (what is seen instead of it).
    ///     Several views (poses= or yaws=): views[] per view and partsAll over all views.
    /// </summary>
    private static IEnumerator ViewParts(JsonObject args, JsonObject result)
    {
        var view = GetView();
        Vector3 pos = default, fwd = default, right = default, up = default;
        var fov = GetFloat(args, "fov", 40);
        var views = new List<(string Name, Vector3 Pos, Vector3 Fwd, Vector3 Right)>();

        (Vector3, Vector3, Vector3) PoseFile(string file)
        {
            CheckPath("pose", file);
            if (!File.Exists(file))
                throw new RemoteException($"pose file not found: {file}");
            return PoseOf(JsonNode.Parse(File.ReadAllText(file)) as JsonObject, file);
        }

        (Vector3, Vector3, Vector3) PoseOf(JsonObject o, string what)
        {
            if (o?["kamera"] is JsonObject cam)
            {
                var f = Vector3.Normalize(Vec3(cam["vorwaerts"]));
                return (Vec3(cam["pos"]), f, cam["rechts"] != null ? Vector3.Normalize(Vec3(cam["rechts"])) : RightOf(f));
            }

            if (o?["pos"] is JsonNode pn)
            {
                var p0 = Vec3(pn);
                var d = o["dir"] is JsonNode dn ? Vec3(dn) : o["lookat"] is JsonNode ln ? Vec3(ln) - p0 : throw new RemoteException($"{what}: give dir or lookat");
                if (d.LengthSquared() < 1e-8f)
                    throw new RemoteException($"{what}: lookat equals pos");
                var f = Vector3.Normalize(d);
                return (p0, f, RightOf(f));
            }

            throw new RemoteException($"{what}: expected a pose file (kamera) or {{pos, dir|lookat}}");
        }

        if (args["poses"] is JsonNode posesNode)
        {
            // poses=: list of pose files (*_pos.json) and {name, pos, dir|lookat}; as a file or JSON
            if (posesNode is JsonValue pv && pv.TryGetValue<string>(out var pt))
                posesNode = JsonNode.Parse(pt.TrimStart().StartsWith('[') || pt.TrimStart().StartsWith('{') ? pt : File.ReadAllText(pt));
            var arr = posesNode as JsonArray ?? posesNode["poses"] as JsonArray ?? throw new RemoteException("poses must be a list");
            for (var k = 0; k < arr.Count; k++)
            {
                var e = arr[k];
                if (e is JsonValue ev && ev.TryGetValue<string>(out var file))
                {
                    var (p0, f0, r0) = PoseFile(file);
                    views.Add((Path.GetFileName(file), p0, f0, r0));
                }
                else
                {
                    var (p0, f0, r0) = PoseOf(e as JsonObject, $"poses[{k}]");
                    views.Add((e["name"]?.GetValue<string>() ?? $"#{k}", p0, f0, r0));
                }
            }
        }
        else if (GetString(args, "yaws") is string yawsText)
        {
            // yaws=: look around from pos= (0 = +z, 90 = +x), pitch= in degrees (positive = up)
            var p0 = GetVector(args, "pos") ?? throw new RemoteException("yaws= needs pos=x,y,z");
            var pitch = GetFloat(args, "pitch", 0) * MathF.PI / 180;
            foreach (var y in yawsText.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var deg = float.Parse(y, CultureInfo.InvariantCulture);
                var r = deg * MathF.PI / 180;
                var f = Vector3.Normalize(new Vector3(MathF.Sin(r) * MathF.Cos(pitch), MathF.Sin(pitch), MathF.Cos(r) * MathF.Cos(pitch)));
                views.Add(($"yaw {y.Trim()}", p0, f, RightOf(f)));
            }
        }
        else if (GetString(args, "pose") is string poseFile && poseFile.Length > 0)
        {
            var (p0, f0, r0) = PoseFile(poseFile);
            views.Add((null, p0, f0, r0));
        }
        else if (GetString(args, "camera") == "current")
        {
            var t = GetViewport(view).ViewportCamera.CameraTransform;
            var f0 = Vector3.Normalize(Vector3.Transform(Vector3.UnitZ, t.RotationMatrix));
            views.Add((null, t.Position, f0, RightOf(f0)));
            if (!args.ContainsKey("fov"))
                fov = CFG.Current.Viewport.Viewport_Camera_FOV;
        }
        else
        {
            var p0 = GetVector(args, "pos") ?? throw new RemoteException("Give pose=<file>, poses=, pos=x,y,z with lookat=, dir= or yaws=, or camera=current");
            var d = GetVector(args, "dir") ?? (GetVector(args, "lookat") is Vector3 la ? la - p0 : throw new RemoteException("Give lookat=x,y,z or dir=x,y,z"));
            if (d.LengthSquared() < 1e-8f)
                throw new RemoteException("lookat equals pos");
            var f0 = Vector3.Normalize(d);
            views.Add((null, p0, f0, RightOf(f0)));
        }

        if (views.Count == 0)
            throw new RemoteException("No view (empty poses/yaws)");
        if (views.Count > 1 && args["px"] != null)
            throw new RemoteException("px= works with a single view only");
        var grid = (GetString(args, "grid") ?? "160x90").Split('x', 'X');
        var gw = int.Parse(grid[0], CultureInfo.InvariantCulture);
        var gh = int.Parse(grid.Length > 1 ? grid[1] : grid[0], CultureInfo.InvariantCulture);
        if (gw < 4 || gh < 4 || (long)gw * gh > 1_000_000)
            throw new RemoteException("grid must be between 4x4 and 1,000,000 cells");
        var aspect = GetFloat(args, "aspect", (float)gw / gh);
        var maxDist = GetFloat(args, "maxdist", 200);
        var types = ParseTypes(GetString(args, "types"), "MapPiece", "Object", "DummyObject", "Enemy", "DummyEnemy");
        var filter = GetString(args, "filter") is string filterText ? Rx(filterText) : null;
        var limit = (int)GetFloat(args, "limit", 30);
        var tanY = MathF.Tan(fov * MathF.PI / 360f);
        var scene = new MeshScene(view, null, types);
        var backfaces = GetBool(args, "backfaces", false);
        var backs = new List<MeshHit>();

        // First hit; with backfaces=true the first front face (backs = the back faces in front of it)
        bool Cast(Vector3 dir, out MeshHit h)
        {
            backs.Clear();
            return backfaces ? scene.RayCastCulled(pos, dir, maxDist, null, backs, out h) : scene.RayCast(pos, dir, maxDist, null, false, out h);
        }

        Vector3 RayDir(float nx, float ny)   // nx, ny in 0..1 (left/top = 0)
            => Vector3.Normalize(fwd + right * ((nx * 2 - 1) * tanY * aspect) + up * ((1 - ny * 2) * tanY));

        void UseView(int k)
        {
            (_, pos, fwd, right) = views[k];
            up = Vector3.Normalize(Vector3.Cross(fwd, right));
        }

        UseView(0);

        // Part under image pixels of the game screenshot
        if (GetString(args, "px") is string pxText)
        {
            var size = (GetString(args, "size") ?? "1920x1080").Split('x', 'X');
            var iw = float.Parse(size[0], CultureInfo.InvariantCulture);
            var ih = float.Parse(size[1], CultureInfo.InvariantCulture);
            var list = new JsonArray();
            foreach (var p in pxText.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var xy = p.Split(',');
                var x = float.Parse(xy[0], CultureInfo.InvariantCulture);
                var y = float.Parse(xy[1], CultureInfo.InvariantCulture);
                var dir = RayDir((x + 0.5f) / iw, (y + 0.5f) / ih);
                var found = Cast(dir, out var h);
                var row = new JsonObject
                {
                    ["px"] = new JsonArray(x, y),
                    ["part"] = found ? h.Item.Ent.Name : null, ["model"] = found ? h.Item.Model : null,
                    ["distance"] = found ? Round(h.Distance) : null, ["point"] = found ? ToJson(h.Point) : null,
                };
                if (backfaces)
                    row["backs"] = new JsonArray(backs.Select(b => (JsonNode)new JsonObject { ["part"] = b.Item.Ent.Name, ["distance"] = Round(b.Distance) }).ToArray());
                else if (found)
                    row["back"] = h.Back;
                list.Add(row);
            }

            result["pixels"] = list;
            yield break;
        }

        var slice = new Slicer();
        var viewList = new JsonArray();
        for (var vi = 0; vi < views.Count; vi++)
        {
        UseView(vi);
        var target = views.Count == 1 ? result : new JsonObject { ["name"] = views[vi].Name };
        var acc = new Dictionary<MeshItem, ViewAcc>();
        var empty = 0;
        var backPixels = 0;

        for (var j = 0; j < gh; j++)
        {
            for (var i = 0; i < gw; i++)
            {
                var dir = RayDir((i + 0.5f) / gw, (j + 0.5f) / gh);
                var hitFront = Cast(dir, out var h);
                if (backs.Count > 0)
                {
                    backPixels++;
                    var b = backs[0];
                    if (!acc.TryGetValue(b.Item, out var ba))
                        acc[b.Item] = ba = new ViewAcc { Item = b.Item };
                    ba.BackPixels++;
                    ba.Behind ??= new Dictionary<string, int>();
                    var key = hitFront ? h.Item.Ent.Name : "(empty)";
                    ba.Behind[key] = ba.Behind.GetValueOrDefault(key) + 1;
                }

                if (!hitFront)
                {
                    empty++;
                    continue;
                }

                if (!acc.TryGetValue(h.Item, out var a))
                    acc[h.Item] = a = new ViewAcc { Item = h.Item };
                a.Pixels++;
                a.SumDist += h.Distance;
                a.SumX += (i + 0.5) / gw;
                a.SumY += (j + 0.5) / gh;
                a.MinDist = Math.Min(a.MinDist, h.Distance);
                a.Min = Vector3.Min(a.Min, h.Point);
                a.Max = Vector3.Max(a.Max, h.Point);
            }

            if (slice.Due)
            {
                slice.Before();
                yield return null;
                slice.After();
            }
        }

        var total = gw * gh;
        JsonObject PartRow(ViewAcc a)
        {
            var o = new JsonObject { ["part"] = a.Item.Ent.Name, ["model"] = a.Item.Model, ["type"] = a.Item.Type, ["map"] = a.Item.Map,
                ["percent"] = Math.Round(100.0 * a.Pixels / total, 2), ["pixels"] = a.Pixels };
            if (a.Pixels > 0)
            {
                o["distMin"] = Round(a.MinDist);
                o["distMean"] = Round((float)(a.SumDist / a.Pixels));
                o["centerPct"] = new JsonArray(Math.Round(100 * a.SumX / a.Pixels, 1), Math.Round(100 * a.SumY / a.Pixels, 1));
                o["boxMin"] = ToJson(a.Min);
                o["boxMax"] = ToJson(a.Max);
            }

            if (a.BackPixels > 0)
            {
                o["backPercent"] = Math.Round(100.0 * a.BackPixels / total, 2);
                o["behind"] = new JsonObject(a.Behind.OrderByDescending(kv => kv.Value).Take(3)
                    .Select(kv => new KeyValuePair<string, JsonNode>(kv.Key, Math.Round(100.0 * kv.Value / total, 2))));
            }

            return o;
        }

        var rows = acc.Values.Where(a => a.Pixels > 0 && (filter == null || filter.IsMatch(a.Item.Ent.Name))).OrderByDescending(a => a.Pixels).Take(limit)
            .Select(a => (JsonNode)PartRow(a)).ToArray();

        target["camera"] = new JsonObject { ["pos"] = ToJson(pos), ["forward"] = ToJson(fwd), ["fov"] = Round(fov), ["aspect"] = Round(aspect) };
        target["grid"] = $"{gw}x{gh}";
        target["emptyPercent"] = Math.Round(100.0 * empty / total, 2);
        target["partsSeen"] = acc.Count;
        target["parts"] = new JsonArray(rows);
        if (backfaces)
        {
            target["backPercent"] = Math.Round(100.0 * backPixels / total, 2);
            target["backParts"] = new JsonArray(acc.Values.Where(a => a.BackPixels > 0 && (filter == null || filter.IsMatch(a.Item.Ent.Name)))
                .OrderByDescending(a => a.BackPixels).Take(limit).Select(a => (JsonNode)PartRow(a)).ToArray());
        }

        if (views.Count > 1)
            viewList.Add(target);
        }

        if (views.Count > 1)
        {
            result["views"] = viewList;
            // Parts over all views: in how many visible, largest share
            result["partsAll"] = new JsonArray(viewList.SelectMany(v => ((JsonArray)v["parts"]).Select(r => (View: (string)v["name"], Part: (string)r["part"], Pct: (double)r["percent"])))
                .GroupBy(x => x.Part).OrderByDescending(g => g.Max(x => x.Pct)).Take(limit)
                .Select(g => (JsonNode)new JsonObject { ["part"] = g.Key, ["views"] = g.Count(), ["percentMax"] = g.Max(x => x.Pct), ["bestView"] = g.MaxBy(x => x.Pct).View }).ToArray());
        }

        result["note"] = "percent = share of grid cells in which the part is in front (with occlusion, render meshes); centerPct = image centroid in % (0/0 top left); " +
                         "field of view vertical, game screenshots 40 degrees; parts without a readable FLVER do not count; empty cells = sky or beyond maxdist" +
                         (backfaces ? "; backfaces=true: back faces do not count (as in game), backPercent = cells in which the back face of the part was in front, behind = what is seen there instead of it" : "");
    }

    private static Vector3 Vec3(JsonNode n) => n is JsonArray a && a.Count == 3
        ? new Vector3((float)a[0], (float)a[1], (float)a[2])
        : throw new RemoteException("expected [x,y,z]");

    private static Vector3 RightOf(Vector3 fwd)
    {
        var r = Vector3.Cross(Vector3.UnitY, fwd);
        return r.LengthSquared() < 1e-8f ? Vector3.UnitX : Vector3.Normalize(r);
    }
}
