using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.PlottingServices;
using Autodesk.Civil.DatabaseServices;
using Autodesk.Civil.DatabaseServices.Styles;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;
using PlotType = Autodesk.AutoCAD.DatabaseServices.PlotType;
using static Civil3DMcpBridge.Common;

namespace Civil3DMcpBridge.Tools;

/// <summary>
/// Paper-space layouts, viewports, profile view bands, pipe profile labels, and PDF plotting (v0.5.0).
/// </summary>
internal static class SheetTools
{
    public static void Register()
    {
        ToolRegistry.Register("civil3d_list_layouts", ListLayouts);
        ToolRegistry.Register("civil3d_create_layout", CreateLayout);
        ToolRegistry.Register("civil3d_list_viewports", ListViewports);
        ToolRegistry.Register("civil3d_configure_viewport", ConfigureViewport);
        ToolRegistry.Register("civil3d_set_profile_view_bands", SetProfileViewBands);
        ToolRegistry.Register("civil3d_label_pipes_in_profile_view", LabelPipesInProfileView);
        ToolRegistry.Register("civil3d_plot_layout_pdf", PlotLayoutPdf);
    }

    private static object ListLayouts(JsonElement args)
    {
        var (doc, _) = DrawingContext.RequireActive();
        using var docLock = doc.LockDocument();
        using var tr = doc.Database.TransactionManager.StartTransaction();

        var dict = (DBDictionary)tr.GetObject(doc.Database.LayoutDictionaryId, OpenMode.ForRead);
        var activeLayout = LayoutManager.Current.CurrentLayout;
        var layouts = new List<object>();

        foreach (DBDictionaryEntry entry in dict)
        {
            if (tr.GetObject(entry.Value, OpenMode.ForRead) is not Layout layout) continue;
            var vpCount = 0;
            if (!layout.ModelType)
            {
                var btr = (BlockTableRecord)tr.GetObject(layout.BlockTableRecordId, OpenMode.ForRead);
                foreach (ObjectId id in btr)
                    if (tr.GetObject(id, OpenMode.ForRead) is Viewport vp && vp.Number > 1)
                        vpCount++;
            }
            layouts.Add(new
            {
                name = layout.LayoutName,
                handle = HandleOf(layout),
                tabOrder = layout.TabOrder,
                isModel = layout.ModelType,
                isCurrent = string.Equals(layout.LayoutName, activeLayout, StringComparison.OrdinalIgnoreCase),
                plotDevice = layout.PlotConfigurationName,
                mediaName = layout.CanonicalMediaName,
                paperWidth = R(layout.PlotPaperSize.X, 2),
                paperHeight = R(layout.PlotPaperSize.Y, 2),
                viewportCount = vpCount,
            });
        }

        tr.Commit();
        var sorted = layouts.OrderBy(l => (int)l.GetType().GetProperty("tabOrder")!.GetValue(l)!).ToList();
        return new { count = sorted.Count, currentLayout = activeLayout, layouts = sorted };
    }

    private static object CreateLayout(JsonElement args)
    {
        var name = args.GetRequiredString("name").Trim();
        var templateLayout = args.GetOptionalString("template_layout");
        var plotDevice = args.GetOptionalString("plot_device");
        var mediaName = args.GetOptionalString("media_name");
        var createVp = args.GetOptionalBool("create_viewport", false);

        var (doc, _) = DrawingContext.RequireActive();
        using var docLock = doc.LockDocument();
        var lm = LayoutManager.Current;

        if (!lm.GetLayoutId(name).IsNull)
            throw new ToolException($"layout '{name}' already exists");

        ObjectId layoutId;
        if (!string.IsNullOrWhiteSpace(templateLayout))
        {
            if (lm.GetLayoutId(templateLayout).IsNull)
                throw new ToolException($"template_layout '{templateLayout}' not found");
            lm.CloneLayout(templateLayout, name, lm.LayoutCount);
            layoutId = lm.GetLayoutId(name);
        }
        else
        {
            layoutId = lm.CreateLayout(name);
        }

        string? vpHandle = null;
        using var tr = doc.Database.TransactionManager.StartTransaction();
        var layout = (Layout)tr.GetObject(layoutId, OpenMode.ForWrite);

