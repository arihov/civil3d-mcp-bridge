using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.Civil.ApplicationServices;
using Autodesk.Civil.DatabaseServices;
using CivilAssembly = Autodesk.Civil.DatabaseServices.Assembly;

namespace Civil3DMcpBridge.Tools;

/// <summary>
/// Corridor transition (parameter-by-station) tools plus the inspection
/// helpers needed to author them safely: region target mapping and
/// assembly parameter dumps. Write path follows the Civil 3D 2024+
/// CorridorTransitionSet API (Baseline.getTransitions/SetTransitions).
/// </summary>
internal static class CorridorTransitionTools
{
    public static void Register()
    {
        ToolRegistry.Register("civil3d_list_corridor_transitions", ListCorridorTransitions);
        ToolRegistry.Register("civil3d_get_region_targets", GetRegionTargets);
        ToolRegistry.Register("civil3d_get_assembly_parameters", GetAssemblyParameters);
        ToolRegistry.Register("civil3d_add_corridor_transition_set", AddCorridorTransitionSet);
        ToolRegistry.Register("civil3d_clear_region_target", ClearRegionTarget);
    }

    // ------------------------------------------------------------------
    // civil3d_list_corridor_transitions
    // { "name": "<corridor>" }
    // ------------------------------------------------------------------
    private static object ListCorridorTransitions(JsonElement args)
    {
        var name = args.GetRequiredString("name");
        var (doc, civDoc) = DrawingContext.RequireActive();
        using var docLock = doc.LockDocument();
        using var tr = doc.Database.TransactionManager.StartTransaction();

        var corridorId = Helpers.FindCorridorId(tr, civDoc, name)
            ?? throw new ToolException($"corridor '{name}' not found");
        var corridor = (Corridor)tr.GetObject(corridorId, OpenMode.ForRead);

        var baselines = new List<object>();
        for (var bi = 0; bi < corridor.Baselines.Count; bi++)
        {
            var baseline = corridor.Baselines[bi];
            List<CorridorTransitionSet> sets;
            try { sets = baseline.getTransitions(); }
            catch (Exception ex)
            {
                baselines.Add(new { index = bi, name = baseline.Name, error = ex.Message });
                continue;
            }

            var setDump = new List<object>();
            foreach (var set in sets)
            {
                var transitions = new List<object>();
                // Enumerate whatever the set exposes as a sequence of transitions.
                foreach (var item in EnumerateItems(set))
                {
                    transitions.Add(new
                    {
                        parameter = GetStringProp(item, "ParamName", "ParameterName", "Name"),
                        startStation = GetDoubleProp(item, "StartStation"),
                        startValue = GetDoubleProp(item, "StartValue"),
                        endStation = GetDoubleProp(item, "EndStation"),
                        endValue = GetDoubleProp(item, "EndValue"),
                        type = GetStringProp(item, "TransitionType"),
                    });
                }
                setDump.Add(new
                {
                    name = set.Name,
                    comment = set.Comment,
                    stationLocked = GetBoolProp(set, "StationLocked"),
                    regionName = GetStringProp(set, "RegionName", "BaselineRegionName"),
                    subassemblyName = GetStringProp(set, "SubassemblyName"),
                    transitionCount = transitions.Count,
                    transitions,
                });
            }
            baselines.Add(new { index = bi, name = baseline.Name, transitionSets = setDump });
        }

        tr.Commit();
        return new { corridor = corridor.Name, baselines };
    }

    // ------------------------------------------------------------------
    // civil3d_get_region_targets
    // { "name": "<corridor>" }
    // Dumps every logical target on every region, resolving target object
    // ids to names/handles so offset (horizontal) targets are visible.
    // ------------------------------------------------------------------
    private static object GetRegionTargets(JsonElement args)
    {
        var name = args.GetRequiredString("name");
        var (doc, civDoc) = DrawingContext.RequireActive();
        using var docLock = doc.LockDocument();
        using var tr = doc.Database.TransactionManager.StartTransaction();

        var corridorId = Helpers.FindCorridorId(tr, civDoc, name)
            ?? throw new ToolException($"corridor '{name}' not found");
        var corridor = (Corridor)tr.GetObject(corridorId, OpenMode.ForRead);

