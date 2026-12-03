using System.Collections;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace StudioCore.Utilities.Remote;

public static partial class RemoteControl
{
    /// <summary>
    ///     model-reload [model=&lt;regex&gt;]: forgets the FLVER triangles cached by the remote control (rays, view-parts, overlap, surface-gap,
    ///     place-on hit=mesh ...), so a replaced FLVER is read again. The image in the window is not affected.
    /// </summary>
    private static IEnumerator ModelReload(JsonObject args, JsonObject result)
    {
        var rx = GetString(args, "model") is string m ? Rx(m) : null;
        bool Hit(string key) => rx == null || rx.IsMatch(key.Split('/').Last().Replace("+t", ""));

        var trees = MeshTrees.Keys.Where(Hit).ToList();
        foreach (var k in trees)
            MeshTrees.Remove(k);
        var models = ModelCache.Keys.Where(Hit).ToList();
        foreach (var k in models)
            ModelCache.Remove(k);

        result["meshTrees"] = new JsonArray(trees.Select(k => (JsonNode)k).ToArray());
        result["modelCache"] = new JsonArray(models.Select(k => (JsonNode)k).ToArray());
        result["note"] = "Only the caches of the remote control; renderer resources are not reloaded (whether map-unload/map-load is enough for the image is unchecked; restarting Smithbox is)";
        yield break;
    }
}