        if (!string.IsNullOrWhiteSpace(plotDevice) || !string.IsNullOrWhiteSpace(mediaName))
        {
            var psv = PlotSettingsValidator.Current;
            using var ps = new PlotSettings(layout.ModelType);
            ps.CopyFrom(layout);
            var dev = !string.IsNullOrWhiteSpace(plotDevice) ? plotDevice : (string.IsNullOrWhiteSpace(ps.PlotConfigurationName) ? "DWG To PDF.pc3" : ps.PlotConfigurationName);
            psv.RefreshLists(ps);
            if (!string.IsNullOrWhiteSpace(mediaName))
                psv.SetPlotConfigurationName(ps, dev, mediaName);
            else
                psv.SetPlotConfigurationName(ps, dev, null);
            layout.CopyFrom(ps);
        }

        if (createVp)
        {
            var vpW = args.GetOptionalDouble("vp_width", 700.0);
            var vpH = args.GetOptionalDouble("vp_height", 480.0);
            var vpCenter = TryReadXY(args, "vp_center") ?? new Point2d(vpW / 2.0 + 20.0, vpH / 2.0 + 20.0);
            var modelCenter = TryReadXY(args, "model_center");
            var scale = args.TryGetProperty("scale", out var sp) && sp.ValueKind == JsonValueKind.Number
                ? sp.GetDouble() : (double?)null;

            var btr = (BlockTableRecord)tr.GetObject(layout.BlockTableRecordId, OpenMode.ForWrite);
            var vp = new Viewport
            {
                CenterPoint = new Point3d(vpCenter.X, vpCenter.Y, 0),
                Width = vpW,
                Height = vpH,
            };
            btr.AppendEntity(vp);
            tr.AddNewlyCreatedDBObject(vp, true);
            vp.On = true;
            if (modelCenter.HasValue) vp.ViewCenter = modelCenter.Value;
            if (scale.HasValue && scale.Value > 0) vp.CustomScale = scale.Value;
            vpHandle = HandleOf(vp);
        }

        tr.Commit();
        return new
        {
            created = true,
            name,
            clonedFrom = templateLayout,
            viewportHandle = vpHandle,
        };
    }

    private static object ListViewports(JsonElement args)
    {
        var layoutName = args.GetRequiredString("layout");
        var (doc, _) = DrawingContext.RequireActive();
        using var docLock = doc.LockDocument();
        using var tr = doc.Database.TransactionManager.StartTransaction();

        var layoutId = LayoutManager.Current.GetLayoutId(layoutName);
        if (layoutId.IsNull) throw new ToolException($"layout '{layoutName}' not found");
        var layout = (Layout)tr.GetObject(layoutId, OpenMode.ForRead);
        if (layout.ModelType) throw new ToolException("'Model' is not a Paper Space layout");

        var btr = (BlockTableRecord)tr.GetObject(layout.BlockTableRecordId, OpenMode.ForRead);
        var vps = new List<object>();
        foreach (ObjectId id in btr)
        {
            if (tr.GetObject(id, OpenMode.ForRead) is not Viewport vp || vp.Number <= 1) continue;
            vps.Add(new
            {
                handle = HandleOf(vp),
                number = vp.Number,
                layer = vp.Layer,
                paperCenter = new { x = R(vp.CenterPoint.X), y = R(vp.CenterPoint.Y) },
                width = R(vp.Width),
                height = R(vp.Height),
                viewCenter = new { x = R(vp.ViewCenter.X), y = R(vp.ViewCenter.Y) },
                viewHeight = R(vp.ViewHeight),
                customScale = R(vp.CustomScale, 6),
                twistDeg = R(vp.TwistAngle * 180.0 / Math.PI, 4),
                locked = vp.Locked,
                on = vp.On,
            });
        }

        tr.Commit();
        return new { layout = layout.LayoutName, count = vps.Count, viewports = vps };
    }

    private static object ConfigureViewport(JsonElement args)
    {
        var handle = args.GetRequiredString("handle");
        var (doc, civDoc) = DrawingContext.RequireActive();
        using var docLock = doc.LockDocument();
        using var tr = doc.Database.TransactionManager.StartTransaction();