        var baselines = new List<object>();
        for (var bi = 0; bi < corridor.Baselines.Count; bi++)
        {
            var baseline = corridor.Baselines[bi];
            var regions = new List<object>();
            for (var ri = 0; ri < baseline.BaselineRegions.Count; ri++)
            {
                var region = baseline.BaselineRegions[ri];
                var targetDump = new List<object>();
                SubassemblyTargetInfoCollection targets;
                try { targets = region.GetTargets(); }
                catch (Exception ex)
                {
                    regions.Add(new { index = ri, name = region.Name, error = ex.Message });
                    continue;
                }
                foreach (SubassemblyTargetInfo info in targets)
                {
                    var targetNames = new List<object>();
                    if (info.TargetIds != null)
                    {
                        foreach (ObjectId id in info.TargetIds)
                        {
                            if (id.IsNull) continue;
                            targetNames.Add(ResolveObjectBrief(tr, id));
                        }
                    }
                    targetDump.Add(new
                    {
                        subassembly = GetStringProp(info, "SubassemblyName"),
                        targetType = info.TargetType.ToString(),
                        logicalName = GetStringProp(info, "Name", "LogicalName", "DisplayName"),
                        targetCount = targetNames.Count,
                        targets = targetNames,
                    });
                }
                regions.Add(new { index = ri, name = region.Name, targets = targetDump });
            }
            baselines.Add(new { index = bi, name = baseline.Name, regions });
        }

        tr.Commit();
        return new { corridor = corridor.Name, baselines };
    }

    // ------------------------------------------------------------------
    // civil3d_get_assembly_parameters
    // { "assembly": "<name>" }
    // Lists every subassembly in the assembly with its double params —
    // this is how you find the parameter key to transition (e.g. Width).
    // ------------------------------------------------------------------
    private static object GetAssemblyParameters(JsonElement args)
    {
        var assemblyName = args.GetRequiredString("assembly");
        var (doc, civDoc) = DrawingContext.RequireActive();
        using var docLock = doc.LockDocument();
        using var tr = doc.Database.TransactionManager.StartTransaction();

        var assyId = Helpers.FindAssemblyId(tr, civDoc, assemblyName)
            ?? throw new ToolException($"assembly '{assemblyName}' not found");
        var assembly = (CivilAssembly)tr.GetObject(assyId, OpenMode.ForRead);

        var subs = new List<object>();
        foreach (AssemblyGroup group in assembly.Groups)
        {
            foreach (ObjectId id in group.GetSubassemblyIds())
            {
                if (tr.GetObject(id, OpenMode.ForRead) is not Subassembly sa) continue;
                subs.Add(DumpSubassembly(sa));
            }
        }

        tr.Commit();
        return new { assembly = assembly.Name, subassemblyCount = subs.Count, subassemblies = subs };
    }

    // ------------------------------------------------------------------
    // civil3d_add_corridor_transition_set
    // {
    //   "corridor": "...", "baseline_index": 0,
    //   "region": "RUR_01" | "region_index": 0,
    //   "subassembly": "name substring" | "subassembly_handle": "ab12",
    //   "parameter": "Width",
    //   "points": [[station, value], ...],          // >= 2, station ascending
    //   "set_name": "..."?, "comment": "..."?,
    //   "station_locked": true?,
    //   "add_stations": true?,                      // force corridor sections
    //   "rebuild": true?
    // }
    // Creates one CorridorTransitionSet with linear segments between the
    // given (station, value) breakpoints. Repeat the call per widening;
    // consecutive calls append additional sets.
    // ------------------------------------------------------------------
    private static object AddCorridorTransitionSet(JsonElement args)
    {
        var corridorName = args.GetRequiredString("corridor");
        var baselineIndex = args.GetOptionalInt("baseline_index", 0);
        var parameter = args.GetRequiredString("parameter");
        var rebuild = args.GetOptionalBool("rebuild", true);
        var addStations = args.GetOptionalBool("add_stations", true);
        var stationLocked = args.GetOptionalBool("station_locked", true);

