using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.Civil.ApplicationServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using static Civil3DMcpBridge.Common;

namespace Civil3DMcpBridge.Tools;

/// <summary>
/// Live Roslyn C# script execution against the full AutoCAD & Civil 3D .NET API,
/// plus a per-user saved script library under %LOCALAPPDATA%\Civil3DMcpBridge\scripts.
///
/// Uses Civil 3D's already-shipped Microsoft.CodeAnalysis.CSharp.dll and compiles
/// each snippet into a collectible AssemblyLoadContext so memory is reclaimed cleanly.
/// </summary>
internal static class RoslynScriptTools
{
    private static readonly Regex SafeNameRx = new(@"^[A-Za-z0-9_\-]{1,80}$", RegexOptions.Compiled);

    private static string ScriptsDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Civil3DMcpBridge", "scripts");

    public static void Register()
    {
        ToolRegistry.Register("civil3d_run_csharp", RunCSharp);
        ToolRegistry.Register("civil3d_save_script", SaveScript);
        ToolRegistry.Register("civil3d_list_scripts", ListScripts);
        ToolRegistry.Register("civil3d_run_saved_script", RunSavedScript);
    }

    private static object RunCSharp(JsonElement args)
    {
        var code = args.GetRequiredString("code");
        var dryRun = args.GetOptionalBool("dry_run", true);
        var scriptArgs = args.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Object
            ? a
            : JsonDocument.Parse("{}").RootElement;

        var extraUsings = new List<string>();
        foreach (var u in args.GetOptionalArray("extra_usings"))
            if (u.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(u.GetString()))
                extraUsings.Add(u.GetString()!.Trim());

        return CompileAndExecute(code, scriptArgs, dryRun, extraUsings);
    }

    private static object SaveScript(JsonElement args)
    {
        var name = args.GetRequiredString("name").Trim();
        if (!SafeNameRx.IsMatch(name))
            throw new ToolException("script name must match ^[A-Za-z0-9_-]{1,80}$");
        var code = args.GetRequiredString("code");
        var description = args.GetOptionalString("description") ?? "";
        var extraUsings = new List<string>();
        foreach (var u in args.GetOptionalArray("extra_usings"))
            if (u.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(u.GetString()))
                extraUsings.Add(u.GetString()!.Trim());

        Directory.CreateDirectory(ScriptsDir);
        var csPath = Path.Combine(ScriptsDir, $"{name}.cs");
        var metaPath = Path.Combine(ScriptsDir, $"{name}.json");

        File.WriteAllText(csPath, code, new UTF8Encoding(false));
        var meta = new
        {
            name,
            description,
            extraUsings,
            updatedUtc = DateTime.UtcNow.ToString("o"),
        };
        File.WriteAllText(metaPath, JsonSerializer.Serialize(meta, Json.Options), new UTF8Encoding(false));

        return new { saved = true, name, path = csPath, description };
    }

    private static object ListScripts(JsonElement args)
    {
        if (!Directory.Exists(ScriptsDir))
            return new { count = 0, directory = ScriptsDir, scripts = Array.Empty<object>() };