        var id = RequireHandle(doc.Database, handle);
        if (tr.GetObject(id, OpenMode.ForWrite) is not Viewport vp)
            throw new ToolException($"handle '{handle}' is not a Viewport");

        var wasLocked = vp.Locked;
        if (wasLocked) vp.Locked = false;

        var zoomAlign = args.GetOptionalString("zoom_alignment");
        if (!string.IsNullOrWhiteSpace(zoomAlign))
        {
            var al = Helpers.RequireAlignment(tr, civDoc, zoomAlign);
            var ext = al.GeometricExtents;
            vp.ViewTarget = new Point3d((ext.MinPoint.X + ext.MaxPoint.X) / 2.0, (ext.MinPoint.Y + ext.MaxPoint.Y) / 2.0, 0);
            vp.ViewCenter = Point2d.Origin;
            var dx = Math.Max(ext.MaxPoint.X - ext.MinPoint.X, 1.0);
            var dy = Math.Max(ext.MaxPoint.Y - ext.MinPoint.Y, 1.0);
            var aspect = vp.Width / Math.Max(vp.Height, 1e-6);
            vp.ViewHeight = Math.Max(dy, dx / aspect) * 1.15;
        }

        if (TryReadXY(args, "model_center") is { } mc)
        {
            vp.ViewTarget = new Point3d(mc.X, mc.Y, 0);
            vp.ViewCenter = Point2d.Origin;
        }
        if (args.TryGetProperty("view_height", out var vh) && vh.ValueKind == JsonValueKind.Number)
            vp.ViewHeight = vh.GetDouble();
        if (args.TryGetProperty("scale", out var sc) && sc.ValueKind == JsonValueKind.Number)
            vp.CustomScale = sc.GetDouble();
        if (args.TryGetProperty("twist_deg", out var td) && td.ValueKind == JsonValueKind.Number)
            vp.TwistAngle = td.GetDouble() * Math.PI / 180.0;

        var wantLock = args.TryGetProperty("locked", out var lk) && (lk.ValueKind == JsonValueKind.True || lk.ValueKind == JsonValueKind.False)
            ? lk.GetBoolean()
            : wasLocked;
        vp.Locked = wantLock;

        tr.Commit();
        return new
        {
            handle = HandleOf(vp),
            customScale = R(vp.CustomScale, 6),
            viewHeight = R(vp.ViewHeight),
            twistDeg = R(vp.TwistAngle * 180.0 / Math.PI, 4),
            locked = vp.Locked,
        };
    }

    private static object SetProfileViewBands(JsonElement args)
    {
        var alignmentName = args.GetRequiredString("alignment");
        var pvName = args.GetOptionalString("profile_view");
        var bandSetStyle = args.GetOptionalString("band_set_style");

        var (doc, civDoc) = DrawingContext.RequireActive();
        using var docLock = doc.LockDocument();
        using var tr = doc.Database.TransactionManager.StartTransaction();

        var al = Helpers.RequireAlignment(tr, civDoc, alignmentName);
        var pv = FindProfileView(tr, al, pvName, OpenMode.ForWrite);

        if (!string.IsNullOrWhiteSpace(bandSetStyle))
        {
            var styleId = StyleTools.FindStyle(civDoc.Styles.ProfileViewBandSetStyles, bandSetStyle);
            pv.Bands.ImportBandSetStyle(styleId);
        }

        var bottomItems = pv.Bands.GetBottomBandItems();
        var topItems = pv.Bands.GetTopBandItems();
        var updatedRows = 0;

        foreach (var row in args.GetOptionalArray("rows"))
        {
            var idx = row.GetRequiredInt("band_index");
            var loc = (row.GetOptionalString("location") ?? "bottom").ToLowerInvariant();
            var items = loc == "top" ? topItems : bottomItems;
            if (idx < 0 || idx >= items.Count)
                throw new ToolException($"{loc} band_index {idx} out of range (count={items.Count})");

            var p1Name = row.GetOptionalString("profile1");
            var p2Name = row.GetOptionalString("profile2");
            if (!string.IsNullOrWhiteSpace(p1Name))
                items[idx].Profile1Id = ProfileTools.FindProfile(tr, civDoc, alignmentName, p1Name).ObjectId;
            if (!string.IsNullOrWhiteSpace(p2Name))
                items[idx].Profile2Id = ProfileTools.FindProfile(tr, civDoc, alignmentName, p2Name).ObjectId;
            updatedRows++;
        }

