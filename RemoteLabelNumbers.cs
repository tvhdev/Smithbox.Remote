using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SoulsFormats;
using StudioCore.Application;
using StudioCore.Editors.Common;
using StudioCore.Editors.MapEditor;
using StudioCore.Editors.Viewport;
using StudioCore.Renderer;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace StudioCore.Utilities.Remote;

/// <summary>
///     screenshot labels=numbers: numbered marks on the visible parts, nearby marks bundled, names in a legend to the right of
///     the image.
/// </summary>
public static partial class RemoteControl
{
    /// <summary>labels=: null (off), "numbers" (true) or "names" (name next to each point)</summary>
    private static string LabelStyle(JsonObject args)
    {
        var v = GetString(args, "labels")?.Trim().ToLowerInvariant();
        return v switch
        {
            null or "" or "false" or "0" => null,
            "true" or "1" or "numbers" => "numbers",
            "names" => "names",
            _ => throw new RemoteException("labels must be numbers, names, true or false"),
        };
    }

    /// <summary>
    ///     Visibility from a camera ray grid (part per grid point, render meshes): a part counts with at least labelMinHits hits,
    ///     anchor = the hit closest to the centroid of its visible area. Parts without triangles of their own (characters) count
    ///     when nothing lies in front of their box centre. Marks closer than labelRadius pixels merge into one.
    /// </summary>
    private static IEnumerator DrawNumberLabels(MapEditorView view, VulkanViewport viewport, JsonObject args, string path, JsonObject result)
    {
        var types = ParseTypes(GetString(args, "labelTypes"), "MapPiece", "Object", "DummyObject", "Enemy", "DummyEnemy", "Player");
        var regex = GetString(args, "labelFilter") is string f ? new Regex(f, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2)) : null;
        var max = (int)GetFloat(args, "labelMax", 200);
        var scale = Math.Clamp((int)GetFloat(args, "labelScale", 1), 1, 4);
        var radius = GetFloat(args, "labelRadius", 22) * scale;
        var minHits = Math.Max(1, (int)GetFloat(args, "labelMinHits", 2));
        var drawFilter = viewport.RenderScene.DrawFilter;
        var selected = new HashSet<Entity>(view.ViewportSelection.GetSelection().OfType<Entity>());

        using var image = SixLabors.ImageSharp.Image.Load<Rgba32>(path);
        var w = image.Width;
        var h = image.Height;
        var sx = (float)w / viewport.Width;
        var sy = (float)h / viewport.Height;

        int gw, gh;
        if (GetString(args, "labelGrid") is string g)
        {
            var p = g.Split('x', 'X');
            gw = int.Parse(p[0], System.Globalization.CultureInfo.InvariantCulture);
            gh = int.Parse(p.Length > 1 ? p[1] : p[0], System.Globalization.CultureInfo.InvariantCulture);
        }
        else
        {
            gw = Math.Max(16, w / 5);
            gh = Math.Max(9, h / 5);
        }
        if (gw < 4 || gh < 4 || (long)gw * gh > 1_000_000)
            throw new RemoteException("labelGrid must be between 4x4 and 1,000,000 cells");

        bool Shown(Entity ent, string type) =>
            ent.EditorVisible && (!TypeFilters.TryGetValue(type, out var tf) || drawFilter.HasFlag(tf));

        bool Wanted(Entity ent, string type) =>
            types.Contains(type) && Shown(ent, type) && (regex == null || regex.IsMatch(ent.Name ?? ""));

        // Occluders: every drawn part with triangles, labelled or not
        var occluderTypes = new HashSet<string>(types, StringComparer.OrdinalIgnoreCase) { "MapPiece", "Object", "DummyObject" };
        var scene = new MeshScene(view, null, occluderTypes);
        Func<MeshItem, bool> skip = it => !Shown(it.Ent, it.Type);

        var cam = viewport.ViewportCamera.CameraTransform;
        var eye = cam.Position;
        var fwd = Vector3.Normalize(Vector3.Transform(Vector3.UnitZ, cam.RotationMatrix));
        var right = RightOf(fwd);
        var up = Vector3.Normalize(Vector3.Cross(fwd, right));
        var tanY = MathF.Tan(CFG.Current.Viewport.Viewport_Camera_FOV * MathF.PI / 360f);
        var aspect = (float)viewport.Width / viewport.Height;

