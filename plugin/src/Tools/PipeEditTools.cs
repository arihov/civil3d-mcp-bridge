using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil.DatabaseServices;
using Autodesk.Civil.DatabaseServices.Styles;
using Surface = Autodesk.Civil.DatabaseServices.Surface;
using static Civil3DMcpBridge.Common;

namespace Civil3DMcpBridge.Tools;

/// <summary>
/// Full gravity pipe-network creation, editing, and hydraulic/cover audit tools (v0.5.0).
/// </summary>
internal static class PipeEditTools
{
    public static void Register()
    {
        ToolRegistry.Register("civil3d_create_pipe_network", CreatePipeNetwork);
        ToolRegistry.Register("civil3d_add_structure", AddStructure);
        ToolRegistry.Register("civil3d_add_pipe", AddPipe);
        ToolRegistry.Register("civil3d_edit_pipe", EditPipe);
        ToolRegistry.Register("civil3d_check_pipe_network_hydraulics", CheckPipeHydraulics);
    }

    private static object CreatePipeNetwork(JsonElement args)
    {
        var name = args.GetRequiredString("name");
        var partsListName = args.GetOptionalString("parts_list");
        var refSurfaceName = args.GetOptionalString("reference_surface");
        var refAlignName = args.GetOptionalString("reference_alignment");
        var layer = args.GetOptionalString("layer");

        var (doc, civDoc) = DrawingContext.RequireActive();
        using var docLock = doc.LockDocument();
        using var tr = doc.Database.TransactionManager.StartTransaction();

        if (PipeNetworkTools.FindNetworkByName(tr, civDoc, name) is not null)
            throw new ToolException($"pipe network '{name}' already exists");

        var partsList = PipeNetworkTools.ResolvePartsList(tr, civDoc, partsListName);
        var nameRef = name;
        var netId = Network.Create(civDoc, ref nameRef);
        var net = (Network)tr.GetObject(netId, OpenMode.ForWrite);
        net.PartsListId = partsList.ObjectId;

        if (!string.IsNullOrWhiteSpace(refSurfaceName))
            net.ReferenceSurfaceId = RequireSurface<Surface>(tr, civDoc, refSurfaceName).ObjectId;
        if (!string.IsNullOrWhiteSpace(refAlignName))
            net.ReferenceAlignmentId = Helpers.RequireAlignment(tr, civDoc, refAlignName).ObjectId;
        if (!string.IsNullOrWhiteSpace(layer))
        {
            EnsureLayer(tr, doc.Database, layer);
            net.Layer = layer;
        }

        tr.Commit();
        return new
        {
            created = true,
            name = net.Name,
            handle = HandleOf(net),
            partsList = partsList.Name,
            referenceSurface = refSurfaceName,
            referenceAlignment = refAlignName,
        };
    }

    private static object AddStructure(JsonElement args)
    {
        var netName = args.GetRequiredString("network");
        var x = args.GetRequiredDouble("x");
        var y = args.GetRequiredDouble("y");
        var familyName = args.GetOptionalString("structure_family");
        var rotDeg = args.GetOptionalDouble("rotation_deg", 0.0);
        var customName = args.GetOptionalString("name");

        var (doc, civDoc) = DrawingContext.RequireActive();
        using var docLock = doc.LockDocument();
        using var tr = doc.Database.TransactionManager.StartTransaction();

        var existing = PipeNetworkTools.FindNetworkByName(tr, civDoc, netName)
            ?? throw new ToolException($"pipe network '{netName}' not found");
        var net = (Network)tr.GetObject(existing.ObjectId, OpenMode.ForWrite);
        var partsList = !net.PartsListId.IsNull
            ? (PartsList)tr.GetObject(net.PartsListId, OpenMode.ForRead)
            : PipeNetworkTools.ResolveDefaultPartsList(tr, civDoc);

        var (famId, sizeId, famLabel, sizeLabel) = PipeNetworkTools.FindStructureSize(tr, partsList, familyName);

        var z = args.TryGetProperty("rim_elevation", out var rimProp) && rimProp.ValueKind == JsonValueKind.Number
            ? rimProp.GetDouble() : 0.0;
        var pos = new Point3d(x, y, z);

        ObjectId sid = ObjectId.Null;
        net.AddStructure(famId, sizeId, pos, rotDeg * Math.PI / 180.0, ref sid, true);
        var st = (Structure)tr.GetObject(sid, OpenMode.ForWrite);

        if (!string.IsNullOrWhiteSpace(customName)) st.Name = customName;
        if (args.TryGetProperty("rim_elevation", out var rim) && rim.ValueKind == JsonValueKind.Number)
        {
            st.AutomaticRimSurfaceAdjustment = false;
            st.RimElevation = rim.GetDouble();
        }
        if (args.TryGetProperty("sump_elevation", out var sump) && sump.ValueKind == JsonValueKind.Number)
        {
            st.ControlSumpBy = StructureControlSumpType.ByElevation;
            st.SumpElevation = sump.GetDouble();
        }