        if (updatedRows > 0)
        {
            pv.Bands.SetBottomBandItems(bottomItems);
            pv.Bands.SetTopBandItems(topItems);
        }

        var bottomSummary = new List<object>();
        for (var i = 0; i < bottomItems.Count; i++)
        {
            bottomSummary.Add(new
            {
                index = i,
                bandType = bottomItems[i].BandType.ToString(),
                profile1 = SafeObjectName(tr, bottomItems[i].Profile1Id),
                profile2 = SafeObjectName(tr, bottomItems[i].Profile2Id),
            });
        }

        tr.Commit();
        return new
        {
            alignment = al.Name,
            profileView = pv.Name,
            bandSetStyleImported = bandSetStyle,
            updatedRows,
            bottomBandCount = bottomItems.Count,
            topBandCount = topItems.Count,
            bottomBands = bottomSummary,
        };
    }

    private static object LabelPipesInProfileView(JsonElement args)
    {
        var alignmentName = args.GetRequiredString("alignment");
        var pvName = args.GetOptionalString("profile_view");
        var networkName = args.GetRequiredString("network");
        var pipeStyleName = args.GetOptionalString("pipe_label_style");
        var structStyleName = args.GetOptionalString("structure_label_style");
        var projectParts = args.GetOptionalBool("project_parts", true);

        var (doc, civDoc) = DrawingContext.RequireActive();
        using var docLock = doc.LockDocument();
        using var tr = doc.Database.TransactionManager.StartTransaction();

        var al = Helpers.RequireAlignment(tr, civDoc, alignmentName);
        var pv = FindProfileView(tr, al, pvName, OpenMode.ForWrite);
        var net = PipeNetworkTools.FindNetworkByName(tr, civDoc, networkName)
            ?? throw new ToolException($"pipe network '{networkName}' not found");

        ObjectId pipeLabelStyleId = ObjectId.Null;
        ObjectId structLabelStyleId = ObjectId.Null;
        try { pipeLabelStyleId = StyleTools.FindStyle(civDoc.Styles.LabelStyles.PipeLabelStyles.PlanProfileLabelStyles, pipeStyleName); } catch { }
        try { structLabelStyleId = StyleTools.FindStyle(civDoc.Styles.LabelStyles.StructureLabelStyles.LabelStyles, structStyleName); } catch { }

        var projectedPipes = 0;
        var projectedStructures = 0;
        var labeledPipes = 0;
        var labeledStructures = 0;
        var notes = new List<string>();

        foreach (ObjectId pid in net.GetPipeIds())
        {
            var pipe = (Pipe)tr.GetObject(pid, OpenMode.ForWrite);
            if (projectParts)
            {
                try
                {
                    pipe.AddToProfileView(pv.ObjectId);
                    projectedPipes++;
                }
                catch { /* already in profile view */ }
            }

            if (!pipeLabelStyleId.IsNull)
            {
                foreach (ObjectId partInPvId in pipe.GetProfileViewsDisplayingMe())
                {
                    if (partInPvId != pv.ObjectId) continue;
                    if (TryCreateProfilePartLabel(pipe, pv.ObjectId, pipeLabelStyleId))
                        labeledPipes++;
                }
            }
        }

        foreach (ObjectId sid in net.GetStructureIds())
        {
            var st = (Structure)tr.GetObject(sid, OpenMode.ForWrite);
            if (projectParts)
            {
                try
                {
                    st.AddToProfileView(pv.ObjectId);
                    projectedStructures++;
                }
                catch { /* already in profile view */ }
            }

            if (!structLabelStyleId.IsNull)
            {
                foreach (ObjectId partInPvId in st.GetProfileViewsDisplayingMe())
                {
                    if (partInPvId != pv.ObjectId) continue;
                    if (TryCreateProfilePartLabel(st, pv.ObjectId, structLabelStyleId))
                        labeledStructures++;
                }
            }
        }

