"""Corridor-domain tool wrappers."""

from __future__ import annotations

from civil3d_mcp._instance import READ_ANN, WRITE_ANN, call, mcp
from civil3d_mcp.models import (
    AddBaselineRegion,
    AddCorridorTransitionSet,
    AssemblyRef,
    ClearRegionTarget,
    CorridorName,
    CreateCorridor,
    ExportCorridorSections,
    SetRegionAssembly,
    SetRegionTargetSurface,
)


@mcp.tool(name="civil3d_list_corridors",
          annotations={**READ_ANN, "title": "List corridors"})
async def civil3d_list_corridors() -> str:
    """List corridors with baseline count and out-of-date flag."""
    return await call("civil3d_list_corridors")


@mcp.tool(name="civil3d_get_corridor_info",
          annotations={**READ_ANN, "title": "Corridor baselines + regions"})
async def civil3d_get_corridor_info(params: CorridorName) -> str:
    """Full baseline/region/assembly map of a corridor. Use this to find
    the (baseline_index, region_index) pair before any region edit."""
    return await call("civil3d_get_corridor_info", params.model_dump())


@mcp.tool(name="civil3d_list_assemblies",
          annotations={**READ_ANN, "title": "List assemblies"})
async def civil3d_list_assemblies() -> str:
    """List corridor assemblies available in the drawing."""
    return await call("civil3d_list_assemblies")


@mcp.tool(name="civil3d_create_corridor",
          annotations={**WRITE_ANN, "title": "Create corridor"})
async def civil3d_create_corridor(params: CreateCorridor) -> str:
    """Create a corridor from (alignment, profile, assembly). Optionally
    set a target surface for daylighting subassemblies in the same call."""
    return await call("civil3d_create_corridor", params.model_dump(exclude_none=True))


@mcp.tool(name="civil3d_add_baseline_region",
          annotations={**WRITE_ANN, "title": "Add corridor region"})
async def civil3d_add_baseline_region(params: AddBaselineRegion) -> str:
    """Append a region (with assembly) to an existing baseline. Used when
    splitting a corridor into cross-section zones along its length."""
    return await call("civil3d_add_baseline_region", params.model_dump(exclude_none=True))


@mcp.tool(name="civil3d_set_region_assembly",
          annotations={**WRITE_ANN, "title": "Swap region assembly"})
async def civil3d_set_region_assembly(params: SetRegionAssembly) -> str:
    """Apply a different assembly to a region — standard urban→rural transition."""
    return await call("civil3d_set_region_assembly", params.model_dump())


@mcp.tool(name="civil3d_set_region_target_surface",
          annotations={**WRITE_ANN, "title": "Set region target surface"})
async def civil3d_set_region_target_surface(params: SetRegionTargetSurface) -> str:
    """Bind a named subassembly target (typically 'Daylight_Target') on a
    region to an existing surface. Required for the corridor to daylight."""
    return await call("civil3d_set_region_target_surface", params.model_dump())


@mcp.tool(name="civil3d_rebuild_corridor",
          annotations={**WRITE_ANN, "title": "Rebuild corridor",
                       "idempotentHint": True})
async def civil3d_rebuild_corridor(params: CorridorName) -> str:
    """Rebuild a corridor's model. Slow on large corridors (~tens of seconds)."""
    return await call("civil3d_rebuild_corridor", params.model_dump())


@mcp.tool(name="civil3d_export_corridor_sections",
          annotations={**WRITE_ANN, "title": "Export corridor sections to CSV",
                       "destructiveHint": False})
async def civil3d_export_corridor_sections(params: ExportCorridorSections) -> str:
    """Sample cross-sections at fixed station interval and dump every
    corridor point code to CSV (station, point_code, offset, elevation, easting, northing)."""
    return await call("civil3d_export_corridor_sections", params.model_dump())


# ─── Corridor transitions & region targets (v0.5.0) ──────────────────────

@mcp.tool(name="civil3d_list_corridor_transitions",
          annotations={**READ_ANN, "title": "List corridor transitions"})
async def civil3d_list_corridor_transitions(params: CorridorName) -> str:
    """List every parameter-by-station CorridorTransitionSet on every baseline of a corridor."""
    return await call("civil3d_list_corridor_transitions", params.model_dump())


@mcp.tool(name="civil3d_get_region_targets",
          annotations={**READ_ANN, "title": "Inspect corridor region targets"})
async def civil3d_get_region_targets(params: CorridorName) -> str:
    """Dump all logical targets (Surface, Offset, Elevation) bound to every region of a corridor."""
    return await call("civil3d_get_region_targets", params.model_dump())


@mcp.tool(name="civil3d_get_assembly_parameters",
          annotations={**READ_ANN, "title": "Inspect assembly subassembly parameters"})
async def civil3d_get_assembly_parameters(params: AssemblyRef) -> str:
    """List every subassembly in an assembly along with its double parameters (e.g. Width, Slope)."""
    return await call("civil3d_get_assembly_parameters", params.model_dump())


@mcp.tool(name="civil3d_add_corridor_transition_set",
          annotations={**WRITE_ANN, "title": "Add corridor transition set"})
async def civil3d_add_corridor_transition_set(params: AddCorridorTransitionSet) -> str:
    """Create a linear parameter-by-station CorridorTransitionSet (e.g. bus-bay or lane widening)
    between [station, value] breakpoints on a corridor region subassembly."""
    return await call("civil3d_add_corridor_transition_set", params.model_dump(exclude_none=True))


@mcp.tool(name="civil3d_clear_region_target",
          annotations={**WRITE_ANN, "title": "Clear corridor region target"})
async def civil3d_clear_region_target(params: ClearRegionTarget) -> str:
    """Detach bound logical targets (default: Offset targets matching target_name) from corridor regions.
    Defaults to dry_run=true so you can inspect matches before clearing."""
    return await call("civil3d_clear_region_target", params.model_dump(exclude_none=True))
