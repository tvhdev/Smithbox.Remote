using StudioCore.Application;
using StudioCore.Editors.Common;
using StudioCore.Editors.MapEditor;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;

namespace StudioCore.Utilities.Remote;

/// <summary>
///     validate: the checks of the Smithbox Map Validator (duplicate EntityIDs, references to non-existent collisions and routes,
///     param references) for the loaded maps, without UI.
/// </summary>
public static partial class RemoteControl
{
    private static readonly (string Param, string Prop)[] ValidateParams =
    {
        ("NpcThinkParam", "ThinkParamID"), ("NpcParam", "NPCParamID"), ("CharaInitParam", "CharaInitID"),
        ("MapMimicryEstablishmentParam", "ChameleonParamID"),
    };

    /// <summary>
    ///     validate [map=&lt;name&gt;] [checks=entity,reference,param] [crossMap=true] [limit=100]: findings per kind (type, part, value, map).
    /// </summary>
    private static IEnumerator Validate(JsonObject args, JsonObject result)
    {
        var view = GetView();
        var project = view.Editor.Project;
        var onlyMap = GetString(args, "map");
        var checks = (GetString(args, "checks") ?? "entity,reference,param").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(c => c.Trim().ToLowerInvariant()).ToHashSet();
        var crossMap = GetBool(args, "crossMap", false);
        var limit = (int)GetFloat(args, "limit", 100);
        var issues = new List<JsonObject>();
        void Add(string type, MsbEntity ent, string map, string value, string prop = null)
        {
            var o = new JsonObject { ["type"] = type, ["part"] = ent.Name, ["map"] = map, ["value"] = value };
            if (prop != null)
                o["property"] = prop;
            issues.Add(o);
        }

        var maps = LoadedMaps(project).Where(m => onlyMap == null || m.Key == onlyMap).ToList();
        if (maps.Count == 0)
            throw new RemoteException(onlyMap != null ? $"Map {onlyMap} is not loaded" : "No map is loaded");

        var globalIds = new Dictionary<int, (string Map, string Name)>();
        var paramsAvailable = false;
        var paramsChecked = 0;

        foreach (var (mapName, container) in maps)
        {
            var ids = crossMap ? globalIds : new Dictionary<int, (string Map, string Name)>();

            foreach (var obj in container.Objects)
            {
                if (obj is not MsbEntity ent)
                    continue;

                if (checks.Contains("entity"))
                {
                    var idProp = PropFinderUtil.FindProperty("EntityID", ent.WrappedObject);
                    if (idProp != null)
                    {
                        var raw = PropFinderUtil.FindPropertyValue(idProp, ent.WrappedObject);
                        var id = raw is int i ? i : raw is uint u ? unchecked((int)u) : 0;
                        if (id > 0)
                        {
                            if (ids.TryGetValue(id, out var first))
                                Add("entityId", ent, mapName, $"{id} (also {first.Map}/{first.Name})");
                            else
                                ids[id] = (mapName, ent.Name);
                        }
                    }
                }

                if (checks.Contains("reference"))
                {
                    foreach (var propName in new[] { "CollisionName", "UnkHitName", "WalkRouteName" })
                    {
                        var prop = PropFinderUtil.FindProperty(propName, ent.WrappedObject);
                        if (prop == null || PropFinderUtil.FindPropertyValue(prop, ent.WrappedObject) is not string target || target.Length == 0)
                            continue;
                        if (container.GetObjectByName(target) == null)
                            Add("reference", ent, mapName, target, propName);
                    }
                }

                if (checks.Contains("param"))
                {
                    foreach (var (paramName, propName) in ValidateParams)
                    {
                        var prop = PropFinderUtil.FindProperty(propName, ent.WrappedObject);
                        if (prop == null)
                            continue;
                        var bank = project.Handler?.ParamData?.PrimaryBank;
                        if (bank == null || !bank.Params.ContainsKey(paramName))
                            continue;
                        paramsAvailable = true;
                        if (!int.TryParse(PropFinderUtil.FindPropertyValue(prop, ent.WrappedObject)?.ToString(), out var pid) || pid == -1)
                            continue;
                        paramsChecked++;
                        if (!bank.Params[paramName].ContainsRow(pid))
                            Add("param", ent, mapName, pid.ToString(), $"{paramName}.{propName}");
                    }
                }
            }

            yield return null;
        }

        result["maps"] = new JsonArray(maps.Select(m => (JsonNode)m.Key).ToArray());
        result["issueCount"] = issues.Count;
        result["byType"] = new JsonObject(issues.GroupBy(i => (string)i["type"]).Select(g => new KeyValuePair<string, JsonNode>(g.Key, g.Count())));
        result["issues"] = new JsonArray(issues.Take(limit).Select(i => (JsonNode)i).ToArray());
        if (checks.Contains("param"))
            result["paramsChecked"] = paramsAvailable ? paramsChecked : null;
        if (checks.Contains("param") && !paramsAvailable)
            result["paramNote"] = "Param bank not loaded or without these params: param references not checked";
    }
}