        if (pipeLabelStyleId.IsNull && structLabelStyleId.IsNull)
            notes.Add("no pipe/structure profile label styles found in drawing; parts were projected without labels");

        tr.Commit();
        return new
        {
            alignment = al.Name,
            profileView = pv.Name,
            network = net.Name,
            projectedPipes,
            projectedStructures,
            labeledPipes,
            labeledStructures,
            notes,
        };
    }

    private static object PlotLayoutPdf(JsonElement args)
    {
        var outputPath = args.GetRequiredString("output_path").Trim();
        if (!outputPath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            outputPath += ".pdf";

        var layoutName = args.GetOptionalString("layout");
        var plotDevice = args.GetOptionalString("plot_device") ?? "DWG To PDF.pc3";
        var mediaName = args.GetOptionalString("media_name");
        var plotArea = (args.GetOptionalString("plot_area") ?? "layout").ToLowerInvariant();
        var styleSheet = args.GetOptionalString("style_sheet");
        var landscape = args.TryGetProperty("landscape", out var ls) && (ls.ValueKind == JsonValueKind.True || ls.ValueKind == JsonValueKind.False)
            ? ls.GetBoolean()
            : (bool?)null;

        var outDir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);

        var (doc, _) = DrawingContext.RequireActive();
        using var docLock = doc.LockDocument();

        var prevBgPlot = AcadApp.GetSystemVariable("BACKGROUNDPLOT");
        var lm = LayoutManager.Current;
        var prevLayout = lm.CurrentLayout;