        // Only parts whose world box touches the view frustum take part in the rays (otherwise every ray tests every part of the map)
        var tanX = tanY * aspect * 1.05f;
        var planes = new[]
        {
            fwd, Vector3.Cross(up, fwd - right * tanX), Vector3.Cross(up, fwd + right * tanX),
            Vector3.Cross(right, fwd + up * tanY * 1.05f), Vector3.Cross(right, fwd - up * tanY * 1.05f),
        }.Select(n => Vector3.Dot(n, fwd) < 0 ? -n : n).ToArray();
        var allItems = scene.Items.ToList();
        scene.Items.RemoveAll(it =>
        {
            var corners = new[] { it.WMin, it.WMax }.SelectMany(a => new[] { it.WMin, it.WMax }.SelectMany(b => new[] { it.WMin, it.WMax }
                .Select(c => new Vector3(a.X, b.Y, c.Z)))).ToArray();
            return planes.Any(n => corners.All(c => Vector3.Dot(n, c - eye) < 0));
        });

        var hits = new Dictionary<Entity, List<(float X, float Y, float D)>>();
        var slice = new Slicer();
        for (var j = 0; j < gh; j++)
        {
            if (slice.Due)
            {
                slice.Before();
                yield return null;
                slice.After();
            }

            for (var i = 0; i < gw; i++)
            {
                var nx = (i + 0.5f) / gw;
                var ny = (j + 0.5f) / gh;
                var dir = Vector3.Normalize(fwd + right * ((nx * 2 - 1) * tanY * aspect) + up * ((1 - ny * 2) * tanY));
                if (!scene.RayCast(eye, dir, 2000, skip, false, out var mh))
                    continue;
                var ent = mh.Item.Ent;
                if (!Wanted(ent, mh.Item.Type))
                    continue;
                var sc = viewport.WorldToScreen(mh.Point, out var front);
                if (!front || sc.X < 0 || sc.Y < 0 || sc.X >= viewport.Width || sc.Y >= viewport.Height)
                    continue;
                if (!hits.TryGetValue(ent, out var list))
                    hits[ent] = list = new List<(float, float, float)>();
                list.Add((sc.X * sx, sc.Y * sy, mh.Distance));
            }
        }

        var parts = new List<(Entity Ent, string Type, float X, float Y, int Hits, float Dist)>();
        var inView = 0;
        foreach (var (ent, list) in hits)
        {
            inView++;
            if (list.Count < minHits)
                continue;
            var mx = list.Average(q => q.X);
            var my = list.Average(q => q.Y);
            var best = list.OrderBy(q => (q.X - mx) * (q.X - mx) + (q.Y - my) * (q.Y - my)).First();
            parts.Add((ent, PartTypeName(ent), best.X, best.Y, list.Count, best.D));
        }

        // Parts without triangles of their own (characters, unreadable models): box centre, visible when nothing lies in front
        var itemOf = allItems.ToDictionary(it => (Entity)it.Ent);
        foreach (var (_, container) in LoadedMaps(view.Editor.Project))
        {
            foreach (var ent in container.Objects.OfType<MsbEntity>())
            {
                var type = PartTypeName(ent);
                if (ent.WrappedObject is not IMsbPart || hits.ContainsKey(ent) || !Wanted(ent, type))
                    continue;
                var world = ent.RenderSceneMesh != null && TryLocalBounds(ent, out _)
                    ? (ent.RenderSceneMesh.GetBounds().Min + ent.RenderSceneMesh.GetBounds().Max) / 2
                    : ent.GetRootLocalTransform().Position;
                var sc = viewport.WorldToScreen(world, out var front);
                if (!front || sc.X < 0 || sc.Y < 0 || sc.X >= viewport.Width || sc.Y >= viewport.Height)
                    continue;
                inView++;
                if (itemOf.TryGetValue(ent, out var item) && scene.TreeOf(item) != null)
                    continue;   // has triangles, but no grid ray hits them: hidden
                var d = Vector3.Distance(eye, world);
                if (d < 1e-3f || scene.RayCast(eye, world - eye, d - 0.05f, skip, false, out _))
                    continue;
                parts.Add((ent, type, sc.X * sx, sc.Y * sy, minHits, d));
            }
        }

        // Selected first, then the largest visible areas
        parts = parts.OrderBy(q => selected.Contains(q.Ent) ? 0 : 1).ThenByDescending(q => q.Hits).ThenBy(q => q.Dist).Take(max).ToList();