        // (station, value) breakpoints
        var points = new List<(double Station, double Value)>();
        foreach (var p in args.GetRequiredArray("points"))
        {
            if (p.ValueKind != JsonValueKind.Array || p.GetArrayLength() != 2)
                throw new ToolException("each entry of 'points' must be [station, value]");
            points.Add((p[0].GetDouble(), p[1].GetDouble()));
        }
        if (points.Count < 2) throw new ToolException("'points' needs at least 2 breakpoints");
        points = points.OrderBy(p => p.Station).ToList();

        var (doc, civDoc) = DrawingContext.RequireActive();
        using var docLock = doc.LockDocument();
        using var tr = doc.Database.TransactionManager.StartTransaction();

        var corridorId = Helpers.FindCorridorId(tr, civDoc, corridorName)
            ?? throw new ToolException($"corridor '{corridorName}' not found");
        var corridor = (Corridor)tr.GetObject(corridorId, OpenMode.ForWrite);

        if (baselineIndex >= corridor.Baselines.Count)
            throw new ToolException($"baseline_index {baselineIndex} out of range");
        var baseline = corridor.Baselines[baselineIndex];

        var region = FindRegion(baseline, args);
        if (region == null) throw new ToolException("region not found (pass 'region' name or 'region_index')");

        // Station range sanity: transitions must live inside the region.
        var first = points[0].Station;
        var last = points[^1].Station;
        if (first < region.StartStation - 1e-6 || last > region.EndStation + 1e-6)
            throw new ToolException(
                $"transition span {first:F3}-{last:F3} outside region '{region.Name}' " +
                $"({region.StartStation:F3}-{region.EndStation:F3})");

        var (subId, subName) = FindSubassembly(tr, region, args);
        if (subId.IsNull)
            throw new ToolException("subassembly not found in region assembly");

        List<CorridorTransitionSet> sets = baseline.getTransitions();

        var setName = args.GetOptionalString("set_name")
            ?? $"MCP_{parameter}_{first:0.###}_{last:0.###}";
        var names = new HashSet<string>(sets.Select(s => s.Name), StringComparer.OrdinalIgnoreCase);
        var unique = setName;
        var n = 2;
        while (names.Contains(unique)) unique = $"{setName}_{n++}";

        var set = new CorridorTransitionSet(unique, region, subId, CorridorTransitionNameType.SubassemblyName);
        var comment = args.GetOptionalString("comment");
        if (!string.IsNullOrEmpty(comment)) set.Comment = comment;

        for (var i = 0; i < points.Count - 1; i++)
        {
            var t = i == 0 ? set.AddTransition(parameter) : set.AddTransition();
            t.StartStation = points[i].Station;
            t.StartValue = points[i].Value;
            t.EndStation = points[i + 1].Station;
            t.EndValue = points[i + 1].Value;
            t.TransitionType = CorridorTransitionType.Linear;
        }

        set.StationLocked = stationLocked;
        sets.Add(set);
        baseline.SetTransitions(sets);

        var addedStations = 0;
        if (addStations)
        {
            double[] existing;
            try { existing = region.SortedStations(); }
            catch { existing = Array.Empty<double>(); }
            foreach (var p in points)
            {
                if (existing.Any(x => Math.Abs(x - p.Station) <= 1e-6)) continue;
                try
                {
                    region.AddStation(p.Station, $"MCP transition {unique}");
                    addedStations++;
                }
                catch { /* station outside frequency reach or duplicate */ }
            }
        }

        if (rebuild) corridor.Rebuild();
        tr.Commit();

        return new
        {
            corridor = corridorName,
            baseline = baseline.Name,
            region = region.Name,
            setName = unique,
            subassembly = subName,
            parameter,
            segments = points.Count - 1,
            stationsAdded = addedStations,
            rebuilt = rebuild,
            isOutOfDate = corridor.IsOutOfDate,
        };
    }

