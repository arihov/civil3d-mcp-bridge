# Changelog

## 0.5.0 - 2026-12-04 - Safe Writes, Roslyn C#, Sheets/PDF, Pipe Hydraulics & Corridor Transitions (161 tools)

### Platform & Safety
- **Fast busy-dialog guard**: `BridgeServer` now detects when Civil 3D is busy (modal dialog, active command, or grip edit) within `2.5s` (`busyTimeoutMs`, configurable per call) and returns HTTP `409 Conflict` immediately instead of hanging for 5 minutes.
- **Drawing Lock**: `civil3d_lock_drawing` pins operations to a named/active drawing so switching tabs cannot accidentally edit the wrong DWG; `civil3d_get_safety_status` reports lock, quiescence, and command state.
- **Atomic Dry-Run Preview**: `civil3d_preview_tool` executes any registered bridge tool inside an outer transaction, tracks appended/modified/erased object counts by type, and aborts the transaction cleanly so zero changes persist.
- **Visual Verification**: `civil3d_show_objects` selects handles and zooms the active viewport to their combined extents (or a `[minX, minY, maxX, maxY]` window).

### Live Roslyn C# Scripting (4 tools)
- `civil3d_run_csharp` compiles and runs C# snippets against the full AutoCAD & Civil 3D .NET API using Civil 3D's built-in Roslyn compiler inside a collectible `AssemblyLoadContext` (`dry_run=true` default with rollback + entity change counts + compiler diagnostics).
- `civil3d_save_script`, `civil3d_list_scripts`, `civil3d_run_saved_script` manage reusable C# scripts under `%LOCALAPPDATA%\Civil3DMcpBridge\scripts`.

### Corridor Transitions & Region Targets (5 tools)
- Typed Python MCP wrappers & models for `civil3d_list_corridor_transitions`, `civil3d_get_region_targets`, `civil3d_get_assembly_parameters`, `civil3d_add_corridor_transition_set`, and `civil3d_clear_region_target`.

### Sheets, Viewports, Profile Bands & PDF Plotting (7 tools)
- `civil3d_list_layouts`, `civil3d_create_layout` (supports cloning office template layouts & inserting scaled viewports), `civil3d_list_viewports`, `civil3d_configure_viewport`.
- `civil3d_set_profile_view_bands`, `civil3d_label_pipes_in_profile_view`, and `civil3d_plot_layout_pdf` (`DWG To PDF.pc3` with synchronous `BACKGROUNDPLOT=0` handling).

### Pipe Networks & Hydraulics (7 tools)
- Full gravity pipe network CRUD & audit: `civil3d_create_pipe_network`, `civil3d_add_structure`, `civil3d_add_pipe`, `civil3d_edit_pipe`, and `civil3d_check_pipe_network_hydraulics` (cover depth vs surface, Manning velocity/capacity, slope compliance).
- Pure-Python calculators (no Civil 3D needed): `calc_manning_pipe` (partial/full circular pipe capacity, velocity, Froude, auto-sizing) and `calc_rational_runoff` ($Q = CiA/360$ + Kirpich $t_c$).

### Styles & Drafting Power Tools (6 tools)
- `civil3d_copy_style`, `civil3d_create_hatch`, `civil3d_batch_edit_entities`, `civil3d_edit_layers`, `civil3d_audit_purge_drawing` (`dry_run=true` default), and `civil3d_read_external_dwg` (side-database read without opening the DWG).

## 0.4.0 - 2026-10-30 - Civil 3D 2027 support

### Platform
- **Civil 3D 2027 (.NET 10, R26.0)** build target; 2025 and 2026 stay on .NET 8.
  `plugin/Civil3DMcpBridge.csproj` takes `-p:C3DVersion=2025|2026|2027` (per-release
  `obj/` and `bin/` trees); `-p:C3DNet=net10.0-windows` covers 2026 after its .NET 10 update.
- **Multi-release bundle**: `Contents/<year>/Civil3DMcpBridge.dll` with one
  `RuntimeRequirements` block per release, deployed to the trusted
  `%APPDATA%\Autodesk\ApplicationPlugins` (works with SECURELOAD=1, no NETLOAD).
- **Side-by-side sessions**: per-release ports (7825/7826/7827, overflow 7840-7859),
  instance registry in `%LOCALAPPDATA%\Civil3DMcpBridge\instances`, Python auto-discovery,
  `civil3d_list_instances` / `civil3d_select_instance`, `CIVIL3D_RELEASE` env pin.
- **Document targeting**: any call can act on a named open drawing
  (`civil3d_select_document`, or `document` in the `/invoke` body).
- **Dispatcher hardening**: immediate wake-up via posted message, runs only when
  AutoCAD is quiescent, per-call timeout (default 300 s, `timeoutMs`), cancelled calls
  are dropped instead of running late, clear "busy" error when a command is active.
- **Security**: refuses browser-origin requests and non-loopback Host headers.
- `/health` now reports release, AutoCAD version, .NET runtime, pid, port, open drawings and busy state.
- Fixed C# 14 / .NET 10 SDK build break (`array.Reverse()` binding to the span overload).
- Replaced obsolete `ProfilePVI.Station` with `RawStation`.
- Python: pinned `mcp<2` (mcp 2.x renamed FastMCP and would break a fresh install);
  removed duplicate registration of `civil3d_bridge_health` / `civil3d_call`.
- Installer rewritten: release detection, SDK-or-prebuilt, private venv, Claude config
  backup + update for both classic and Store installs, legacy layout clean-up.
  Added `uninstall.ps1`; `redeploy.ps1` now wraps the installer.

### New bridge tools (42)
Sessions: `list_documents`, `activate_document`, `get_drawing_settings`, `undo`.
Alignment: `get_alignment_geometry_detail`, `create_alignment_by_pis`, `add_station_equation`,
`get_superelevation`, `get_design_speeds`.
Profile: `get_profile_geometry_detail`, `create_profile_by_pvis`, `delete_pvi`, `sample_profile`.
Feature lines: `list_feature_lines`, `create_feature_line`, `feature_line_elevations_from_surface`,
`get_feature_line_points`.
Earthworks: `earthwork_by_sections`.
Surfaces: `get_surface_statistics`, `analyze_surface_slopes`, `sample_surface_transect`,
`add_surface_boundary`, `extract_surface_contours`, `rebuild_surface`.
Sections: `list_sample_lines`, `export_sampled_sections`, `create_section_views`.
Corridors: `get_corridor_codes`, `list_corridor_surfaces`, `create_corridor_surface`, `get_corridor_regions`.
Styles: `list_styles`, `set_object_style`.
Geometry: `create_polyline`, `create_3d_polyline`, `create_text`, `measure_polylines`,
`get_entity_info`, `erase_entities`.
Land / utilities: `list_sites_parcels`, `list_pressure_networks`, `get_pressure_network_schedule`.

### New Python-side tools (12)
`civil3d_list_instances`, `civil3d_select_instance`, `civil3d_select_document`,
`civil3d_check_alignment_design`, `civil3d_check_profile_design`,
`calc_design_controls`, `calc_cogo_inverse`, `calc_cogo_forward`, `calc_horizontal_curve`,
`calc_traverse_bowditch`, `calc_superelevation_runoff`, `calc_average_end_area`.

### Tests
44 pytest tests: AASHTO table cross-checks, COGO/traverse, AEA, discovery and pruning,
and MCP -> HTTP -> mock bridge end-to-end for the design checks.

## 0.3.0
Junction fillets, roundabout centreline, vehicle tracking proxies, reports (74 tools).
