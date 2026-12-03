using StudioCore.Editors.MapEditor;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text.Json.Nodes;

namespace StudioCore.Utilities.Remote;

/// <summary>
///     collision-load: replaces the collision that capsule-path, floor, ray, los, rays, free-spot, profile, scatter and
///     place-on compute against with a triangle list from text files (simulation of the build, e.g. kollwacht --coldir). This way the
///     commands see collision that only exists in the build (new passages, delivery lists, proxies).
/// </summary>
public static partial class RemoteControl
{
    private static FirstPersonCollisionSet CollisionOverride;
    private static string CollisionOverrideSource;

    private static readonly FieldInfo CurrentField =
        typeof(FirstPersonCollisionWorld).GetField("<Current>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);

    /// <summary>Sets the loaded collision as the current one (needed after every rebuild of the world); throws if the field is missing</summary>
    private static void ApplyCollisionOverride(FirstPersonCollisionWorld world)
    {
        if (CurrentField == null)
            throw new RemoteException("collision-load: backing field of FirstPersonCollisionWorld.Current not found (Smithbox changed)");
        CurrentField.SetValue(world, CollisionOverride);
    }

    /// <summary>
    ///     collision-load dir=&lt;folder&gt; [maxDist=0] | collision-load clear=true. Reads &lt;dir&gt;/*.txt: one triangle per line in
    ///     world coordinates (9 numbers, optionally as 10th the part number in teile.json, format {"teile":[...]} or [...]; -1 = no part). One mesh per file and part.
    ///     objects=true|&lt;regex model&gt; adds the objects of the loaded maps as boxes, boxes=&lt;file|[...]&gt; axis-aligned boxes; without dir= they are added to the current collision.
    /// </summary>
    private static IEnumerator CollisionLoad(JsonObject args, JsonObject result)
    {
        var view = GetView();
        var world = view.FirstPersonCollision;

        if (GetBool(args, "clear", false))
        {
            CollisionOverride = null;
            CollisionOverrideSource = null;
            world?.OnMapChanged("");
            result["source"] = "maps";
            result["note"] = "The collision of the maps is rebuilt on the next command.";
            yield break;
        }

        var dir = GetString(args, "dir");
        var objectsArg = GetString(args, "objects");
        var boxesArg = args["boxes"];
        if (dir == null && objectsArg == null && boxesArg == null)
            throw new RemoteException("Missing argument 'dir' (or objects=/boxes=)");
        if (dir != null && !Directory.Exists(dir))
            throw new RemoteException($"dir not found: {dir}");

        // kollwacht --coldir <folder> writes <folder>/nachher and <folder>/vorher: without own files, nachher is used
        if (dir != null && Directory.GetFiles(dir, "*.txt").Length == 0 && Directory.Exists(Path.Combine(dir, "nachher")))
            dir = Path.Combine(dir, "nachher");

        var set = new FirstPersonCollisionSet();
        var files = new JsonArray();
        var watch = Stopwatch.StartNew();
        long total = 0;
        string source;

        if (dir == null)
        {
            // without dir=: the current collision (maps or an already loaded folder) plus objects/boxes; boxes added earlier are dropped
            var ec = EnsureCollision(view, 300);
            while (ec.MoveNext())
                yield return null;
            foreach (var m in world.Current.Meshes.Where(m => m.Source == null || !m.Source.StartsWith("boxes:", StringComparison.Ordinal)))
            {
                set.Add(m);
                total += m.Tree?.TriangleCount ?? 0;
            }
            source = (CollisionOverrideSource ?? "maps").Split(" + ")[0];
        }
        else
        {
            foreach (var y in LoadColdir(dir, set, files, n => total += n))
                yield return y;
            source = dir;
        }

        // Objects as boxes (model box with the part's rotation), boxes= as axis-aligned boxes
        var boxes = new List<(string Name, Vector3[] Corners)>();
        if (objectsArg != null)
        {
            var modelRx = objectsArg is "true" or "1" ? null : Rx(objectsArg);
            var skipRx = GetString(args, "objectsSkip") is string sk ? Rx(sk) : null;
            var minHeight = GetFloat(args, "objectsMinHeight", 0);
            // Objects with their own collision (asset meshes of the map collision) get no box without objectsAll=true
            var withCollision = GetBool(args, "objectsAll", false) ? new HashSet<string>()
                : set.Meshes.Where(m => m.Kind == FirstPersonMeshKind.Asset && m.PartName != null).Select(m => m.PartName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var skippedWithCollision = 0;
            var scene = new MeshScene(view, null, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Object" });
            foreach (var it in scene.Items)
            {
                if (modelRx != null && !modelRx.IsMatch(it.Model ?? ""))
                    continue;
                if (skipRx != null && (skipRx.IsMatch(it.Ent.Name ?? "") || skipRx.IsMatch(it.Model ?? "")))
                    continue;
                if (it.WMax.Y - it.WMin.Y < minHeight)
                    continue;
                if (withCollision.Contains(it.Ent.Name ?? ""))
                {
                    skippedWithCollision++;
                    continue;
                }
                var (lo, hi) = (it.LMin, it.LMax);
                boxes.Add(("OBJ_" + it.Ent.Name, new[]
                {
                    new Vector3(lo.X, lo.Y, lo.Z), new Vector3(hi.X, lo.Y, lo.Z), new Vector3(hi.X, lo.Y, hi.Z), new Vector3(lo.X, lo.Y, hi.Z),
                    new Vector3(lo.X, hi.Y, lo.Z), new Vector3(hi.X, hi.Y, lo.Z), new Vector3(hi.X, hi.Y, hi.Z), new Vector3(lo.X, hi.Y, hi.Z),
                }.Select(c => Vector3.Transform(c, it.World)).ToArray()));
            }

            result["objectsWithCollision"] = skippedWithCollision;
        }

        if (boxesArg != null)
        {
            var doc = boxesArg is JsonValue bv && bv.TryGetValue<string>(out var bt)
                ? JsonNode.Parse(bt.TrimStart().StartsWith('[') || bt.TrimStart().StartsWith('{') ? bt : File.ReadAllText(bt))
                : boxesArg;
            var k = 0;
            foreach (var b in doc as JsonArray ?? throw new RemoteException("boxes must be a list of {name, min, max}"))
            {
                var lo = Vec3(b["min"]);
                var hi = Vec3(b["max"]);
                (lo, hi) = (Vector3.Min(lo, hi), Vector3.Max(lo, hi));
                boxes.Add(("BOX_" + (b["name"]?.ToString() ?? $"#{k}"), new[]
                {
                    new Vector3(lo.X, lo.Y, lo.Z), new Vector3(hi.X, lo.Y, lo.Z), new Vector3(hi.X, lo.Y, hi.Z), new Vector3(lo.X, lo.Y, hi.Z),
                    new Vector3(lo.X, hi.Y, lo.Z), new Vector3(hi.X, hi.Y, lo.Z), new Vector3(hi.X, hi.Y, hi.Z), new Vector3(lo.X, hi.Y, hi.Z),
                }));
                k++;
            }
        }

        foreach (var (name, c) in boxes)
        {
            var tris = new List<Vector3>(36);
            foreach (var q in new[] { (0, 1, 2, 3), (4, 7, 6, 5), (0, 4, 5, 1), (1, 5, 6, 2), (2, 6, 7, 3), (3, 7, 4, 0) })
                tris.AddRange(new[] { c[q.Item1], c[q.Item2], c[q.Item3], c[q.Item1], c[q.Item3], c[q.Item4] });
            set.Add(new FirstPersonMesh
            {
                Kind = FirstPersonMeshKind.Map, MapId = "boxes", PartName = name, Source = "boxes:" + name, World = Matrix4x4.Identity,
                Tree = new FirstPersonTriangleTree(tris),
            });
            total += 12;
        }

        if (boxes.Count > 0)
            result["boxes"] = new JsonObject { ["count"] = boxes.Count, ["names"] = new JsonArray(boxes.Take(50).Select(b => (JsonNode)b.Name).ToArray()) };

        if (set.Meshes.Count == 0)
            throw new RemoteException($"no triangles in {dir} (*.txt with 9 numbers per row)");

        CollisionOverride = set;
        CollisionOverrideSource = boxes.Count > 0 ? source + " + boxes" : source;
        ApplyCollisionOverride(world);

        result["source"] = CollisionOverrideSource;
        result["triangles"] = total;
        result["meshes"] = set.Meshes.Count;
        result["files"] = files;
        result["ms"] = watch.ElapsedMilliseconds;
        if (set.GetBounds(out var min, out var max))
        {
            result["min"] = ToJson(min);
            result["max"] = ToJson(max);
        }

        result["note"] = "capsule-path, floor, ray, los, rays, free-spot, profile, scatter, place-on now compute against this collision; " +
                         "collision-load clear=true returns to the collision of the maps";
    }

    /// <summary>Reads the *.txt of a collision folder (one mesh per file and part) into set</summary>
    private static IEnumerable<object> LoadColdir(string dir, FirstPersonCollisionSet set, JsonArray files, Action<long> added)
    {
        string[] names = null;
        var namesFile = Path.Combine(dir, "teile.json");
        if (File.Exists(namesFile))
        {
            var doc = JsonNode.Parse(File.ReadAllText(namesFile));
            var arr = doc as JsonArray ?? (doc as JsonObject)?["teile"] as JsonArray;
            names = arr?.Select(x => x?.ToString()).ToArray();
        }

        foreach (var path in Directory.GetFiles(dir, "*.txt").OrderBy(p => p, StringComparer.Ordinal))
        {
            var stem = Path.GetFileNameWithoutExtension(path);
            var groups = new Dictionary<int, List<Vector3>>();
            var slice = new Slicer();
            var buf = new float[10];

            foreach (var line in File.ReadLines(path))
            {
                var n = ParseRow(line, buf);
                if (n < 9)
                    continue;

                var idx = n >= 10 ? (int)buf[9] : -1;
                if (!groups.TryGetValue(idx, out var tris))
                    groups[idx] = tris = new List<Vector3>();
                for (var k = 0; k < 9; k += 3)
                    tris.Add(new Vector3(buf[k], buf[k + 1], buf[k + 2]));

                if (slice.Due)
                {
                    slice.Before();
                    yield return null;
                    slice.After();
                }
            }

            var count = 0;
            foreach (var (idx, tris) in groups.OrderBy(g => g.Key))
            {
                var part = idx >= 0 && names != null && idx < names.Length ? names[idx] : idx >= 0 ? $"{stem}#{idx}" : stem;
                set.Add(new FirstPersonMesh
                {
                    Kind = FirstPersonMeshKind.Map, MapId = "coldir", PartName = part, Source = "coldir:" + stem, World = Matrix4x4.Identity,
                    Tree = new FirstPersonTriangleTree(tris),
                });
                count += tris.Count / 3;
                yield return null;
            }

            added(count);
            files.Add(new JsonObject { ["file"] = stem, ["triangles"] = count, ["meshes"] = groups.Count });
        }
    }

    private static int ParseRow(string line, float[] into)
    {
        var n = 0;
        var span = line.AsSpan();
        while (n < into.Length)
        {
            span = span.TrimStart(" \t,;");
            if (span.IsEmpty)
                break;
            var end = 0;
            while (end < span.Length && span[end] is not (' ' or '\t' or ',' or ';'))
                end++;
            if (!float.TryParse(span[..end], NumberStyles.Float, CultureInfo.InvariantCulture, out into[n]))
                return 0;
            n++;
            span = span[end..];
        }

        return n;
    }
}