        tr.Commit();
        return new
        {
            network = net.Name,
            name = st.Name,
            handle = HandleOf(st),
            x = R(st.Position.X),
            y = R(st.Position.Y),
            rimElevation = R(st.RimElevation),
            sumpElevation = R(st.SumpElevation),
            structureFamily = famLabel,
            structureSize = sizeLabel,
        };
    }

    private static object AddPipe(JsonElement args)
    {
        var netName = args.GetRequiredString("network");
        var diameterMm = args.GetOptionalDouble("diameter_mm", 600.0);
        var pipeFamily = args.GetOptionalString("pipe_family");
        var startStructName = args.GetOptionalString("start_structure");
        var endStructName = args.GetOptionalString("end_structure");
        var customName = args.GetOptionalString("name");

        var (doc, civDoc) = DrawingContext.RequireActive();
        using var docLock = doc.LockDocument();
        using var tr = doc.Database.TransactionManager.StartTransaction();

        var existing = PipeNetworkTools.FindNetworkByName(tr, civDoc, netName)
            ?? throw new ToolException($"pipe network '{netName}' not found");
        var net = (Network)tr.GetObject(existing.ObjectId, OpenMode.ForWrite);
        var partsList = !net.PartsListId.IsNull
            ? (PartsList)tr.GetObject(net.PartsListId, OpenMode.ForRead)
            : PipeNetworkTools.ResolveDefaultPartsList(tr, civDoc);

        var (famId, sizeId, famLabel, sizeLabel) = PipeNetworkTools.FindPipeSize(tr, partsList, pipeFamily, diameterMm);

        Structure? sStart = !string.IsNullOrWhiteSpace(startStructName) ? FindStructure(tr, net, startStructName) : null;
        Structure? sEnd = !string.IsNullOrWhiteSpace(endStructName) ? FindStructure(tr, net, endStructName) : null;

        Point3d pStart;
        if (TryReadXYZ(args, "start_xyz") is { } sxyz)
            pStart = sxyz;
        else if (sStart is not null)
            pStart = new Point3d(sStart.Position.X, sStart.Position.Y, args.GetOptionalDouble("start_invert", sStart.SumpElevation));
        else
            throw new ToolException("provide 'start_xyz' or 'start_structure'");

        Point3d pEnd;
        if (TryReadXYZ(args, "end_xyz") is { } exyz)
            pEnd = exyz;
        else if (sEnd is not null)
            pEnd = new Point3d(sEnd.Position.X, sEnd.Position.Y, args.GetOptionalDouble("end_invert", sEnd.SumpElevation));
        else
            throw new ToolException("provide 'end_xyz' or 'end_structure'");

        if (args.TryGetProperty("start_invert", out var si) && si.ValueKind == JsonValueKind.Number)
            pStart = new Point3d(pStart.X, pStart.Y, si.GetDouble());
        if (args.TryGetProperty("end_invert", out var ei) && ei.ValueKind == JsonValueKind.Number)
            pEnd = new Point3d(pEnd.X, pEnd.Y, ei.GetDouble());

        var len2d = Math.Sqrt(Math.Pow(pEnd.X - pStart.X, 2) + Math.Pow(pEnd.Y - pStart.Y, 2));
        if (len2d < 1e-4) throw new ToolException("start and end pipe coordinates are identical");

        ObjectId pid = ObjectId.Null;
        net.AddLinePipe(famId, sizeId, new LineSegment3d(pStart, pEnd), ref pid, true);
        var pipe = (Pipe)tr.GetObject(pid, OpenMode.ForWrite);
        if (!string.IsNullOrWhiteSpace(customName)) pipe.Name = customName;
        if (sStart is not null) try { pipe.ConnectToStructure(ConnectorPositionType.Start, sStart.ObjectId, true); } catch { }
        if (sEnd is not null) try { pipe.ConnectToStructure(ConnectorPositionType.End, sEnd.ObjectId, true); } catch { }

        // Ensure explicit inverts stick after structure snap.
        pipe.StartPoint = pStart;
        pipe.EndPoint = pEnd;

        tr.Commit();
        return new
        {
            network = net.Name,
            name = pipe.Name,
            handle = HandleOf(pipe),
            length = R(pipe.Length3DToInsideEdge),
            innerDiameterMm = R(pipe.InnerDiameterOrWidth * 1000.0, 1),
            startInvert = R(pipe.StartPoint.Z),
            endInvert = R(pipe.EndPoint.Z),
            slopePct = R(pipe.Slope * 100.0, 3),
            pipeFamily = famLabel,
            pipeSize = sizeLabel,
            connectedStart = sStart?.Name,
            connectedEnd = sEnd?.Name,
        };
    }

