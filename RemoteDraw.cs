using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using StudioCore.Editors.Viewport;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace StudioCore.Utilities.Remote;

/// <summary>
///     draw: shapes in world coordinates (lines, paths, boxes, spheres, circles, arrows, points, text) that are drawn onto
///     screenshots. They are an overlay on the image only: nothing in the maps or the scene changes. Shapes are kept in layers
///     until cleared (or saved to a file), so one agent can mark spots, another can look at them.
/// </summary>
public static partial class RemoteControl
{
    private static readonly List<JsonObject> DrawnShapes = new();

    private static readonly Dictionary<string, Rgba32> ColorNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["red"] = new Rgba32(255, 60, 60), ["green"] = new Rgba32(60, 220, 90), ["blue"] = new Rgba32(80, 160, 255),
        ["yellow"] = new Rgba32(255, 220, 40), ["magenta"] = new Rgba32(255, 60, 255), ["cyan"] = new Rgba32(60, 230, 230),
        ["white"] = new Rgba32(255, 255, 255), ["orange"] = new Rgba32(255, 150, 30), ["black"] = new Rgba32(0, 0, 0),
    };

    /// <summary>Adds one shape to a layer from code (used by commands with draw=true)</summary>
    private static void DrawAddShape(string layer, string type, params (string Key, object Value)[] fields)
    {
        var o = new JsonObject { ["type"] = type, ["layer"] = layer };
        foreach (var (k, v) in fields)
            o[k] = v is JsonNode n ? n : JsonSerializer.SerializeToNode(v);
        DrawnShapes.Add(o);
    }

    private static float DrawNum(JsonNode n, string what)
    {
        if (n is JsonValue v && float.TryParse(v.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var f))
            return f;

        throw new RemoteException($"draw: '{what}' must be a number");
    }

    private static Vector3 DrawVec(JsonNode n, string what)
    {
        if (n is JsonArray a && a.Count == 3)
            return new Vector3(DrawNum(a[0], what), DrawNum(a[1], what), DrawNum(a[2], what));

        throw new RemoteException($"draw: '{what}' must be [x,y,z]");
    }

    private static Rgba32 DrawColor(JsonNode n, Rgba32 fallback)
    {
        if (n == null)
            return fallback;

        if (n is JsonArray a && a.Count >= 3)
            return new Rgba32((byte)DrawNum(a[0], "color"), (byte)DrawNum(a[1], "color"), (byte)DrawNum(a[2], "color"));

        var s = n is JsonValue jv && jv.TryGetValue<string>(out var str) ? str : n.ToString();

        if (ColorNames.TryGetValue(s, out var named))
            return named;

        if (s.StartsWith('#') && s.Length == 7 && int.TryParse(s.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
            return new Rgba32((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

        throw new RemoteException($"draw: unknown color '{s}' (red, green, blue, yellow, magenta, cyan, white, orange, black, #rrggbb or [r,g,b])");
    }

    /// <summary>A list of shapes from a JSON array or a string holding one</summary>
    private static List<JsonObject> DrawParse(JsonObject args, string name)
    {
        var node = args[name];

        if (node == null)
            return null;

        if (node is JsonValue && GetString(args, name) is string s)
            node = JsonNode.Parse(s);

        if (node is JsonObject single)
            node = new JsonArray(single.DeepClone());

        if (node is not JsonArray arr)
            throw new RemoteException($"'{name}' must be a list of shapes [{{\"type\":\"line\",\"a\":[x,y,z],\"b\":[x,y,z]}},...]");

        var list = new List<JsonObject>();

        foreach (var e in arr)
        {
            if (e is not JsonObject o || o["type"] == null)
                throw new RemoteException("draw: every shape needs a \"type\"");

            DrawCheck(o);
            list.Add((JsonObject)o.DeepClone());
        }

        return list;
    }

    /// <summary>Parses a shape once, so a mistake is reported when it is added, not at the next screenshot</summary>
    private static void DrawCheck(JsonObject o)
    {
        switch (o["type"]!.ToString())
        {
            case "line":
            case "arrow":
                DrawVec(o["a"], "a"); DrawVec(o["b"], "b"); break;
            case "path":
                if (o["points"] is not JsonArray pts || pts.Count < 2)
                    throw new RemoteException("draw: path needs points=[[x,y,z],...] (at least 2)");
                foreach (var p in pts) DrawVec(p, "points");
                break;
            case "box":
                if (o["min"] != null) { DrawVec(o["min"], "min"); DrawVec(o["max"], "max"); }
                else { DrawVec(o["center"], "center"); DrawVec(o["size"], "size"); }
                break;
            case "sphere":
            case "circle":
                DrawVec(o["center"], "center"); DrawNum(o["r"], "r"); break;
            case "point":
                DrawVec(o["at"], "at"); break;
            case "text":
                DrawVec(o["at"], "at");
                if (o["text"] == null) throw new RemoteException("draw: text needs text=\"...\"");
                break;
            default:
                throw new RemoteException($"draw: unknown shape type '{o["type"]}' (line, arrow, path, box, sphere, circle, point, text)");
        }
    }

    private static IEnumerator Draw(JsonObject args, JsonObject result)
    {
        var op = GetString(args, "op") ?? (Has(args, "shapes") ? "add" : "list");
        var layer = GetString(args, "layer") ?? "default";

        switch (op)
        {
            case "add":
            {
                var list = DrawParse(args, "shapes") ?? throw new RemoteException("draw add needs shapes=[...]");

                foreach (var o in list)
                {
                    o["layer"] ??= layer;
                    DrawnShapes.Add(o);
                }

                result["added"] = list.Count;
                break;
            }
            case "clear":
                result["removed"] = Has(args, "layer") ? DrawnShapes.RemoveAll(s => s["layer"]?.ToString() == layer) : DrawnShapes.RemoveAll(_ => true);
                break;
            case "list":
                break;
            case "save":
            {
                var file = RequireString(args, "file");
                var folder = Path.GetDirectoryName(file);
                if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
                File.WriteAllText(file, new JsonArray(DrawnShapes.Select(s => (JsonNode)s.DeepClone()).ToArray()).ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                result["file"] = file;
                break;
            }
            case "load":
            {
                var file = RequireString(args, "file");
                var list = DrawParse(new JsonObject { ["shapes"] = File.ReadAllText(file) }, "shapes");
                if (!GetBool(args, "keep", false)) DrawnShapes.Clear();
                DrawnShapes.AddRange(list);
                result["loaded"] = list.Count;
                break;
            }
            default:
                throw new RemoteException("draw: op is add, clear, list, save or load");
        }

        result["count"] = DrawnShapes.Count;
        result["layers"] = new JsonObject(DrawnShapes.GroupBy(s => s["layer"]?.ToString() ?? "default")
            .Select(g => new KeyValuePair<string, JsonNode>(g.Key, g.Count())));

        if (op == "list" && GetBool(args, "full", false))
            result["shapes"] = new JsonArray(DrawnShapes.Select(s => (JsonNode)s.DeepClone()).ToArray());

        yield break;
    }

    /// <summary>The line segments (world coordinates) and texts of a shape</summary>
    private static void DrawGeometry(JsonObject o, List<(Vector3 A, Vector3 B)> segs, List<(Vector3 At, string Text)> texts, List<Vector3> points)
    {
        void Ring(Vector3 c, float r, int axis)
        {
            const int n = 32;
            Vector3 P(int i)
            {
                var t = MathF.Tau * i / n;
                var (s, k) = (MathF.Sin(t) * r, MathF.Cos(t) * r);
                return axis switch { 0 => c + new Vector3(0, k, s), 1 => c + new Vector3(k, 0, s), _ => c + new Vector3(k, s, 0) };
            }
            for (var i = 0; i < n; i++) segs.Add((P(i), P(i + 1)));
        }

        switch (o["type"]!.ToString())
        {
            case "line":
                segs.Add((DrawVec(o["a"], "a"), DrawVec(o["b"], "b")));
                break;
            case "arrow":
            {
                var a = DrawVec(o["a"], "a");
                var b = DrawVec(o["b"], "b");
                segs.Add((a, b));
                var d = b - a;
                var len = d.Length();
                if (len > 1e-4f)
                {
                    d /= len;
                    var side = Vector3.Cross(d, Math.Abs(d.Y) > 0.95f ? Vector3.UnitX : Vector3.UnitY);
                    side = Vector3.Normalize(side) * (len * 0.12f);
                    var back = b - d * (len * 0.2f);
                    segs.Add((b, back + side));
                    segs.Add((b, back - side));
                }
                break;
            }
            case "path":
            {
                var pts = ((JsonArray)o["points"]!).Select(p => DrawVec(p, "points")).ToList();
                for (var i = 0; i + 1 < pts.Count; i++) segs.Add((pts[i], pts[i + 1]));
                if (o["closed"]?.GetValue<bool>() == true) segs.Add((pts[^1], pts[0]));
                break;
            }
            case "box":
            {
                Vector3 min, max;
                var rot = Matrix4x4.Identity;
                Vector3 center;
                if (o["min"] != null)
                {
                    min = DrawVec(o["min"], "min"); max = DrawVec(o["max"], "max");
                    center = (min + max) / 2;
                }
                else
                {
                    center = DrawVec(o["center"], "center");
                    var size = DrawVec(o["size"], "size");
                    min = center - size / 2; max = center + size / 2;
                }
                if (o["yaw"] != null) rot = Matrix4x4.CreateRotationY(DrawNum(o["yaw"], "yaw") * MathF.PI / 180f);
                var c = new Vector3[8];
                for (var i = 0; i < 8; i++)
                {
                    var p = new Vector3((i & 1) != 0 ? max.X : min.X, (i & 2) != 0 ? max.Y : min.Y, (i & 4) != 0 ? max.Z : min.Z);
                    c[i] = center + Vector3.Transform(p - center, rot);
                }
                foreach (var (i, j) in new[] { (0, 1), (2, 3), (4, 5), (6, 7), (0, 2), (1, 3), (4, 6), (5, 7), (0, 4), (1, 5), (2, 6), (3, 7) })
                    segs.Add((c[i], c[j]));
                break;
            }
            case "sphere":
            {
                var c = DrawVec(o["center"], "center"); var r = DrawNum(o["r"], "r");
                Ring(c, r, 0); Ring(c, r, 1); Ring(c, r, 2);
                break;
            }
            case "circle":
                Ring(DrawVec(o["center"], "center"), DrawNum(o["r"], "r"), 1);
                break;
            case "point":
                points.Add(DrawVec(o["at"], "at"));
                break;
            case "text":
                texts.Add((DrawVec(o["at"], "at"), o["text"]!.ToString()));
                break;
        }

        if (o["label"] != null && o["type"]!.ToString() != "text")
        {
            var anchor = o["type"]!.ToString() switch
            {
                "line" or "arrow" => (DrawVec(o["a"], "a") + DrawVec(o["b"], "b")) / 2,
                "path" => ((JsonArray)o["points"]!).Select(p => DrawVec(p, "points")).First(),
                "box" => o["min"] != null ? (DrawVec(o["min"], "min") + DrawVec(o["max"], "max")) / 2 : DrawVec(o["center"], "center"),
                "point" => DrawVec(o["at"], "at"),
                _ => DrawVec(o["center"], "center"),
            };
            texts.Add((anchor, o["label"]!.ToString()));
        }
    }

    /// <summary>Draws the stored shapes (layers= filters, shapes=false turns them off) and the shapes of draw=[...] onto a screenshot</summary>
    private static void DrawShapesOnImage(VulkanViewport viewport, JsonObject args, string path, JsonObject result)
    {
        var shapes = new List<JsonObject>();

        if (GetBool(args, "shapes", true))
        {
            var layers = GetString(args, "layers")?.Split(',', StringSplitOptions.RemoveEmptyEntries);
            shapes.AddRange(DrawnShapes.Where(s => layers == null || layers.Contains(s["layer"]?.ToString() ?? "default")));
        }

        shapes.AddRange(DrawParse(args, "draw") ?? new List<JsonObject>());

        if (shapes.Count == 0)
            return;

        using var image = SixLabors.ImageSharp.Image.Load<Rgba32>(path);
        var sx = (float)image.Width / viewport.Width;
        var sy = (float)image.Height / viewport.Height;
        var used = new List<ViewportLabels.Box>();
        var textScale = Math.Clamp((int)GetFloat(args, "labelScale", 1), 1, 4);

        bool Project(Vector3 w, out int x, out int y)
        {
            var s = viewport.WorldToScreen(w, out var front);
            x = (int)(s.X * sx); y = (int)(s.Y * sy);
            return front && Math.Abs(x) < 20000 && Math.Abs(y) < 20000;
        }

        foreach (var o in shapes)
        {
            var segs = new List<(Vector3 A, Vector3 B)>();
            var texts = new List<(Vector3 At, string Text)>();
            var points = new List<Vector3>();
            DrawGeometry(o, segs, texts, points);
            var color = DrawColor(o["color"], new Rgba32(255, 60, 255));
            var width = Math.Clamp((int)(o["width"] != null ? DrawNum(o["width"], "width") : 2), 1, 8);

            foreach (var (a, b) in segs)
            {
                // Sampled so that a segment crossing the camera plane or the image edge still shows its visible part
                var n = Math.Clamp((int)(Vector3.Distance(a, b) / 0.4f), 1, 96);
                var prevOk = Project(a, out var px, out var py);
                for (var i = 1; i <= n; i++)
                {
                    var ok = Project(Vector3.Lerp(a, b, (float)i / n), out var x, out var y);
                    if (ok && prevOk)
                        for (var d = -(width - 1) / 2; d <= width / 2; d++)
                        {
                            ViewportLabels.Line(image, px + d, py, x + d, y, color);
                            if (width > 1) ViewportLabels.Line(image, px, py + d, x, y + d, color);
                        }
                    (prevOk, px, py) = (ok, x, y);
                }
            }

            foreach (var p in points)
                if (Project(p, out var x, out var y))
                    ViewportLabels.Marker(image, x, y, color);

            foreach (var (at, text) in texts)
                if (Project(at, out var x, out var y) && ViewportLabels.TryPlace(used, text, x + 6, y - 4, textScale, image.Width, image.Height, out var box))
                    ViewportLabels.Text(image, box, text, color, new Rgba32(0, 0, 0), 0.6f, textScale);
        }

        SixLabors.ImageSharp.ImageExtensions.SaveAsPng(image, path);
        result["shapes"] = shapes.Count;
    }
}
