using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using static Civil3DMcpBridge.Common;
using Entity = Autodesk.AutoCAD.DatabaseServices.Entity;

namespace Civil3DMcpBridge.Tools;

/// <summary>
/// Styles cloning, hatches, batch entity/layer editing, safe audit/purge,
/// and side-database external DWG reading without opening the file (v0.5.0).
/// </summary>
internal static class DraftingPlusTools
{
    public static void Register()
    {
        ToolRegistry.Register("civil3d_create_hatch", CreateHatch);
        ToolRegistry.Register("civil3d_batch_edit_entities", BatchEditEntities);
        ToolRegistry.Register("civil3d_edit_layers", EditLayers);
        ToolRegistry.Register("civil3d_audit_purge_drawing", AuditPurgeDrawing);
        ToolRegistry.Register("civil3d_read_external_dwg", ReadExternalDwg);
    }

    private static object CreateHatch(JsonElement args)
    {
        var pattern = args.GetOptionalString("pattern") ?? "ANSI31";
        var scale = args.GetOptionalDouble("scale", 1.0);
        var angleDeg = args.GetOptionalDouble("angle_deg", 0.0);
        var layer = args.GetOptionalString("layer");
        var associative = args.GetOptionalBool("associative", false);
        var colorIdx = args.TryGetProperty("color_index", out var ci) && ci.ValueKind == JsonValueKind.Number
            ? ci.GetInt32() : (int?)null;

        var (doc, _) = DrawingContext.RequireActive();
        using var docLock = doc.LockDocument();
        using var tr = doc.Database.TransactionManager.StartTransaction();
        var ms = ModelSpace(tr, doc.Database, OpenMode.ForWrite);

        var boundaryIds = new ObjectIdCollection();
        var tempPolys = new List<Polyline>();

        foreach (var h in args.GetOptionalArray("boundary_handles"))
        {
            if (h.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(h.GetString()))
                boundaryIds.Add(RequireHandle(doc.Database, h.GetString()!));
        }

        if (boundaryIds.Count == 0 && args.TryGetProperty("points", out _))
        {
            var pts = ReadPoints(args, "points").ToList();
            if (pts.Count < 3) throw new ToolException("'points' needs at least 3 vertices for a hatch");
            var pl = new Polyline { Closed = true };
            for (var i = 0; i < pts.Count; i++)
                pl.AddVertexAt(i, new Point2d(pts[i].X, pts[i].Y), 0, 0, 0);
            if (!string.IsNullOrWhiteSpace(layer))
            {
                EnsureLayer(tr, doc.Database, layer);
                pl.Layer = layer;
            }
            ms.AppendEntity(pl);
            tr.AddNewlyCreatedDBObject(pl, true);
            boundaryIds.Add(pl.ObjectId);
            tempPolys.Add(pl);
        }

        if (boundaryIds.Count == 0)
            throw new ToolException("provide 'boundary_handles' or 'points'");

        var hatch = new Hatch();
        if (!string.IsNullOrWhiteSpace(layer))
        {
            EnsureLayer(tr, doc.Database, layer);
            hatch.Layer = layer;
        }
        if (colorIdx.HasValue) hatch.ColorIndex = colorIdx.Value;

        ms.AppendEntity(hatch);
        tr.AddNewlyCreatedDBObject(hatch, true);

        hatch.SetDatabaseDefaults();
        hatch.SetHatchPattern(HatchPatternType.PreDefined, pattern);
        hatch.PatternScale = scale;
        hatch.PatternAngle = angleDeg * Math.PI / 180.0;
        hatch.Associative = associative;
        hatch.AppendLoop(HatchLoopTypes.Default, boundaryIds);
        hatch.EvaluateHatch(true);

        double? area = null;
        try { area = R(hatch.Area, 3); } catch { }

        // If we created a helper boundary polygon and user didn't want associative, keep it (clean boundary)
        tr.Commit();
        return new
        {
            handle = HandleOf(hatch),
            pattern = hatch.PatternName,
            scale = hatch.PatternScale,
            area,
            layer = hatch.Layer,
            boundaryCount = boundaryIds.Count,
            helperBoundaryHandle = tempPolys.Count > 0 ? HandleOf(tempPolys[0]) : null,
        };
    }