    private static object EditPipe(JsonElement args)
    {
        var netName = args.GetRequiredString("network");
        var pipeName = args.GetRequiredString("pipe");
        var holdEnd = (args.GetOptionalString("hold_end") ?? "start").ToLowerInvariant();

        var (doc, civDoc) = DrawingContext.RequireActive();
        using var docLock = doc.LockDocument();
        using var tr = doc.Database.TransactionManager.StartTransaction();

        var net = PipeNetworkTools.FindNetworkByName(tr, civDoc, netName)
            ?? throw new ToolException($"pipe network '{netName}' not found");
        var pipe = FindPipe(tr, net, pipeName, OpenMode.ForWrite);

        var sp = pipe.StartPoint;
        var ep = pipe.EndPoint;
        var len2d = Math.Sqrt(Math.Pow(ep.X - sp.X, 2) + Math.Pow(ep.Y - sp.Y, 2));

        if (args.TryGetProperty("start_invert", out var si) && si.ValueKind == JsonValueKind.Number)
            sp = new Point3d(sp.X, sp.Y, si.GetDouble());
        if (args.TryGetProperty("end_invert", out var ei) && ei.ValueKind == JsonValueKind.Number)
            ep = new Point3d(ep.X, ep.Y, ei.GetDouble());

        if (args.TryGetProperty("slope_pct", out var sl) && sl.ValueKind == JsonValueKind.Number)
        {
            var s = sl.GetDouble() / 100.0;
            if (holdEnd == "end")
                sp = new Point3d(sp.X, sp.Y, ep.Z + s * len2d);
            else
                ep = new Point3d(ep.X, ep.Y, sp.Z - s * len2d);
        }

        pipe.StartPoint = sp;
        pipe.EndPoint = ep;

        string? swappedSize = null;
        if (args.TryGetProperty("diameter_mm", out var dm) && dm.ValueKind == JsonValueKind.Number)
        {
            var partsList = !net.PartsListId.IsNull
                ? (PartsList)tr.GetObject(net.PartsListId, OpenMode.ForRead)
                : PipeNetworkTools.ResolveDefaultPartsList(tr, civDoc);
            var (famId, sizeId, _, sizeLabel) = PipeNetworkTools.FindPipeSize(tr, partsList, pipe.PartFamilyName, dm.GetDouble());
            pipe.SwapPartFamilyAndSize(famId, sizeId);
            swappedSize = sizeLabel;
        }

        tr.Commit();
        return new
        {
            network = net.Name,
            pipe = pipe.Name,
            handle = HandleOf(pipe),
            startInvert = R(pipe.StartPoint.Z),
            endInvert = R(pipe.EndPoint.Z),
            slopePct = R(pipe.Slope * 100.0, 3),
            innerDiameterMm = R(pipe.InnerDiameterOrWidth * 1000.0, 1),
            swappedSize,
        };
    }

    private static object CheckPipeHydraulics(JsonElement args)
    {
        var netName = args.GetRequiredString("network");
        var surfaceName = args.GetOptionalString("surface");
        var manningN = args.GetOptionalDouble("manning_n", 0.013);
        var minCover = args.GetOptionalDouble("min_cover_m", 0.9);
        var maxCover = args.GetOptionalDouble("max_cover_m", 6.0);
        var minVel = args.GetOptionalDouble("min_velocity_ms", 0.75);
        var maxVel = args.GetOptionalDouble("max_velocity_ms", 4.5);
        var minSlopePct = args.GetOptionalDouble("min_slope_pct", 0.5);

        if (manningN <= 0) throw new ToolException("'manning_n' must be positive");

        var (doc, civDoc) = DrawingContext.RequireActive();
        using var docLock = doc.LockDocument();
        using var tr = doc.Database.TransactionManager.StartTransaction();

        var net = PipeNetworkTools.FindNetworkByName(tr, civDoc, netName)
            ?? throw new ToolException($"pipe network '{netName}' not found");

        Surface? surf = null;
        if (!string.IsNullOrWhiteSpace(surfaceName))
            surf = RequireSurface<Surface>(tr, civDoc, surfaceName);
        else if (!net.ReferenceSurfaceId.IsNull)
            surf = tr.GetObject(net.ReferenceSurfaceId, OpenMode.ForRead) as Surface;

        var rows = new List<object>();
        var flaggedCount = 0;

