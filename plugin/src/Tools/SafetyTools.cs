using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;
using static Civil3DMcpBridge.Common;
using Entity = Autodesk.AutoCAD.DatabaseServices.Entity;

namespace Civil3DMcpBridge.Tools;

/// <summary>
/// Safe-write controls and visual verification tools:
///   - civil3d_lock_drawing: pin writes to one drawing so switching tabs never hits the wrong DWG
///   - civil3d_get_safety_status: inspect lock state, quiescence, active command, tool count
///   - civil3d_preview_tool: dry-run any registered tool inside an aborted outer transaction
///   - civil3d_show_objects: select + zoom to object handles or a [minX, minY, maxX, maxY] window
/// </summary>
internal static class SafetyTools
{
    private static readonly HashSet<string> NonPreviewableTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "civil3d_save_drawing",
        "civil3d_run_command",
        "civil3d_undo",
        "civil3d_plot_layout_pdf",
        "civil3d_activate_document",
        "civil3d_preview_tool",
        "civil3d_lock_drawing",
    };

    public static void Register()
    {
        ToolRegistry.Register("civil3d_lock_drawing", LockDrawing);
        ToolRegistry.Register("civil3d_get_safety_status", GetSafetyStatus);
        ToolRegistry.Register("civil3d_preview_tool", PreviewTool);
        ToolRegistry.Register("civil3d_show_objects", ShowObjects);
    }

    private static object LockDrawing(JsonElement args)
    {
        var unlock = args.GetOptionalBool("unlock", false);
        if (unlock)
        {
            var prev = DrawingContext.LockedDocument;
            DrawingContext.LockedDocument = null;
            return new { locked = false, previousLock = prev };
        }

        var wanted = args.GetOptionalString("document");
        if (string.IsNullOrWhiteSpace(wanted))
        {
            var (doc, _) = DrawingContext.RequireActive(enforceLock: false);
            wanted = Path.GetFileName(doc.Name);
        }
        else if (DrawingContext.FindDocument(wanted) is null)
        {
            throw new ToolException($"drawing '{wanted}' is not open");
        }

        DrawingContext.LockedDocument = wanted;
        return new { locked = true, lockedDocument = wanted };
    }

    private static object GetSafetyStatus(JsonElement args)
    {
        var active = AcadApp.DocumentManager.MdiActiveDocument;
        var activeName = active is null ? null : Path.GetFileName(active.Name);
        var cmd = active is null || string.IsNullOrEmpty(active.CommandInProgress) ? null : active.CommandInProgress;
        bool quiescent;
        try { quiescent = AcadApp.IsQuiescent; } catch { quiescent = true; }

        return new
        {
            bridgeVersion = InstanceRegistry.BridgeVersion,
            releaseYear = InstanceRegistry.ReleaseYear,
            activeDocument = activeName,
            targetDocument = DrawingContext.TargetDocument,
            lockedDocument = DrawingContext.LockedDocument,
            lockActive = !string.IsNullOrWhiteSpace(DrawingContext.LockedDocument),
            lockMatchesActive = string.IsNullOrWhiteSpace(DrawingContext.LockedDocument)
                                || (active is not null && DrawingContext.MatchesDocument(active, DrawingContext.LockedDocument!)),
            isQuiescent = quiescent,
            commandInProgress = cmd,
            totalCalls = InvocationLog.TotalCalls,
            totalErrors = InvocationLog.TotalErrors,
            registeredTools = ToolRegistry.Count,
        };
    }

    /// <summary>
    /// Runs any registered bridge tool inside an outer Transaction that tracks all
    /// appended/modified/erased objects and then ABORTS the outer transaction so
    /// zero mutations persist in the drawing.
    /// </summary>
    private static object PreviewTool(JsonElement args)
    {
        var toolName = args.GetRequiredString("tool");
        if (NonPreviewableTools.Contains(toolName))
            throw new ToolException($"tool '{toolName}' has external/command side effects and cannot be dry-run previewed");

        if (!ToolRegistry.TryGet(toolName, out var handler) || handler is null)
            throw new ToolException($"unknown tool '{toolName}'");

        var toolArgs = args.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Object
            ? a
            : JsonDocument.Parse("{}").RootElement;

        var (doc, _) = DrawingContext.RequireActive();
        using var docLock = doc.LockDocument();
        var db = doc.Database;

        var added = new List<string>();
        var modified = new HashSet<string>(StringComparer.Ordinal);
        var erased = new List<string>();

        void OnAppended(object s, ObjectEventArgs e)
        {
            if (e.DBObject is not null) added.Add(e.DBObject.GetType().Name);
        }
        void OnModified(object s, ObjectEventArgs e)
        {
            if (e.DBObject is not null) modified.Add($"{e.DBObject.GetType().Name}:{HandleOf(e.DBObject)}");
        }
        void OnErased(object s, ObjectErasedEventArgs e)
        {
            if (e.Erased && e.DBObject is not null) erased.Add(e.DBObject.GetType().Name);
        }

        object? toolResult = null;
        string? toolError = null;

        db.ObjectAppended += OnAppended;
        db.ObjectModified += OnModified;
        db.ObjectErased += OnErased;
        using var outerTr = db.TransactionManager.StartTransaction();
        try
        {
            toolResult = handler(toolArgs);
        }
        catch (Exception ex)
        {
            toolError = ex.Message;
        }
        finally
        {
            outerTr.Abort();
            db.ObjectAppended -= OnAppended;
            db.ObjectModified -= OnModified;
            db.ObjectErased -= OnErased;
        }

        var addedByType = added.GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());
        var erasedByType = erased.GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());

        return new
        {
            preview = true,
            rolledBack = true,
            tool = toolName,
            succeeded = toolError is null,
            error = toolError,
            result = toolResult,
            changes = new
            {
                addedCount = added.Count,
                modifiedCount = modified.Count,
                erasedCount = erased.Count,
                addedByType,
                erasedByType,
            },
        };
    }

    private static object ShowObjects(JsonElement args)
    {
        var padding = args.GetOptionalDouble("padding", 0.15);
        var select = args.GetOptionalBool("select", true);
        var (doc, _) = DrawingContext.RequireActive();
        using var docLock = doc.LockDocument();
        using var tr = doc.Database.TransactionManager.StartTransaction();

        var handles = new List<string>();
        foreach (var h in args.GetOptionalArray("handles"))
        {
            if (h.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(h.GetString()))
                handles.Add(h.GetString()!);
        }

        var windowVals = new List<double>();
        foreach (var v in args.GetOptionalArray("window"))
            windowVals.Add(v.GetDouble());

        if (handles.Count == 0 && windowVals.Count != 4)
            throw new ToolException("provide 'handles' (array of hex handles) or 'window' ([minX, minY, maxX, maxY])");

        var selectedIds = new List<ObjectId>();
        var missing = new List<string>();
        Extents3d? combined = null;

        foreach (var h in handles)
        {
            try
            {
                var id = RequireHandle(doc.Database, h);
                if (tr.GetObject(id, OpenMode.ForRead) is Entity ent)
                {
                    selectedIds.Add(id);
                    try
                    {
                        var ext = ent.GeometricExtents;
                        if (combined is null) combined = ext;
                        else
                        {
                            var c = combined.Value;
                            c.AddExtents(ext);
                            combined = c;
                        }
                    }
                    catch { /* some entities have no GeometricExtents */ }
                }
            }
            catch { missing.Add(h); }
        }

        Point3d minPt, maxPt;
        if (windowVals.Count == 4)
        {
            minPt = new Point3d(Math.Min(windowVals[0], windowVals[2]), Math.Min(windowVals[1], windowVals[3]), 0);
            maxPt = new Point3d(Math.Max(windowVals[0], windowVals[2]), Math.Max(windowVals[1], windowVals[3]), 0);
        }
        else if (combined is not null)
        {
            var e = combined.Value;
            var span = Math.Max(e.MaxPoint.X - e.MinPoint.X, e.MaxPoint.Y - e.MinPoint.Y);
            var pad = Math.Max(span * padding, 2.0);
            minPt = new Point3d(e.MinPoint.X - pad, e.MinPoint.Y - pad, 0);
            maxPt = new Point3d(e.MaxPoint.X + pad, e.MaxPoint.Y + pad, 0);
        }
        else
        {
            throw new ToolException("none of the requested handles had zoomable geometry");
        }

        if (select && selectedIds.Count > 0)
        {
            try { doc.Editor.SetImpliedSelection(selectedIds.ToArray()); }
            catch { /* selection best-effort */ }
        }

        ZoomToWindow(doc.Editor, minPt, maxPt);
        tr.Commit();

        return new
        {
            selectedCount = select ? selectedIds.Count : 0,
            missingHandles = missing,
            zoomedTo = new
            {
                min = new { x = R(minPt.X), y = R(minPt.Y) },
                max = new { x = R(maxPt.X), y = R(maxPt.Y) },
            },
        };
    }

    internal static void ZoomToWindow(Editor ed, Point3d min, Point3d max)
    {
        using var view = ed.GetCurrentView();
        var w = Math.Max(max.X - min.X, 1.0);
        var h = Math.Max(max.Y - min.Y, 1.0);
        var aspect = view.Width / Math.Max(view.Height, 1e-6);
        if (w / h > aspect) h = w / aspect;
        else w = h * aspect;

        view.CenterPoint = new Point2d((min.X + max.X) / 2.0, (min.Y + max.Y) / 2.0);
        view.Width = w;
        view.Height = h;
        ed.SetCurrentView(view);
        ed.UpdateScreen();
    }
}