    private static object BatchEditEntities(JsonElement args)
    {
        var filterLayer = args.GetOptionalString("filter_layer");
        var filterType = args.GetOptionalString("filter_type");
        var setLayer = args.GetOptionalString("set_layer");
        var setLinetype = args.GetOptionalString("set_linetype");
        var dryRun = args.GetOptionalBool("dry_run", false);

        var setColor = args.TryGetProperty("set_color_index", out var sc) && sc.ValueKind == JsonValueKind.Number
            ? sc.GetInt32() : (int?)null;
        var scaleFactor = args.TryGetProperty("scale_factor", out var sf) && sf.ValueKind == JsonValueKind.Number
            ? sf.GetDouble() : (double?)null;
        var rotateDeg = args.TryGetProperty("rotate_deg", out var rd) && rd.ValueKind == JsonValueKind.Number
            ? rd.GetDouble() : (double?)null;

        Vector3d? moveVec = null;
        if (args.TryGetProperty("move_xyz", out var mv) && mv.ValueKind == JsonValueKind.Array)
        {
            var a = mv.EnumerateArray().Select(x => x.GetDouble()).ToList();
            if (a.Count == 3) moveVec = new Vector3d(a[0], a[1], a[2]);
        }

        var (doc, _) = DrawingContext.RequireActive();
        using var docLock = doc.LockDocument();
        using var tr = doc.Database.TransactionManager.StartTransaction();

        var ids = new List<ObjectId>();
        var explicitHandles = new List<string>();
        foreach (var h in args.GetOptionalArray("handles"))
            if (h.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(h.GetString()))
                explicitHandles.Add(h.GetString()!);

        if (explicitHandles.Count > 0)
        {
            foreach (var h in explicitHandles) ids.Add(RequireHandle(doc.Database, h));
        }
        else
        {
            if (string.IsNullOrWhiteSpace(filterLayer) && string.IsNullOrWhiteSpace(filterType))
                throw new ToolException("provide 'handles', 'filter_layer', or 'filter_type'");
            var layerRx = !string.IsNullOrWhiteSpace(filterLayer) ? WildcardToRegex(filterLayer!) : null;
            var ms = ModelSpace(tr, doc.Database, OpenMode.ForRead);
            foreach (ObjectId id in ms)
            {
                if (tr.GetObject(id, OpenMode.ForRead) is not Entity e) continue;
                if (layerRx is not null && !layerRx.IsMatch(e.Layer)) continue;
                if (!string.IsNullOrWhiteSpace(filterType) &&
                    !e.GetType().Name.Contains(filterType!, StringComparison.OrdinalIgnoreCase)) continue;
                ids.Add(id);
            }
        }

        if (!dryRun && !string.IsNullOrWhiteSpace(setLayer))
            EnsureLayer(tr, doc.Database, setLayer);

        var scaleBase = TryReadPoint3d(args, "scale_base") ?? Point3d.Origin;
        var rotateBase = TryReadPoint3d(args, "rotate_base") ?? Point3d.Origin;

        var modified = 0;
        var skipped = 0;
        var sampleHandles = new List<string>();

        foreach (var id in ids)
        {
            try
            {
                var ent = tr.GetObject(id, dryRun ? OpenMode.ForRead : OpenMode.ForWrite) as Entity;
                if (ent is null) { skipped++; continue; }

                if (!dryRun)
                {
                    if (!string.IsNullOrWhiteSpace(setLayer)) ent.Layer = setLayer!;
                    if (setColor.HasValue) ent.ColorIndex = setColor.Value;
                    if (!string.IsNullOrWhiteSpace(setLinetype)) ent.Linetype = setLinetype!;
                    if (moveVec.HasValue) ent.TransformBy(Matrix3d.Displacement(moveVec.Value));
                    if (scaleFactor.HasValue) ent.TransformBy(Matrix3d.Scaling(scaleFactor.Value, scaleBase));
                    if (rotateDeg.HasValue) ent.TransformBy(Matrix3d.Rotation(rotateDeg.Value * Math.PI / 180.0, Vector3d.ZAxis, rotateBase));
                }
                modified++;
                if (sampleHandles.Count < 25) sampleHandles.Add(HandleOf(ent));
            }
            catch { skipped++; }
        }