        // Marks must not touch: distance at least two disc radii (three-digit numbers from 100 marks on: 12 px)
        radius = Math.Max(radius, (parts.Count >= 100 ? 26 : 20) * scale);
        var clusters = new List<(float X, float Y, List<int> Members)>();
        for (var k = 0; k < parts.Count; k++)
        {
            var c = clusters.FindIndex(cl => (cl.X - parts[k].X) * (cl.X - parts[k].X) + (cl.Y - parts[k].Y) * (cl.Y - parts[k].Y) < radius * radius);
            if (c >= 0)
                clusters[c].Members.Add(k);
            else
                clusters.Add((parts[k].X, parts[k].Y, new List<int> { k }));
        }
        clusters = clusters.OrderBy(c => c.X).ThenBy(c => c.Y).ToList();

        // Legend: "  7 name" followed by the other names of the bundle; * = selected
        var lines = new List<(string Text, bool Head, bool Sel)>();
        var labels = new JsonArray();
        for (var n = 0; n < clusters.Count; n++)
        {
            var members = clusters[n].Members.OrderBy(k => parts[k].Ent.Name, StringComparer.OrdinalIgnoreCase).ToList();
            for (var m = 0; m < members.Count; m++)
            {
                var q = parts[members[m]];
                var sel = selected.Contains(q.Ent);
                var name = (q.Ent.Name ?? "?") + (sel ? " *" : "");
                lines.Add((m == 0 ? $"{n + 1,3} {name}" : $"    {name}", m == 0, sel));
                labels.Add(new JsonObject
                {
                    ["number"] = n + 1, ["name"] = q.Ent.Name, ["type"] = q.Type, ["map"] = (q.Ent as MsbEntity)?.MapID,
                    ["x"] = (int)q.X, ["y"] = (int)q.Y, ["pixels"] = q.Hits, ["distance"] = Round(q.Dist), ["selected"] = sel,
                });
            }
        }

        var lh = ViewportLabels.Measure("0", 0, 0, scale).H;
        var perCol = Math.Max(1, (h - 8) / lh);
        var ncol = lines.Count == 0 ? 0 : (lines.Count + perCol - 1) / perCol;
        var cw = lines.Count == 0 ? 0 : lines.Max(l => ViewportLabels.Measure(l.Text, 0, 0, scale).W) + 12;
        using var outImage = new Image<Rgba32>(w + cw * ncol, h, new Rgba32(20, 20, 20));
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                outImage[x, y] = image[x, y];

        for (var n = 0; n < clusters.Count; n++)
        {
            var (x, y, members) = clusters[n];
            var t = (n + 1).ToString();
            var r = (t.Length == 1 ? 7 : t.Length == 2 ? 9 : 12) * scale;
            var fill = members.Count == 1 ? new Rgba32(255, 230, 0) : new Rgba32(255, 140, 0);
            ViewportLabels.Disc(outImage, (int)x, (int)y, r, fill);
            var box = ViewportLabels.Measure(t, 0, 0, scale);
            ViewportLabels.Text(outImage, box with { X = (int)x - box.W / 2, Y = (int)y - box.H / 2 }, t, new Rgba32(0, 0, 0), fill, 0f, scale);
        }

        for (var k = 0; k < lines.Count; k++)
        {
            var (col, row) = (k / perCol, k % perCol);
            var (text, head, sel) = lines[k];
            var box = ViewportLabels.Measure(text, w + 6 + col * cw, 4 + row * lh, scale);
            var fg = sel ? new Rgba32(120, 230, 255) : head ? new Rgba32(255, 230, 0) : new Rgba32(200, 200, 200);
            ViewportLabels.Text(outImage, box, text, fg, new Rgba32(20, 20, 20), 0f, scale);
        }

        outImage.SaveAsPng(path);
        result["labelStyle"] = "numbers";
        result["labels"] = labels;
        result["labelsMarks"] = clusters.Count;
        result["labelsInView"] = inView;
        result["labelsHidden"] = inView - parts.Count;
        result["labelGrid"] = $"{gw}x{gh}";
        result["imageSize"] = new JsonArray(outImage.Width, outImage.Height);
        result["labelNote"] = "numbers on the visible area (ray grid labelGrid, at least labelMinHits hits); yellow = one part, orange = bundle " +
                              "(marks closer than labelRadius px); legend to the right from x = captured width (size), * = selected; labels=names: name next to each point";
    }
}