    // ------------------------------------------------------------------
    // civil3d_clear_region_target
    // {
    //   "corridor": "...", "baseline_index": 0, "region_index": -1 (all)?,
    //   "target_type": "Offset"?,                 // SubassemblyLogicalNameType
    //   "target_name": "KK_EOC"?,                 // only targets whose bound
    //                                            // object name contains this
    //   "dry_run": true?, "rebuild": false?
    // }
    // Detaches logical targets (default: horizontal/offset targets whose
    // bound object name matches target_name) by emptying their TargetIds.
    // ------------------------------------------------------------------
    private static object ClearRegionTarget(JsonElement args)
    {
        var corridorName = args.GetRequiredString("corridor");
        var baselineIndex = args.GetOptionalInt("baseline_index", 0);
        var regionIndex = args.GetOptionalInt("region_index", -1);
        var targetType = args.GetOptionalString("target_type") ?? "Offset";
        var targetName = args.GetOptionalString("target_name");
        var dryRun = args.GetOptionalBool("dry_run", true);
        var rebuild = args.GetOptionalBool("rebuild", false);

        var (doc, civDoc) = DrawingContext.RequireActive();
        using var docLock = doc.LockDocument();
        using var tr = doc.Database.TransactionManager.StartTransaction();

        var corridorId = Helpers.FindCorridorId(tr, civDoc, corridorName)
            ?? throw new ToolException($"corridor '{corridorName}' not found");
        var corridor = (Corridor)tr.GetObject(
            corridorId, dryRun ? OpenMode.ForRead : OpenMode.ForWrite);

        if (baselineIndex >= corridor.Baselines.Count)
            throw new ToolException($"baseline_index {baselineIndex} out of range");
        var baseline = corridor.Baselines[baselineIndex];

