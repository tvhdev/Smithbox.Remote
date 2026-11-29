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
    }

    /// <summary>
    ///     view-parts (pose=&lt;pose.json&gt; | pos=x,y,z (lookat=x,y,z | dir=x,y,z) | camera=current) [fov=40] [grid=160x90]
    ///     [aspect=] [maxdist=200] [types=MapPiece,Object,...] [filter=&lt;regex&gt;] [limit=30] [px=x,y[;x,y] size=1920x1080]:
    ///     per part image share (occluded parts do not count), distance, image position, world box of the hits; with px= the part under image pixels.
    /// </summary>
    private static IEnumerator ViewParts(JsonObject args, JsonObject result)
    {
        var view = GetView();
        Vector3 pos, fwd, right;
        var fov = GetFloat(args, "fov", 40);

        if (GetString(args, "pose") is string poseFile && poseFile.Length > 0)
        {
            if (!File.Exists(poseFile))
                throw new RemoteException($"pose file not found: {poseFile}");
            var cam = JsonNode.Parse(File.ReadAllText(poseFile))?["kamera"] as JsonObject
                      ?? throw new RemoteException("pose file has no 'kamera' (expected work/feedback/*_pos.json)");
            pos = Vec3(cam["pos"]);
            fwd = Vector3.Normalize(Vec3(cam["vorwaerts"]));
            right = cam["rechts"] != null ? Vector3.Normalize(Vec3(cam["rechts"])) : RightOf(fwd);
        }
        else if (GetString(args, "camera") == "current")
        {
            var t = GetViewport(view).ViewportCamera.CameraTransform;
            pos = t.Position;
            fwd = Vector3.Normalize(Vector3.Transform(Vector3.UnitZ, t.RotationMatrix));
            right = RightOf(fwd);
            if (!args.ContainsKey("fov"))
                fov = CFG.Current.Viewport.Viewport_Camera_FOV;
        }
        else
        {
            pos = GetVector(args, "pos") ?? throw new RemoteException("Give pose=<file>, pos=x,y,z with lookat= or dir=, or camera=current");
            var d = GetVector(args, "dir") ?? (GetVector(args, "lookat") is Vector3 la ? la - pos : throw new RemoteException("Give lookat=x,y,z or dir=x,y,z"));
            if (d.LengthSquared() < 1e-8f)
                throw new RemoteException("lookat equals pos");
            fwd = Vector3.Normalize(d);
            right = RightOf(fwd);
        }

        var up = Vector3.Normalize(Vector3.Cross(fwd, right));
        var grid = (GetString(args, "grid") ?? "160x90").Split('x', 'X');
        var gw = int.Parse(grid[0], CultureInfo.InvariantCulture);
        var gh = int.Parse(grid.Length > 1 ? grid[1] : grid[0], CultureInfo.InvariantCulture);
        if (gw < 4 || gh < 4 || (long)gw * gh > 1_000_000)
            throw new RemoteException("grid must be between 4x4 and 1,000,000 cells");
        var aspect = GetFloat(args, "aspect", (float)gw / gh);
        var maxDist = GetFloat(args, "maxdist", 200);
        var types = ParseTypes(GetString(args, "types"), "MapPiece", "Object", "DummyObject", "Enemy", "DummyEnemy");
        var filter = GetString(args, "filter") is string f ? new Regex(f, RegexOptions.IgnoreCase) : null;
        var limit = (int)GetFloat(args, "limit", 30);
        var tanY = MathF.Tan(fov * MathF.PI / 360f);
        var scene = new MeshScene(view, null, types);

        Vector3 RayDir(float nx, float ny)   // nx, ny in 0..1 (left/top = 0)
            => Vector3.Normalize(fwd + right * ((nx * 2 - 1) * tanY * aspect) + up * ((1 - ny * 2) * tanY));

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
                var found = scene.RayCast(pos, dir, maxDist, null, false, out var h);
                list.Add(new JsonObject
                {
                    ["px"] = new JsonArray(x, y),
                    ["part"] = found ? h.Item.Ent.Name : null, ["model"] = found ? h.Item.Model : null,
                    ["distance"] = found ? Round(h.Distance) : null, ["point"] = found ? ToJson(h.Point) : null,
                });
            }

            result["pixels"] = list;
            yield break;
        }

        var acc = new Dictionary<MeshItem, ViewAcc>();
        var empty = 0;
        var slice = new Slicer();

        for (var j = 0; j < gh; j++)
        {
            for (var i = 0; i < gw; i++)
            {
                var dir = RayDir((i + 0.5f) / gw, (j + 0.5f) / gh);
                if (!scene.RayCast(pos, dir, maxDist, null, false, out var h))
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
        var rows = acc.Values.Where(a => filter == null || filter.IsMatch(a.Item.Ent.Name)).OrderByDescending(a => a.Pixels).Take(limit)
            .Select(a => (JsonNode)new JsonObject
            {
                ["part"] = a.Item.Ent.Name, ["model"] = a.Item.Model, ["type"] = a.Item.Type, ["map"] = a.Item.Map,
                ["percent"] = Math.Round(100.0 * a.Pixels / total, 2), ["pixels"] = a.Pixels,
                ["distMin"] = Round(a.MinDist), ["distMean"] = Round((float)(a.SumDist / a.Pixels)),
                ["centerPct"] = new JsonArray(Math.Round(100 * a.SumX / a.Pixels, 1), Math.Round(100 * a.SumY / a.Pixels, 1)),
                ["boxMin"] = ToJson(a.Min), ["boxMax"] = ToJson(a.Max),
            }).ToArray();

        result["camera"] = new JsonObject { ["pos"] = ToJson(pos), ["forward"] = ToJson(fwd), ["fov"] = Round(fov), ["aspect"] = Round(aspect) };
        result["grid"] = $"{gw}x{gh}";
        result["emptyPercent"] = Math.Round(100.0 * empty / total, 2);
        result["partsSeen"] = acc.Count;
        result["parts"] = new JsonArray(rows);
        result["note"] = "percent = share of grid cells in which the part is in front (with occlusion, render meshes); centerPct = image centroid in % (0/0 top left); " +
                         "field of view vertical, game screenshots 40 degrees; parts without a readable FLVER do not count; empty cells = sky or beyond maxdist";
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