        tr.Commit();
        return new
        {
            dryRun,
            matchedCount = ids.Count,
            modifiedCount = dryRun ? 0 : modified,
            skippedCount = skipped,
            sampleHandles,
        };
    }

    private static object EditLayers(JsonElement args)
    {
        var (doc, _) = DrawingContext.RequireActive();
        using var docLock = doc.LockDocument();
        using var tr = doc.Database.TransactionManager.StartTransaction();
        var lt = (LayerTable)tr.GetObject(doc.Database.LayerTableId, OpenMode.ForRead);

        var updated = new List<object>();
        foreach (var edit in args.GetRequiredArray("edits"))
        {
            var pattern = edit.GetRequiredString("name");
            var rx = WildcardToRegex(pattern);

            foreach (ObjectId lid in lt)
            {
                var ltr = (LayerTableRecord)tr.GetObject(lid, OpenMode.ForRead);
                if (!rx.IsMatch(ltr.Name)) continue;

                ltr.UpgradeOpen();
                if (edit.TryGetProperty("is_off", out var vOff) && (vOff.ValueKind == JsonValueKind.True || vOff.ValueKind == JsonValueKind.False))
                    ltr.IsOff = vOff.GetBoolean();
                if (edit.TryGetProperty("is_frozen", out var vFrz) && (vFrz.ValueKind == JsonValueKind.True || vFrz.ValueKind == JsonValueKind.False))
                {
                    if (lid != doc.Database.Clayer) ltr.IsFrozen = vFrz.GetBoolean();
                }
                if (edit.TryGetProperty("is_locked", out var vLck) && (vLck.ValueKind == JsonValueKind.True || vLck.ValueKind == JsonValueKind.False))
                    ltr.IsLocked = vLck.GetBoolean();
                if (edit.TryGetProperty("is_plottable", out var vPlt) && (vPlt.ValueKind == JsonValueKind.True || vPlt.ValueKind == JsonValueKind.False))
                    ltr.IsPlottable = vPlt.GetBoolean();
                if (edit.TryGetProperty("color_index", out var vCol) && vCol.ValueKind == JsonValueKind.Number)
                    ltr.Color = Color.FromColorIndex(ColorMethod.ByAci, (short)vCol.GetInt32());

                updated.Add(new
                {
                    name = ltr.Name,
                    isOff = ltr.IsOff,
                    isFrozen = ltr.IsFrozen,
                    isLocked = ltr.IsLocked,
                    isPlottable = ltr.IsPlottable,
                    colorIndex = ltr.Color.ColorIndex,
                });
            }
        }

        tr.Commit();
        return new { updatedCount = updated.Count, layers = updated };
    }

    private static object AuditPurgeDrawing(JsonElement args)
    {
        var dryRun = args.GetOptionalBool("dry_run", true);
        var categories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in args.GetOptionalArray("categories"))
            if (c.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(c.GetString()))
                categories.Add(c.GetString()!);
        if (categories.Count == 0)
            categories = new HashSet<string>(new[] { "layers", "blocks", "linetypes", "text_styles", "dim_styles" }, StringComparer.OrdinalIgnoreCase);

        var (doc, _) = DrawingContext.RequireActive();
        using var docLock = doc.LockDocument();
        using var tr = doc.Database.TransactionManager.StartTransaction();
        var db = doc.Database;

        var candidates = new ObjectIdCollection();
        void CollectTable(ObjectId tableId, string key)
        {
            if (!categories.Contains(key)) return;
            var tbl = (SymbolTable)tr.GetObject(tableId, OpenMode.ForRead);
            foreach (ObjectId id in tbl) candidates.Add(id);
        }

        CollectTable(db.LayerTableId, "layers");
        CollectTable(db.BlockTableId, "blocks");
        CollectTable(db.LinetypeTableId, "linetypes");
        CollectTable(db.TextStyleTableId, "text_styles");
        CollectTable(db.DimStyleTableId, "dim_styles");

        db.Purge(candidates);

        var purgeable = new List<object>();
        var purgedCount = 0;

        foreach (ObjectId id in candidates)
        {
            if (tr.GetObject(id, dryRun ? OpenMode.ForRead : OpenMode.ForWrite) is not SymbolTableRecord rec) continue;
            purgeable.Add(new { type = rec.GetType().Name, name = rec.Name });
            if (!dryRun)
            {
                try { rec.Erase(); purgedCount++; } catch { }
            }
        }

