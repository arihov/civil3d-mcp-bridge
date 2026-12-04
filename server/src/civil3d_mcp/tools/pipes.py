"""Pipe network + culvert tool wrappers.

The headline tool here is civil3d_create_culvert_at_chainage: given an
alignment, station, diameter, length, skew, and inverts, it builds the
complete pipe + inlet/outlet structures across the road and shows in
both plan and (any referencing) profile view.
"""

from __future__ import annotations

from civil3d_mcp import engineering
from civil3d_mcp._instance import READ_ANN, WRITE_ANN, as_json, call, mcp
from civil3d_mcp.models import (
    AddPipe,
    AddStructure,
    CheckPipeHydraulics,
    CreatePipeNetwork,
    CulvertAtChainage,
    EditPipe,
    ManningPipeInput,
    PipeNetworkName,
    RationalRunoffInput,
)

CALC_ANN = {**READ_ANN, "openWorldHint": False}


@mcp.tool(name="civil3d_list_pipe_networks",
          annotations={**READ_ANN, "title": "List pipe networks"})
async def civil3d_list_pipe_networks() -> str:
    """List pipe networks with pipe + structure counts."""
    return await call("civil3d_list_pipe_networks")


@mcp.tool(name="civil3d_get_pipe_network_info",
          annotations={**READ_ANN, "title": "Pipe network detail"})
async def civil3d_get_pipe_network_info(params: PipeNetworkName) -> str:
    """Full structure and pipe table for a named network."""
    return await call("civil3d_get_pipe_network_info", params.model_dump())


@mcp.tool(name="civil3d_list_pipe_parts",
          annotations={**READ_ANN, "title": "List parts list contents"})
async def civil3d_list_pipe_parts() -> str:
    """List pipe + structure families and sizes available in the drawing's
    parts list. Call this before civil3d_create_culvert_at_chainage to confirm
    the diameters / families you can ask for."""
    return await call("civil3d_list_pipe_parts")


@mcp.tool(name="civil3d_create_culvert_at_chainage",
          annotations={**WRITE_ANN, "title": "Place culvert at chainage"})
async def civil3d_create_culvert_at_chainage(params: CulvertAtChainage) -> str:
    """Place a complete culvert across an alignment from chainage + sizing.

    Behaviour:
      1. Finds (or creates) the named pipe network.
      2. Resolves the pipe family/size by inner diameter (mm).
      3. Resolves a structure family for inlet/outlet headwalls.
      4. Computes inlet/outlet world coordinates from alignment + skew + length.
      5. Inserts both structures, then the pipe between them, with explicit
         start/end points so the inverts hit the requested elevations.
      6. Returns the computed slope (m/m and %) plus inlet/outlet coordinates.

    Requires a parts list with a circular pipe size matching the diameter
    and at least one structure family. Use civil3d_list_pipe_parts to verify."""
    return await call("civil3d_create_culvert_at_chainage", params.model_dump(exclude_none=True))


# ─── v0.5.0: Full gravity pipe network CRUD & hydraulics ─────────────────

@mcp.tool(name="civil3d_create_pipe_network",
          annotations={**WRITE_ANN, "title": "Create pipe network"})
async def civil3d_create_pipe_network(params: CreatePipeNetwork) -> str:
    """Create a new gravity pipe network with optional parts list, reference surface, and alignment."""
    return await call("civil3d_create_pipe_network", params.model_dump(exclude_none=True))


@mcp.tool(name="civil3d_add_structure",
          annotations={**WRITE_ANN, "title": "Add pipe network structure"})
async def civil3d_add_structure(params: AddStructure) -> str:
    """Insert a structure (manhole, catch basin, headwall, null) into a pipe network at (x, y)."""
    return await call("civil3d_add_structure", params.model_dump(exclude_none=True))


@mcp.tool(name="civil3d_add_pipe",
          annotations={**WRITE_ANN, "title": "Add gravity pipe"})
async def civil3d_add_pipe(params: AddPipe) -> str:
    """Add a gravity pipe between two [x, y, z] coordinates or two named structures in a network."""
    return await call("civil3d_add_pipe", params.model_dump(exclude_none=True))


@mcp.tool(name="civil3d_edit_pipe",
          annotations={**WRITE_ANN, "title": "Edit pipe inverts, slope, or size"})
async def civil3d_edit_pipe(params: EditPipe) -> str:
    """Modify an existing pipe's start/end inverts, set slope holding start/end invert, or swap diameter."""
    return await call("civil3d_edit_pipe", params.model_dump(exclude_none=True))


@mcp.tool(name="civil3d_check_pipe_network_hydraulics",
          annotations={**READ_ANN, "title": "Audit pipe network hydraulics & cover"})
async def civil3d_check_pipe_network_hydraulics(params: CheckPipeHydraulics) -> str:
    """Audit every pipe in a Civil 3D gravity network for Manning full-flow capacity & velocity,
    min/max slope, and cover depth against a ground surface."""
    return await call("civil3d_check_pipe_network_hydraulics", params.model_dump(exclude_none=True))


@mcp.tool(name="calc_manning_pipe",
          annotations={**CALC_ANN, "title": "Manning pipe capacity & sizing calculator"})
async def calc_manning_pipe(params: ManningPipeInput) -> str:
    """Pure-Python Manning's equation circular pipe calculator (no Civil 3D required).
    Computes partial/full capacity (m3/s, L/s), velocity, Froude number, self-cleansing/scour
    flags, and auto-sizes minimum standard pipe diameter when design_flow_m3s is given."""
    try:
        return as_json(engineering.manning_pipe(
            diameter_mm=params.diameter_mm,
            slope_pct=params.slope_pct,
            manning_n=params.manning_n,
            depth_ratio=params.depth_ratio,
            design_flow_m3s=params.design_flow_m3s,
            standard_diameters_mm=params.standard_diameters_mm,
        ))
    except ValueError as exc:
        return as_json({"error": str(exc)})


@mcp.tool(name="calc_rational_runoff",
          annotations={**CALC_ANN, "title": "Rational method peak runoff calculator"})
async def calc_rational_runoff(params: RationalRunoffInput) -> str:
    """Pure-Python Rational Method peak storm runoff (Q = C*i*A/360) plus optional Kirpich time
    of concentration tc (min). Runs without Civil 3D."""
    return as_json(engineering.rational_runoff(
        runoff_coeff=params.runoff_coeff,
        intensity_mm_hr=params.intensity_mm_hr,
        area_ha=params.area_ha,
        flow_length_m=params.flow_length_m,
        avg_slope_m_m=params.avg_slope_m_m,
    ))