        try
        {
            AcadApp.SetSystemVariable("BACKGROUNDPLOT", (short)0);

            var targetLayout = string.IsNullOrWhiteSpace(layoutName) ? prevLayout : layoutName;
            var layoutId = lm.GetLayoutId(targetLayout);
            if (layoutId.IsNull) throw new ToolException($"layout '{targetLayout}' not found");

            if (!string.Equals(lm.CurrentLayout, targetLayout, StringComparison.OrdinalIgnoreCase))
                lm.CurrentLayout = targetLayout;

            using var tr = doc.Database.TransactionManager.StartTransaction();
            var layout = (Layout)tr.GetObject(layoutId, OpenMode.ForRead);

            using var ps = new PlotSettings(layout.ModelType);
            ps.CopyFrom(layout);

            var psv = PlotSettingsValidator.Current;
            psv.RefreshLists(ps);
            psv.SetPlotConfigurationName(ps, plotDevice, string.IsNullOrWhiteSpace(mediaName) ? null : mediaName);

            if (!string.IsNullOrWhiteSpace(styleSheet))
            {
                try { psv.SetCurrentStyleSheet(ps, styleSheet); } catch { }
            }
            if (landscape.HasValue)
            {
                psv.SetPlotRotation(ps, landscape.Value ? PlotRotation.Degrees090 : PlotRotation.Degrees000);
            }

            if (plotArea == "extents" || (layout.ModelType && plotArea == "layout"))
            {
                psv.SetPlotType(ps, PlotType.Extents);
                psv.SetUseStandardScale(ps, true);
                psv.SetStdScaleType(ps, StdScaleType.ScaleToFit);
                psv.SetPlotCentered(ps, true);
            }
            else if (plotArea == "window")
            {
                var w = new List<double>();
                foreach (var v in args.GetRequiredArray("window")) w.Add(v.GetDouble());
                if (w.Count != 4) throw new ToolException("'window' must be [minX, minY, maxX, maxY]");
                psv.SetPlotWindowArea(ps, new Extents2d(Math.Min(w[0], w[2]), Math.Min(w[1], w[3]), Math.Max(w[0], w[2]), Math.Max(w[1], w[3])));
                psv.SetPlotType(ps, PlotType.Window);
                psv.SetUseStandardScale(ps, true);
                psv.SetStdScaleType(ps, StdScaleType.ScaleToFit);
                psv.SetPlotCentered(ps, true);
            }
            else
            {
                psv.SetPlotType(ps, PlotType.Layout);
            }

            using var pi = new PlotInfo { Layout = layout.ObjectId, OverrideSettings = ps };
            using var piv = new PlotInfoValidator { MediaMatchingPolicy = MatchingPolicy.MatchEnabled };
            piv.Validate(pi);

            if (PlotFactory.ProcessPlotState != ProcessPlotState.NotPlotting)
                throw new ToolException("another plot job is already in progress in Civil 3D");

            using var pe = PlotFactory.CreatePublishEngine();
            pe.BeginPlot(null, null);
            pe.BeginDocument(pi, doc.Name, null, 1, true, outputPath);
            using var ppi = new PlotPageInfo();
            pe.BeginPage(ppi, pi, true, null);
            pe.BeginGenerateGraphics(null);
            pe.EndGenerateGraphics(null);
            pe.EndPage(null);
            pe.EndDocument(null);
            pe.EndPlot(null);

            tr.Commit();
            return new
            {
                plotted = File.Exists(outputPath),
                outputPath,
                layout = targetLayout,
                plotDevice,
                plotArea,
                sizeBytes = File.Exists(outputPath) ? new FileInfo(outputPath).Length : 0,
            };
        }
        finally
        {
            try { AcadApp.SetSystemVariable("BACKGROUNDPLOT", prevBgPlot); } catch { }
            try
            {
                if (!string.Equals(lm.CurrentLayout, prevLayout, StringComparison.OrdinalIgnoreCase))
                    lm.CurrentLayout = prevLayout;
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static ProfileView FindProfileView(Transaction tr, Alignment al, string? pvName, OpenMode mode)
    {
        ProfileView? first = null;
        foreach (ObjectId id in al.GetProfileViewIds())
        {
            if (tr.GetObject(id, mode) is not ProfileView pv) continue;
            first ??= pv;
            if (string.IsNullOrWhiteSpace(pvName)) return pv;
            if (string.Equals(pv.Name, pvName, StringComparison.OrdinalIgnoreCase)) return pv;
        }
        if (first is not null && string.IsNullOrWhiteSpace(pvName)) return first;
        throw new ToolException(
            string.IsNullOrWhiteSpace(pvName)
                ? $"no profile views found on alignment '{al.Name}'"
                : $"profile view '{pvName}' not found on alignment '{al.Name}'");
    }

    private static Point2d? TryReadXY(JsonElement args, string prop)
    {
        if (!args.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.Array) return null;
        var vals = new List<double>();
        foreach (var v in el.EnumerateArray()) vals.Add(v.GetDouble());
        return vals.Count >= 2 ? new Point2d(vals[0], vals[1]) : null;
    }

    private static string? SafeObjectName(Transaction tr, ObjectId id)
    {
        if (id.IsNull) return null;
        try
        {
            var obj = tr.GetObject(id, OpenMode.ForRead);
            return obj.GetType().GetProperty("Name")?.GetValue(obj) as string;
        }
        catch { return null; }
    }

    private static bool TryCreateProfilePartLabel(Part part, ObjectId profileViewId, ObjectId labelStyleId)
    {
        try
        {
            // Locate ProfileViewPart corresponding to this part in the profile view, then call
            // NetworkPartProfileLabel.Create via reflection for 2025/2026/2027 compatibility.
            var labelType = typeof(Part).Assembly.GetType("Autodesk.Civil.DatabaseServices.PipeProfileLabel")
                ?? typeof(Part).Assembly.GetType("Autodesk.Civil.DatabaseServices.StructureProfileLabel");
            if (part is Structure)
                labelType = typeof(Part).Assembly.GetType("Autodesk.Civil.DatabaseServices.StructureProfileLabel");
            if (labelType is null) return false;

            var create2 = labelType.GetMethod("Create", new[] { typeof(ObjectId), typeof(ObjectId) });
            if (create2 is not null)
            {
                create2.Invoke(null, new object[] { profileViewId, labelStyleId });
                return true;
            }
            var create3 = labelType.GetMethod("Create", new[] { typeof(ObjectId), typeof(ObjectId), typeof(ObjectId) });
            if (create3 is not null)
            {
                create3.Invoke(null, new object[] { profileViewId, part.ObjectId, labelStyleId });
                return true;
            }
        }
        catch { }
        return false;
    }
}
