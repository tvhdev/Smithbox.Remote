using SoulsFormats;
using StudioCore.Editors.Common;
using StudioCore.Editors.MapEditor;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace StudioCore.Utilities.Remote;

/// <summary>
///     mesh-export: the world-space triangles (render meshes and/or collision) in a box, as a NumPy .npz for your own analysis.
/// </summary>
public static partial class RemoteControl
{
    /// <summary>
    ///     mesh-export min=x,y,z max=x,y,z [target=mesh|collision|both] [parts=&lt;regex&gt;] [colParts=&lt;regex&gt;] [skip=&lt;regex&gt;]
    ///     [types=MapPiece,Object] [map=] [winding=out|raw] [maxTris=3000000] [out=&lt;file.npz&gt;]
    /// </summary>
    private static IEnumerator MeshExport(JsonObject args, JsonObject result)
    {
        var view = GetView();
        var lo = GetVector(args, "min") ?? throw new RemoteException("min=x,y,z and max=x,y,z are required");
        var hi = GetVector(args, "max") ?? throw new RemoteException("min=x,y,z and max=x,y,z are required");
        var boxMin = Vector3.Min(lo, hi);
        var boxMax = Vector3.Max(lo, hi);
        var target = (GetString(args, "target") ?? "both").ToLowerInvariant();
        if (target is not ("mesh" or "collision" or "both"))
            throw new RemoteException("target must be mesh, collision or both");
        var winding = (GetString(args, "winding") ?? "out").ToLowerInvariant();
        if (winding is not ("out" or "raw"))
            throw new RemoteException("winding must be out or raw");
        var partsRx = GetString(args, "parts") is string pr ? new Regex(pr, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2)) : null;
        var colRx = GetString(args, "colParts") is string cr ? new Regex(cr, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2)) : null;
        var skipRx = GetString(args, "skip") is string sr ? new Regex(sr, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2)) : null;
        var maxTris = (int)GetFloat(args, "maxTris", 3_000_000);
        var onlyMap = Has(args, "map") ? RequireLoadedMap(view, GetString(args, "map")).Name : null;
        var outFile = GetString(args, "out") ?? Path.Combine(Path.GetTempPath(), $"sbremote_mesh_{DateTime.Now:yyyyMMdd-HHmmss-fff}.npz");

        var arrays = new List<(string Name, byte[] Npy)>();
        var slice = new Slicer();
        result["box"] = new JsonObject { ["min"] = ToJson(boxMin), ["max"] = ToJson(boxMax) };

        if (target != "collision")
        {
            var types = ParseTypes(GetString(args, "types"), "MapPiece", "Object", "DummyObject");
            var scene = new MeshScene(view, onlyMap, types);
            var tris = new List<float>();
            var triPart = new List<int>();
            var names = new List<string>();
            var maps = new List<string>();
            var ptypes = new List<string>();
            var models = new List<string>();
            var missing = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            var truncated = false;

            foreach (var it in scene.Items)
            {
                if (truncated)
                    break;
                if (!FirstPersonTriangleTree.BoxBox(boxMin, boxMax, it.WMin, it.WMax))
                    continue;
                var name = (it.Ent.WrappedObject as IMsbPart)?.Name ?? "";
                if (partsRx != null && !partsRx.IsMatch(name) || skipRx != null && skipRx.IsMatch(name))
                    continue;

                if (slice.Due)
                {
                    slice.Before();
                    yield return null;
                    slice.After();
                }

                var tree = scene.TreeOf(it);
                if (tree == null)
                {
                    missing.Add(it.Model ?? "");
                    continue;
                }

                var swap = winding == "out" && it.World.GetDeterminant() >= 0;
                var c = tree.Corners;
                var index = -1;
                for (var t = 0; t + 2 < c.Length; t += 3)
                {
                    var a = Vector3.Transform(c[t], it.World);
                    var b = Vector3.Transform(c[t + 1], it.World);
                    var d = Vector3.Transform(c[t + 2], it.World);
                    if (!FirstPersonTriangleTree.BoxBox(boxMin, boxMax, Vector3.Min(a, Vector3.Min(b, d)), Vector3.Max(a, Vector3.Max(b, d))))
                        continue;
                    if (triPart.Count >= maxTris)
                    {
                        truncated = true;
                        break;
                    }
                    if (index < 0)
                    {
                        index = names.Count;
                        names.Add(name);
                        maps.Add(it.Map);
                        ptypes.Add(it.Type);
                        models.Add(it.Model ?? "");
                    }
                    if (swap)
                        (b, d) = (d, b);
                    tris.AddRange(new[] { a.X, a.Y, a.Z, b.X, b.Y, b.Z, d.X, d.Y, d.Z });
                    triPart.Add(index);
                }
            }

            // Parts whose model is not in the project (no bounds, so MeshScene leaves them out), by position in the box
            var inScene = scene.Items.Select(i => i.Ent).ToHashSet();
            var noModel = new JsonArray();
            foreach (var (map, container) in LoadedMaps(view.Editor.Project))
            {
                if (onlyMap != null && map != onlyMap)
                    continue;
                foreach (var ent in container.Objects.OfType<MsbEntity>())
                {
                    if (ent.WrappedObject is not IMsbPart mp || inScene.Contains(ent) || !ent.EditorVisible || !types.Contains(PartTypeName(ent)))
                        continue;
                    var pos = ent.GetWorldMatrix().Translation;
                    if (pos.X < boxMin.X || pos.Y < boxMin.Y || pos.Z < boxMin.Z || pos.X > boxMax.X || pos.Y > boxMax.Y || pos.Z > boxMax.Z)
                        continue;
                    if (partsRx != null && !partsRx.IsMatch(mp.Name ?? "") || skipRx != null && skipRx.IsMatch(mp.Name ?? ""))
                        continue;
                    noModel.Add(new JsonObject { ["name"] = mp.Name, ["model"] = mp.ModelName, ["map"] = map });
                }
            }

            arrays.Add(("mesh_T", NpyF4(tris, triPart.Count, 3, 3)));
            arrays.Add(("mesh_part", NpyI4(triPart)));
            arrays.Add(("mesh_names", NpyU(names)));
            arrays.Add(("mesh_maps", NpyU(maps)));
            arrays.Add(("mesh_types", NpyU(ptypes)));
            arrays.Add(("mesh_models", NpyU(models)));
            result["mesh"] = new JsonObject
            {
                ["triangles"] = triPart.Count, ["parts"] = names.Count, ["truncated"] = truncated,
                ["missingModels"] = new JsonArray(missing.Select(m => (JsonNode)m).ToArray()), ["noModel"] = noModel,
            };
        }

        if (target != "mesh")
        {
            var collision = EnsureCollision(view, 300);
            while (collision.MoveNext())
                yield return null;
            var set = view.FirstPersonCollision.Current;

            var tris = new List<float>();
            var triMesh = new List<int>();
            var triMat = new List<int>();
            var meshIndex = new Dictionary<FirstPersonMesh, int>();
            var meshes = new List<FirstPersonMesh>();
            var truncated = false;

            set.Overlap(boxMin, boxMax, (mesh, t, a, b, d) =>
            {
                if (truncated || onlyMap != null && mesh.MapId != onlyMap)
                    return;
                if (!meshIndex.TryGetValue(mesh, out var mi))
                {
                    var keep = (colRx == null || colRx.IsMatch(mesh.PartName ?? "")) && (skipRx == null || !skipRx.IsMatch(mesh.PartName ?? ""));
                    mi = keep ? meshes.Count : -1;
                    meshIndex[mesh] = mi;
                    if (keep)
                        meshes.Add(mesh);
                }
                if (mi < 0)
                    return;
                if (triMesh.Count >= maxTris)
                {
                    truncated = true;
                    return;
                }
                tris.AddRange(new[] { a.X, a.Y, a.Z, b.X, b.Y, b.Z, d.X, d.Y, d.Z });
                triMesh.Add(mi);
                triMat.Add(unchecked((int)mesh.Tree.Material(t)));
            });

            arrays.Add(("col_T", NpyF4(tris, triMesh.Count, 3, 3)));
            arrays.Add(("col_mesh", NpyI4(triMesh)));
            arrays.Add(("col_material", NpyI4(triMat)));
            arrays.Add(("col_mesh_part", NpyU(meshes.Select(m => m.PartName ?? "").ToList())));
            arrays.Add(("col_mesh_map", NpyU(meshes.Select(m => m.MapId ?? "").ToList())));
            arrays.Add(("col_mesh_source", NpyU(meshes.Select(m => m.Source ?? "").ToList())));
            arrays.Add(("col_mesh_kind", NpyU(meshes.Select(m => m.Kind.ToString()).ToList())));
            result["collision"] = new JsonObject
            {
                ["triangles"] = triMesh.Count, ["meshes"] = meshes.Count, ["truncated"] = truncated,
                ["overridden"] = CollisionOverride != null,
            };
        }

        var dir = Path.GetDirectoryName(outFile);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        using (var fs = File.Create(outFile))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            foreach (var (name, npy) in arrays)
            {
                using var s = zip.CreateEntry(name + ".npy", CompressionLevel.Fastest).Open();
                s.Write(npy);
            }
        }

        result["out"] = outFile;
        result["arrays"] = new JsonArray(arrays.Select(a => (JsonNode)a.Name).ToArray());
        result["note"] = "np.load(out): *_T float32 (n,3,3) in world space, x, y up, z; mesh_part indexes mesh_names/maps/types/models, col_mesh indexes col_mesh_*; " +
                         "selection: triangles whose bounds overlap the box (degenerate triangles are left out); render: only parts visible in the editor (see filter); " +
                         "noModel: parts placed in the box whose model is not in the project (no triangles); " +
                         "winding=out: render normal (cross of b-a, c-a) points outward, raw: FLVER winding (inward); " +
                         "collision is always as in the Havok file, col_material = Havok material code; a collision-load state applies when set (overridden)";
    }

    private static byte[] NpyHeader(string descr, string shape, int dataBytes)
    {
        var dict = $"{{'descr': '{descr}', 'fortran_order': False, 'shape': {shape}, }}";
        var total = 10 + dict.Length + 1;
        var pad = (64 - total % 64) % 64;
        var header = dict + new string(' ', pad) + "\n";
        var ms = new MemoryStream(10 + header.Length + dataBytes);
        ms.Write(new byte[] { 0x93, (byte)'N', (byte)'U', (byte)'M', (byte)'P', (byte)'Y', 1, 0 });
        ms.Write(BitConverter.GetBytes((ushort)header.Length));
        ms.Write(Encoding.ASCII.GetBytes(header));
        return ms.ToArray();
    }

    private static byte[] NpyF4(List<float> data, int n, int a, int b)
    {
        var h = NpyHeader("<f4", $"({n}, {a}, {b})", data.Count * 4);
        var outBytes = new byte[h.Length + data.Count * 4];
        h.CopyTo(outBytes, 0);
        Buffer.BlockCopy(data.ToArray(), 0, outBytes, h.Length, data.Count * 4);
        return outBytes;
    }

    private static byte[] NpyI4(List<int> data)
    {
        var h = NpyHeader("<i4", $"({data.Count},)", data.Count * 4);
        var outBytes = new byte[h.Length + data.Count * 4];
        h.CopyTo(outBytes, 0);
        Buffer.BlockCopy(data.ToArray(), 0, outBytes, h.Length, data.Count * 4);
        return outBytes;
    }

    private static byte[] NpyU(List<string> data)
    {
        var width = Math.Max(1, data.Count == 0 ? 1 : data.Max(s => s.EnumerateRunes().Count()));
        var h = NpyHeader($"<U{width}", $"({data.Count},)", data.Count * width * 4);
        var outBytes = new byte[h.Length + data.Count * width * 4];
        h.CopyTo(outBytes, 0);
        var utf32 = new UTF32Encoding(false, false);
        for (var i = 0; i < data.Count; i++)
            utf32.GetBytes(data[i]).CopyTo(outBytes, h.Length + i * width * 4);
        return outBytes;
    }
}