        var cleared = new List<object>();
        for (var ri = 0; ri < baseline.BaselineRegions.Count; ri++)
        {
            if (regionIndex >= 0 && ri != regionIndex) continue;
            var region = baseline.BaselineRegions[ri];
            var targets = region.GetTargets();
            var changed = false;
            foreach (SubassemblyTargetInfo info in targets)
            {
                if (!info.TargetType.ToString().Equals(targetType, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (info.TargetIds == null || info.TargetIds.Count == 0) continue;

                var boundNames = new List<string>();
                foreach (ObjectId id in info.TargetIds)
                {
                    if (!id.IsNull)
                        boundNames.Add(ResolveObjectName(tr, id));
                }
                if (!string.IsNullOrEmpty(targetName) &&
                    !boundNames.Any(bn => bn.Contains(targetName, StringComparison.OrdinalIgnoreCase)))
                    continue;

                cleared.Add(new
                {
                    region = region.Name,
                    subassembly = GetStringProp(info, "SubassemblyName"),
                    targetType = info.TargetType.ToString(),
                    logicalName = GetStringProp(info, "Name", "LogicalName", "DisplayName"),
                    detached = boundNames,
                });
                if (!dryRun)
                {
                    info.TargetIds = new ObjectIdCollection();
                    changed = true;
                }
            }
            if (changed && !dryRun) region.SetTargets(targets);
        }

        if (!dryRun && rebuild) corridor.Rebuild();
        tr.Commit();

        return new
        {
            corridor = corridorName,
            dryRun,
            matched = cleared.Count,
            cleared,
            rebuilt = !dryRun && rebuild,
        };
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static BaselineRegion? FindRegion(Baseline baseline, JsonElement args)
    {
        var regionName = args.GetOptionalString("region");
        if (regionName != null)
        {
            for (var i = 0; i < baseline.BaselineRegions.Count; i++)
            {
                var r = baseline.BaselineRegions[i];
                if (r.Name.Equals(regionName, StringComparison.OrdinalIgnoreCase)) return r;
            }
            return null;
        }
        var idx = args.GetOptionalInt("region_index", -1);
        if (idx >= 0 && idx < baseline.BaselineRegions.Count)
            return baseline.BaselineRegions[idx];
        return null;
    }

    private static (ObjectId Id, string Name) FindSubassembly(Transaction tr, BaselineRegion region, JsonElement args)
    {
        var handleStr = args.GetOptionalString("subassembly_handle");
        var nameMatch = args.GetOptionalString("subassembly");
        var sideMatch = args.GetOptionalString("side");

        var assembly = tr.GetObject(region.AssemblyId, OpenMode.ForRead) as CivilAssembly;
        if (assembly == null) return (ObjectId.Null, string.Empty);

        ObjectId found = ObjectId.Null;
        var foundName = string.Empty;
        foreach (AssemblyGroup group in assembly.Groups)
        {
            foreach (ObjectId id in group.GetSubassemblyIds())
            {
                if (tr.GetObject(id, OpenMode.ForRead) is not Subassembly sa) continue;

                if (!string.IsNullOrEmpty(handleStr))
                {
                    if (sa.Handle.Value.ToString("x").Equals(handleStr, StringComparison.OrdinalIgnoreCase))
                        return (id, sa.Name);
                    continue;
                }
                if (string.IsNullOrEmpty(nameMatch)) continue;
                if (!sa.Name.Contains(nameMatch, StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.IsNullOrEmpty(sideMatch))
                {
                    var side = GetStringProp(sa, "Side");
                    if (!string.Equals(side, sideMatch, StringComparison.OrdinalIgnoreCase)) continue;
                }
                if (!found.IsNull)
                    throw new ToolException(
                        $"subassembly match '{nameMatch}' is ambiguous ('{foundName}' and '{sa.Name}') — " +
                        "pass 'subassembly_handle' instead");
                found = id;
                foundName = sa.Name;
            }
        }
        return (found, foundName);
    }

    private static object DumpSubassembly(Subassembly sa)
    {
        var doubles = new List<object>();
        try
        {
            foreach (var p in sa.ParamsDouble)
            {
                doubles.Add(new
                {
                    key = GetStringProp(p, "Key"),
                    display = GetStringProp(p, "DisplayName"),
                    value = GetDoubleProp(p, "Value"),
                });
            }
        }
        catch { /* params not readable on this subassembly type */ }

        return new
        {
            name = sa.Name,
            handle = sa.Handle.Value.ToString("x"),
            side = GetStringProp(sa, "Side"),
            className = GetStringProp(sa, "ClassName", "MacroName", "ToolId"),
            paramsDouble = doubles,
        };
    }

    private static object ResolveObjectBrief(Transaction tr, ObjectId id)
    {
        return new
        {
            handle = id.Handle.Value.ToString("x"),
            type = id.ObjectClass?.Name ?? "<unknown>",
            name = ResolveObjectName(tr, id),
        };
    }

    private static string ResolveObjectName(Transaction tr, ObjectId id)
    {
        try
        {
            var obj = tr.GetObject(id, OpenMode.ForRead);
            var nameProp = obj.GetType().GetProperty("Name");
            if (nameProp?.GetValue(obj) is string s) return s;
        }
        catch { /* erased or unreadable */ }
        return $"<{id.ObjectClass?.Name ?? "object"}>";
    }

    // -- reflection helpers (read-side only; keeps us resilient to API
    //    surface differences across Civil 3D releases) --

    private static string? GetStringProp(object obj, params string[] names)
    {
        foreach (var n in names)
        {
            try
            {
                var v = obj.GetType().GetProperty(n)?.GetValue(obj);
                if (v != null) return v.ToString();
            }
            catch { /* property missing or throwing */ }
        }
        return null;
    }

    private static double? GetDoubleProp(object obj, params string[] names)
    {
        foreach (var n in names)
        {
            try
            {
                var v = obj.GetType().GetProperty(n)?.GetValue(obj);
                if (v is double d) return d;
                if (v is float f) return (double)f;
                if (v is int i) return i;
                if (v != null && double.TryParse(
                        v.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                    return parsed;
            }
            catch { /* ignore */ }
        }
        return null;
    }

    private static bool? GetBoolProp(object obj, params string[] names)
    {
        foreach (var n in names)
        {
            try
            {
                var v = obj.GetType().GetProperty(n)?.GetValue(obj);
                if (v is bool b) return b;
            }
            catch { /* ignore */ }
        }
        return null;
    }

    private static IEnumerable<object> EnumerateItems(object obj)
    {
        // CorridorTransitionSet enumerations differ across releases; try
        // IEnumerable directly, then common collection-like properties.
        IEnumerable? seq = obj as IEnumerable;
        if (seq == null)
        {
            foreach (var propName in new[] { "Transitions", "CorridorTransitions", "Items" })
            {
                try
                {
                    seq = obj.GetType().GetProperty(propName)?.GetValue(obj) as IEnumerable;
                }
                catch { seq = null; }
                if (seq != null) break;
            }
        }
        if (seq == null) yield break;
        foreach (var item in seq)
            if (item != null) yield return item;
    }
}
