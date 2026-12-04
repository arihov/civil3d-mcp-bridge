"""Safe-write controls, visual inspection, and live Roslyn C# scripting (v0.5.0)."""

from __future__ import annotations

from civil3d_mcp._instance import READ_ANN, WRITE_ANN, call, mcp
from civil3d_mcp.models import (
    LockDrawing,
    PreviewTool,
    RunCSharp,
    RunSavedScript,
    SaveScript,
    ShowObjects,
)


@mcp.tool(name="civil3d_lock_drawing",
          annotations={**WRITE_ANN, "title": "Lock/unlock target drawing", "destructiveHint": False})
async def civil3d_lock_drawing(params: LockDrawing) -> str:
    """Pin writes to a specific drawing (defaults to the active drawing) so switching
    tabs in Civil 3D cannot accidentally mutate another drawing. Pass unlock=true to release."""
    return await call("civil3d_lock_drawing", params.model_dump(exclude_none=True))


@mcp.tool(name="civil3d_get_safety_status",
          annotations={**READ_ANN, "title": "Safety & busy status"})
async def civil3d_get_safety_status() -> str:
    """Report drawing lock state, active drawing, quiescence, active command, and call stats."""
    return await call("civil3d_get_safety_status")


@mcp.tool(name="civil3d_preview_tool",
          annotations={**READ_ANN, "title": "Dry-run preview any tool (rollback)"})
async def civil3d_preview_tool(params: PreviewTool) -> str:
    """Execute any registered bridge tool inside an outer transaction, count added/modified/erased
    objects, and roll everything back atomically. Zero changes persist in the drawing."""
    return await call("civil3d_preview_tool", params.model_dump())


@mcp.tool(name="civil3d_show_objects",
          annotations={**WRITE_ANN, "title": "Select and zoom to objects", "destructiveHint": False, "idempotentHint": True})
async def civil3d_show_objects(params: ShowObjects) -> str:
    """Highlight/select entities by hex handle and zoom the active viewport to their combined
    extents (or zoom to a [minX, minY, maxX, maxY] window) so the user can visually verify them."""
    return await call("civil3d_show_objects", params.model_dump(exclude_none=True))


@mcp.tool(name="civil3d_run_csharp",
          annotations={**WRITE_ANN, "title": "Run C# script via Roslyn"})
async def civil3d_run_csharp(params: RunCSharp) -> str:
    """Compile and run a C# snippet against the full AutoCAD & Civil 3D .NET API inside a
    collectible AssemblyLoadContext. Pre-bound variables: doc, db, ed, civDoc, tr, args, log.
    Defaults to dry_run=true (aborts transaction after running); pass dry_run=false to commit."""
    return await call("civil3d_run_csharp", params.model_dump(exclude_none=True))


@mcp.tool(name="civil3d_save_script",
          annotations={**WRITE_ANN, "title": "Save reusable C# script", "destructiveHint": False})
async def civil3d_save_script(params: SaveScript) -> str:
    """Save a reusable C# script to %LOCALAPPDATA%\\Civil3DMcpBridge\\scripts for later execution."""
    return await call("civil3d_save_script", params.model_dump(exclude_none=True))


@mcp.tool(name="civil3d_list_scripts",
          annotations={**READ_ANN, "title": "List saved C# scripts"})
async def civil3d_list_scripts() -> str:
    """List saved C# scripts in the local Civil3DMcpBridge script library."""
    return await call("civil3d_list_scripts")


@mcp.tool(name="civil3d_run_saved_script",
          annotations={**WRITE_ANN, "title": "Run saved C# script"})
async def civil3d_run_saved_script(params: RunSavedScript) -> str:
    """Execute a saved C# script by name with optional JSON args and dry_run (default true)."""
    return await call("civil3d_run_saved_script", params.model_dump(exclude_none=True))
