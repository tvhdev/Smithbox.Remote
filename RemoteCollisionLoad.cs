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

        var dir = RequireString(args, "dir");
        if (!Directory.Exists(dir))
            throw new RemoteException($"dir not found: {dir}");

        // kollwacht --coldir <folder> writes <folder>/nachher and <folder>/vorher: without own files, nachher is used
        if (Directory.GetFiles(dir, "*.txt").Length == 0 && Directory.Exists(Path.Combine(dir, "nachher")))
            dir = Path.Combine(dir, "nachher");

        string[] names = null;
        var namesFile = Path.Combine(dir, "teile.json");
        if (File.Exists(namesFile))
        {
            var doc = JsonNode.Parse(File.ReadAllText(namesFile));
            var arr = doc as JsonArray ?? (doc as JsonObject)?["teile"] as JsonArray;
            names = arr?.Select(x => x?.ToString()).ToArray();
        }

        var set = new FirstPersonCollisionSet();
        var files = new JsonArray();
        var watch = Stopwatch.StartNew();
        long total = 0;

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

            total += count;
            files.Add(new JsonObject { ["file"] = stem, ["triangles"] = count, ["meshes"] = groups.Count });
        }

        if (set.Meshes.Count == 0)
            throw new RemoteException($"no triangles in {dir} (*.txt with 9 numbers per row)");

        CollisionOverride = set;
        CollisionOverrideSource = dir;
        ApplyCollisionOverride(world);

        result["source"] = dir;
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