        var items = new List<object>();
        foreach (var cs in Directory.GetFiles(ScriptsDir, "*.cs").OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileNameWithoutExtension(cs);
            var metaPath = Path.Combine(ScriptsDir, $"{name}.json");
            string desc = "";
            string? updated = null;
            if (File.Exists(metaPath))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
                    desc = doc.RootElement.GetOptionalString("description") ?? "";
                    updated = doc.RootElement.GetOptionalString("updatedUtc");
                }
                catch { /* ignore malformed metadata */ }
            }
            items.Add(new
            {
                name,
                description = desc,
                updatedUtc = updated ?? File.GetLastWriteTimeUtc(cs).ToString("o"),
                sizeBytes = new FileInfo(cs).Length,
            });
        }
        return new { count = items.Count, directory = ScriptsDir, scripts = items };
    }

    private static object RunSavedScript(JsonElement args)
    {
        var name = args.GetRequiredString("name").Trim();
        if (!SafeNameRx.IsMatch(name))
            throw new ToolException("invalid script name");

        var csPath = Path.Combine(ScriptsDir, $"{name}.cs");
        if (!File.Exists(csPath))
            throw new ToolException($"saved script '{name}' not found in {ScriptsDir}");

        var code = File.ReadAllText(csPath);
        var extraUsings = new List<string>();
        var metaPath = Path.Combine(ScriptsDir, $"{name}.json");
        if (File.Exists(metaPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
                foreach (var u in doc.RootElement.GetOptionalArray("extraUsings"))
                    if (u.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(u.GetString()))
                        extraUsings.Add(u.GetString()!.Trim());
            }
            catch { /* ignore */ }
        }

        var dryRun = args.GetOptionalBool("dry_run", true);
        var scriptArgs = args.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Object
            ? a
            : JsonDocument.Parse("{}").RootElement;

        return CompileAndExecute(code, scriptArgs, dryRun, extraUsings, scriptName: name);
    }

    private static object CompileAndExecute(
        string code,
        JsonElement scriptArgs,
        bool dryRun,
        List<string> extraUsings,
        string? scriptName = null)
    {
        var (peBytes, diagnostics) = CompileSnippet(code, extraUsings);
        if (peBytes is null)
        {
            return new
            {
                compiled = false,
                dryRun,
                scriptName,
                diagnostics,
            };
        }

        var (doc, civDoc) = DrawingContext.RequireActive();
        using var docLock = doc.LockDocument();
        var db = doc.Database;
        var ed = doc.Editor;

        var logs = new List<string>();
        Action<string> log = msg => logs.Add(msg ?? "");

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

        var alc = new AssemblyLoadContext($"McpRoslyn_{Guid.NewGuid():N}", isCollectible: true);
        object? returnValue = null;
        string? runtimeError = null;

        db.ObjectAppended += OnAppended;
        db.ObjectModified += OnModified;
        db.ObjectErased += OnErased;
        using var tr = db.TransactionManager.StartTransaction();
        try
        {
            using var ms = new MemoryStream(peBytes);
            var asm = alc.LoadFromStream(ms);
            var type = asm.GetType("Civil3DMcpUserScript.__Runner")
                ?? throw new InvalidOperationException("compiled runner type missing");
            var method = type.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)
                ?? throw new InvalidOperationException("Run method missing");

            returnValue = method.Invoke(null, new object[] { doc, db, ed, civDoc, tr, scriptArgs, log });

            if (dryRun) tr.Abort();
            else tr.Commit();
        }
        catch (TargetInvocationException tie)
        {
            tr.Abort();
            var inner = tie.InnerException ?? tie;
            runtimeError = $"{inner.GetType().Name}: {inner.Message}";
        }
        catch (Exception ex)
        {
            tr.Abort();
            runtimeError = $"{ex.GetType().Name}: {ex.Message}";
        }
        finally
        {
            db.ObjectAppended -= OnAppended;
            db.ObjectModified -= OnModified;
            db.ObjectErased -= OnErased;
            try { alc.Unload(); } catch { }
        }

        // Guard against non-serializable return objects (e.g. AutoCAD DBObject returned directly).
        object? safeResult = returnValue;
        if (safeResult is not null)
        {
            try { JsonSerializer.Serialize(safeResult, Json.Options); }
            catch { safeResult = safeResult.ToString(); }
        }

        return new
        {
            compiled = true,
            succeeded = runtimeError is null,
            dryRun,
            rolledBack = dryRun || runtimeError is not null,
            scriptName,
            error = runtimeError,
            result = safeResult,
            logs,
            changes = new
            {
                addedCount = added.Count,
                modifiedCount = modified.Count,
                erasedCount = erased.Count,
                addedByType = added.GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count()),
                erasedByType = erased.GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count()),
            },
        };
    }

    private static (byte[]? PeBytes, List<object> Diagnostics) CompileSnippet(string body, List<string> extraUsings)
    {
        var refs = CollectMetadataReferences();
        var (pe, diags, hasMissingReturn) = TryCompile(BuildSource(body, extraUsings, appendReturnNull: false), refs);
        if (pe is null && hasMissingReturn)
        {
            var retry = TryCompile(BuildSource(body, extraUsings, appendReturnNull: true), refs);
            if (retry.PeBytes is not null) return (retry.PeBytes, retry.Diagnostics);
        }
        return (pe, diags);
    }

    private static (byte[]? PeBytes, List<object> Diagnostics, bool HasMissingReturn) TryCompile(
        string source,
        List<MetadataReference> references)
    {
        var tree = CSharpSyntaxTree.ParseText(source);
        var compilation = CSharpCompilation.Create(
            assemblyName: $"McpScript_{Guid.NewGuid():N}",
            syntaxTrees: new[] { tree },
            references: references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
                .WithOptimizationLevel(OptimizationLevel.Release));

        using var ms = new MemoryStream();
        var emit = compilation.Emit(ms);
        var errors = emit.Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToList();

        var hasMissingReturn = errors.Any(d => d.Id == "CS0161");
        var formatted = errors.Select(d =>
        {
            var span = d.Location.GetLineSpan();
            return (object)new
            {
                id = d.Id,
                message = d.GetMessage(),
                line = span.StartLinePosition.Line + 1,
                column = span.StartLinePosition.Character + 1,
            };
        }).ToList();

        return emit.Success ? (ms.ToArray(), formatted, false) : (null, formatted, hasMissingReturn);
    }

    private static string BuildSource(string body, List<string> extraUsings, bool appendReturnNull)
    {
        var usings = new List<string>
        {
            "System",
            "System.IO",
            "System.Linq",
            "System.Math",
            "System.Text",
            "System.Text.Json",
            "System.Collections.Generic",
            "Autodesk.AutoCAD.ApplicationServices",
            "Autodesk.AutoCAD.Colors",
            "Autodesk.AutoCAD.DatabaseServices",
            "Autodesk.AutoCAD.EditorInput",
            "Autodesk.AutoCAD.Geometry",
            "Autodesk.Civil",
            "Autodesk.Civil.ApplicationServices",
            "Autodesk.Civil.DatabaseServices",
            "Autodesk.Civil.DatabaseServices.Styles",
        };
        foreach (var u in extraUsings)
            if (!usings.Contains(u, StringComparer.Ordinal))
                usings.Add(u);

        var sb = new StringBuilder();
        foreach (var u in usings)
        {
            if (u == "System.Math") continue; // keep System.Math as static? skip to avoid ambiguity
            sb.Append("using ").Append(u).AppendLine(";");
        }
        sb.AppendLine("using Surface = Autodesk.Civil.DatabaseServices.Surface;");
        sb.AppendLine("using Entity = Autodesk.AutoCAD.DatabaseServices.Entity;");
        sb.AppendLine("namespace Civil3DMcpUserScript {");
        sb.AppendLine("public static class __Runner {");
        sb.AppendLine("public static object? Run(Document doc, Database db, Editor ed, CivilDocument civDoc, Transaction tr, JsonElement args, Action<string> log) {");
        sb.AppendLine(body);
        if (appendReturnNull) sb.AppendLine("return null;");
        sb.AppendLine("}");
        sb.AppendLine("}");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static List<MetadataReference> CollectMetadataReferences()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var refs = new List<MetadataReference>();
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (asm.IsDynamic) continue;
            string loc;
            try { loc = asm.Location; } catch { continue; }
            if (string.IsNullOrEmpty(loc) || !File.Exists(loc) || !seen.Add(loc)) continue;
            try { refs.Add(MetadataReference.CreateFromFile(loc)); } catch { }
        }
        return refs;
    }
}