        foreach (ObjectId pid in net.GetPipeIds())
        {
            var p = (Pipe)tr.GetObject(pid, OpenMode.ForRead);
            var d = p.InnerDiameterOrWidth;
            var outerD = p.OuterDiameterOrWidth > 0 ? p.OuterDiameterOrWidth : d;
            var slopeAbs = Math.Abs(p.Slope);
            var slopePct = slopeAbs * 100.0;

            // Manning full-flow circular pipe: A = pi D^2 / 4, R = D / 4
            var area = Math.PI * d * d / 4.0;
            var rHyd = d / 4.0;
            var vFull = slopeAbs > 0 && d > 0 ? (1.0 / manningN) * Math.Pow(rHyd, 2.0 / 3.0) * Math.Sqrt(slopeAbs) : 0.0;
            var qFull = area * vFull;

            var flags = new List<string>();
            if (p.Slope <= 0) flags.Add("adverse_or_flat_slope");
            else if (slopePct < minSlopePct) flags.Add($"slope_below_min({R(slopePct, 2)}%<{minSlopePct}%)");
            if (vFull < minVel) flags.Add($"velocity_below_self_cleansing({R(vFull, 2)}<{minVel}m/s)");
            if (vFull > maxVel) flags.Add($"velocity_exceeds_scour_limit({R(vFull, 2)}>{maxVel}m/s)");

            double? minCoverFound = null, maxCoverFound = null;
            if (surf is not null)
            {
                var pts = new[]
                {
                    p.StartPoint,
                    new Point3d((p.StartPoint.X + p.EndPoint.X) / 2.0, (p.StartPoint.Y + p.EndPoint.Y) / 2.0, (p.StartPoint.Z + p.EndPoint.Z) / 2.0),
                    p.EndPoint,
                };
                var covers = new List<double>();
                foreach (var pt in pts)
                {
                    var eg = TryElevation(surf, pt.X, pt.Y);
                    if (eg.HasValue)
                    {
                        var crown = pt.Z + outerD / 2.0; // StartPoint/EndPoint are pipe centerline or invert; conservative crown check
                        covers.Add(eg.Value - crown);
                    }
                }
                if (covers.Count > 0)
                {
                    minCoverFound = covers.Min();
                    maxCoverFound = covers.Max();
                    if (minCoverFound < minCover) flags.Add($"cover_below_min({R(minCoverFound.Value, 2)}m<{minCover}m)");
                    if (maxCoverFound > maxCover) flags.Add($"cover_above_max({R(maxCoverFound.Value, 2)}m>{maxCover}m)");
                }
            }

            if (flags.Count > 0) flaggedCount++;
            rows.Add(new
            {
                pipe = p.Name,
                handle = HandleOf(p),
                innerDiameterMm = R(d * 1000.0, 1),
                length_m = R(p.Length3DToInsideEdge, 2),
                slopePct = R(p.Slope * 100.0, 3),
                fullVelocity_ms = R(vFull, 3),
                fullCapacity_m3s = R(qFull, 4),
                fullCapacity_Ls = R(qFull * 1000.0, 1),
                minCover_m = minCoverFound.HasValue ? R(minCoverFound.Value, 2) : (double?)null,
                maxCover_m = maxCoverFound.HasValue ? R(maxCoverFound.Value, 2) : (double?)null,
                status = flags.Count == 0 ? "PASS" : "FLAG",
                flags,
            });
        }

        tr.Commit();
        return new
        {
            network = net.Name,
            surface = surf?.Name,
            manningN,
            criteria = new { minCover_m = minCover, maxCover_m = maxCover, minVelocity_ms = minVel, maxVelocity_ms = maxVel, minSlopePct },
            pipeCount = rows.Count,
            flaggedCount,
            passedCount = rows.Count - flaggedCount,
            pipes = rows,
        };
    }

    private static Structure FindStructure(Transaction tr, Network net, string name)
    {
        foreach (ObjectId id in net.GetStructureIds())
        {
            var st = (Structure)tr.GetObject(id, OpenMode.ForRead);
            if (string.Equals(st.Name, name, StringComparison.OrdinalIgnoreCase)) return st;
        }
        throw new ToolException($"structure '{name}' not found in network '{net.Name}'");
    }

    private static Pipe FindPipe(Transaction tr, Network net, string name, OpenMode mode)
    {
        foreach (ObjectId id in net.GetPipeIds())
        {
            var p = (Pipe)tr.GetObject(id, mode);
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return p;
        }
        throw new ToolException($"pipe '{name}' not found in network '{net.Name}'");
    }

    private static Point3d? TryReadXYZ(JsonElement args, string prop)
    {
        if (!args.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.Array) return null;
        var v = new List<double>();
        foreach (var item in el.EnumerateArray()) v.Add(item.GetDouble());
        return v.Count >= 3 ? new Point3d(v[0], v[1], v[2]) : null;
    }
}