        tr.Commit();
        return new
        {
            dryRun,
            purgeableCount = purgeable.Count,
            purgedCount,
            byType = purgeable.GroupBy(x => (string)x.GetType().GetProperty("type")!.GetValue(x)!)
                              .ToDictionary(g => g.Key, g => g.Count()),
            items = purgeable.Take(200).ToList(),
        };
    }

    /// <summary>
    /// Reads layers, blocks, layouts, and entities from another DWG file on disk
    /// using an isolated side Database without opening it in the Civil 3D editor.
    /// </summary>
    private static object ReadExternalDwg(JsonElement args)
    {
        var path = args.GetRequiredString("path").Trim();
        var blockName = args.GetOptionalString("block_name");
        var layerFilter = args.GetOptionalString("layer_filter");
        var maxEntities = Math.Clamp(args.GetOptionalInt("max_entities", 500), 1, 5000);

        if (!File.Exists(path))
            throw new ToolException($"DWG file not found: '{path}'");

        using var sideDb = new Database(false, true);
        sideDb.ReadDwgFile(path, FileOpenMode.OpenForReadAndAllShare, true, "");
        sideDb.CloseInput(true);

        using var tr = sideDb.TransactionManager.StartTransaction();

        var layers = new List<string>();
        var lt = (LayerTable)tr.GetObject(sideDb.LayerTableId, OpenMode.ForRead);
        foreach (ObjectId lid in lt)
            if (tr.GetObject(lid, OpenMode.ForRead) is LayerTableRecord ltr)
                layers.Add(ltr.Name);

        var bt = (BlockTable)tr.GetObject(sideDb.BlockTableId, OpenMode.ForRead);
        var blocks = new List<string>();
        foreach (ObjectId bid in bt)
            if (tr.GetObject(bid, OpenMode.ForRead) is BlockTableRecord b && !b.IsLayout && !b.IsAnonymous)
                blocks.Add(b.Name);

        var targetBtrName = string.IsNullOrWhiteSpace(blockName) ? BlockTableRecord.ModelSpace : blockName!;
        if (!bt.Has(targetBtrName))
            throw new ToolException($"block '{targetBtrName}' not found in '{Path.GetFileName(path)}'");

        var btr = (BlockTableRecord)tr.GetObject(bt[targetBtrName], OpenMode.ForRead);
        var layerRx = !string.IsNullOrWhiteSpace(layerFilter) ? WildcardToRegex(layerFilter!) : null;
        var entities = new List<object>();
        var byType = new Dictionary<string, int>(StringComparer.Ordinal);
        var totalMatched = 0;

        foreach (ObjectId eid in btr)
        {
            if (tr.GetObject(eid, OpenMode.ForRead) is not Entity e) continue;
            if (layerRx is not null && !layerRx.IsMatch(e.Layer)) continue;
            totalMatched++;
            var tName = e.GetType().Name;
            byType[tName] = byType.TryGetValue(tName, out var c) ? c + 1 : 1;

            if (entities.Count < maxEntities)
            {
                string? extra = e switch
                {
                    BlockReference br => br.Name,
                    DBText dt => dt.TextString,
                    MText mt => mt.Text,
                    _ => null,
                };
                entities.Add(new
                {
                    handle = HandleOf(e),
                    type = tName,
                    layer = e.Layer,
                    detail = extra,
                });
            }
        }

        tr.Commit();
        return new
        {
            path,
            fileName = Path.GetFileName(path),
            inspectedBlock = targetBtrName,
            layerCount = layers.Count,
            layers = layers.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).Take(200).ToList(),
            blockCount = blocks.Count,
            blocks = blocks.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).Take(200).ToList(),
            totalEntities = totalMatched,
            truncated = totalMatched > maxEntities,
            entityTypes = byType,
            entities,
        };
    }

    private static Regex WildcardToRegex(string pattern)
    {
        var esc = Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".");
        return new Regex($"^{esc}$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    }

    private static Point3d? TryReadPoint3d(JsonElement args, string prop)
    {
        if (!args.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.Array) return null;
        var a = el.EnumerateArray().Select(x => x.GetDouble()).ToList();
        return a.Count >= 2 ? new Point3d(a[0], a[1], a.Count > 2 ? a[2] : 0.0) : null;
    }
}
