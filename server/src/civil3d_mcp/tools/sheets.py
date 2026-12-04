"""Paper-space layouts, viewports, profile view bands, pipe profile labels, and PDF plotting (v0.5.0)."""

from __future__ import annotations

from civil3d_mcp._instance import READ_ANN, WRITE_ANN, call, mcp
from civil3d_mcp.models import (
    ConfigureViewport,
    CreateLayout,
    LabelPipesInProfileView,
    LayoutRef,
    PlotLayoutPdf,
    SetProfileViewBands,
)


@mcp.tool(name="civil3d_list_layouts",
          annotations={**READ_ANN, "title": "List layouts"})
async def civil3d_list_layouts() -> str:
    """List all Model/Paper Space layouts with tab order, plot device, paper size, and viewport count."""
    return await call("civil3d_list_layouts")


@mcp.tool(name="civil3d_create_layout",
          annotations={**WRITE_ANN, "title": "Create or clone layout"})
async def civil3d_create_layout(params: CreateLayout) -> str:
    """Create a Paper Space layout (or clone an existing office template layout), configure
    plot device / media size, and optionally insert a scaled viewport."""
    return await call("civil3d_create_layout", params.model_dump(exclude_none=True))


@mcp.tool(name="civil3d_list_viewports",
          annotations={**READ_ANN, "title": "List viewports on layout"})
async def civil3d_list_viewports(params: LayoutRef) -> str:
    """List Paper Space viewports on a named layout with paper bounds, scale, twist, and lock state."""
    return await call("civil3d_list_viewports", params.model_dump())


@mcp.tool(name="civil3d_configure_viewport",
          annotations={**WRITE_ANN, "title": "Configure viewport"})
async def civil3d_configure_viewport(params: ConfigureViewport) -> str:
    """Set a Paper Space viewport's model center, scale, view height, twist angle, lock state,
    or zoom it to fit a named alignment."""
    return await call("civil3d_configure_viewport", params.model_dump(exclude_none=True))


@mcp.tool(name="civil3d_set_profile_view_bands",
          annotations={**WRITE_ANN, "title": "Configure profile view bands"})
async def civil3d_set_profile_view_bands(params: SetProfileViewBands) -> str:
    """Import a named ProfileViewBandSetStyle onto a profile view and/or assign Profile1 and
    Profile2 references on individual top/bottom band rows."""
    return await call("civil3d_set_profile_view_bands", params.model_dump(exclude_none=True))


@mcp.tool(name="civil3d_label_pipes_in_profile_view",
          annotations={**WRITE_ANN, "title": "Project & label pipes in profile view"})
async def civil3d_label_pipes_in_profile_view(params: LabelPipesInProfileView) -> str:
    """Project a gravity pipe network's pipes and structures onto a profile view and attach
    pipe/structure profile labels."""
    return await call("civil3d_label_pipes_in_profile_view", params.model_dump(exclude_none=True))


@mcp.tool(name="civil3d_plot_layout_pdf",
          annotations={**WRITE_ANN, "title": "Plot layout to PDF", "destructiveHint": False})
async def civil3d_plot_layout_pdf(params: PlotLayoutPdf) -> str:
    """Plot a Paper Space layout (or Model extents/window) to a PDF file using DWG To PDF.pc3.
    Automatically forces synchronous plotting (BACKGROUNDPLOT=0) and restores it afterward."""
    return await call("civil3d_plot_layout_pdf", params.model_dump(exclude_none=True))
