using D365FO.Cli;
using D365FO.Core;
using D365FO.Core.Bridge;
using D365FO.Core.Index;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Modify;

/// <summary>
/// Replace the body (or, with <c>--source</c>, the whole source) of an existing method on a live class/table/EDT/form via
/// <c>D365FO.Bridge</c> — the structured (never CDATA-string-surgery) counterpart
/// of upstream's <c>d365fo_file(action=modify)</c> (issue #112). Unlike the
/// <c>generate</c> family this has no on-disk scaffold mode: it always round-trips
/// the live object through <c>IMetadataProvider</c>.
/// </summary>
public sealed class ModifyMethodCommand : Command<ModifyMethodCommand.Settings>
{
    public sealed class Settings : MethodStagingSettings
    {
        [CommandArgument(0, "<KIND>")]
        [System.ComponentModel.Description("Object kind: class, table, edt, or form.")]
        public string Kind { get; init; } = "";

        [CommandArgument(1, "<OBJECT>")]
        [System.ComponentModel.Description("Object name (resolved via the index; --model overrides).")]
        public string ObjectName { get; init; } = "";

        [CommandArgument(2, "<METHOD>")]
        [System.ComponentModel.Description("Existing method name whose body is being replaced.")]
        public string Method { get; init; } = "";

        [CommandOption("--body <XPP>")]
        [System.ComponentModel.Description("New X++ method body (statements only — no signature/braces). Replaces what sits between the method's outer braces and keeps its doc comment, attributes and signature. A full declaration is refused. Exactly one of --body / --source.")]
        public string? Body { get; init; }

        [CommandOption("--source <XPP>")]
        [System.ComponentModel.Description("The whole method instead: doc comment, attributes, signature and body. Replaces the method's source as given. It must declare exactly one method, named <METHOD>. Exactly one of --body / --source.")]
        public string? Source { get; init; }

        [CommandOption("--model <MODEL>")]
        [System.ComponentModel.Description("Owning model. Resolved via the index when omitted.")]
        public string? Model { get; init; }

        [CommandOption("--grounding-token <TOKEN>")]
        [System.ComponentModel.Description("Grounding token from `d365fo prepare change`/`prepare create`. Required for the token check when D365FO_GROUNDING_ENFORCE=true; the reference/BP validation gate itself always blocks on error-severity findings.")]
        public string? GroundingToken { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);

        var hasBody = !string.IsNullOrWhiteSpace(settings.Body);
        var hasSource = !string.IsNullOrWhiteSpace(settings.Source);
        if (hasBody == hasSource)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                hasBody ? "Pass --body or --source, not both." : "--body <XPP> or --source <XPP> is required.",
                "--body takes the statements between the braces and keeps the signature. --source replaces the whole method."));
        }

        var staging = settings.ToStaging();
        var (repo, indexFailure) = MethodCommandRepository.Open(kind, allowBridgeOnly: staging is null);
        if (indexFailure is not null) return indexFailure.Value;

        var request = new MethodModifyEngine.ModifyRequest(
            settings.Kind,
            settings.ObjectName,
            settings.Method,
            settings.Body,
            settings.Model,
            settings.GroundingToken,
            settings.Source,
            staging);

        var result = MethodModifyEngine.Modify(request, repo);
        return RenderHelpers.Render(kind, result);
    }
}

/// <summary>
/// Add a new method to an existing class, table or form via <c>D365FO.Bridge</c> (issue #256).
/// The source is the whole method; <c>static</c> in its signature makes it a class method.
/// </summary>
public sealed class ModifyAddMethodCommand : Command<ModifyAddMethodCommand.Settings>
{
    public sealed class Settings : MethodStagingSettings
    {
        [CommandArgument(0, "<KIND>")]
        [System.ComponentModel.Description("Object kind: class, table, or form.")]
        public string Kind { get; init; } = "";

        [CommandArgument(1, "<OBJECT>")]
        [System.ComponentModel.Description("Object name (resolved via the index; --model overrides). It must be in a configured custom model.")]
        public string ObjectName { get; init; } = "";

        [CommandArgument(2, "<METHOD>")]
        [System.ComponentModel.Description("Name of the new method. The source must declare a method of this name, and the object must not have one yet.")]
        public string Method { get; init; } = "";

        [CommandOption("--source <XPP>")]
        [System.ComponentModel.Description("The whole new method: optional doc comment and attributes, signature, body. Add `static` to the signature for a class (static) method. Exactly one of --source / --source-file.")]
        public string? Source { get; init; }

        [CommandOption("--source-file <PATH>")]
        [System.ComponentModel.Description("File holding the same X++ method source. Avoids quoting a multi-line method on the command line.")]
        public string? SourceFile { get; init; }

        [CommandOption("--model <MODEL>")]
        [System.ComponentModel.Description("Owning model. Resolved via the index when omitted.")]
        public string? Model { get; init; }

        [CommandOption("--grounding-token <TOKEN>")]
        [System.ComponentModel.Description("Grounding token from `d365fo prepare change`. Required for the token check when D365FO_GROUNDING_ENFORCE=true; the reference/BP validation gate always blocks on error-severity findings.")]
        public string? GroundingToken { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);

        var hasSource = !string.IsNullOrWhiteSpace(settings.Source);
        var hasFile = !string.IsNullOrWhiteSpace(settings.SourceFile);
        if (hasSource == hasFile)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                hasSource ? "Pass --source or --source-file, not both." : "--source <XPP> or --source-file <PATH> is required.",
                "The source is the whole new method: signature, braces and body."));
        }

        var source = settings.Source;
        if (hasFile)
        {
            if (!File.Exists(settings.SourceFile))
            {
                return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"No such file: {settings.SourceFile}"));
            }
            source = File.ReadAllText(settings.SourceFile!);
        }

        var staging = settings.ToStaging();
        var (repo, indexFailure) = MethodCommandRepository.Open(kind, allowBridgeOnly: staging is null);
        if (indexFailure is not null) return indexFailure.Value;

        var result = MethodModifyEngine.Add(
            new MethodModifyEngine.AddRequest(settings.Kind, settings.ObjectName, settings.Method, source!,
                settings.Model, settings.GroundingToken, staging),
            repo);
        return RenderHelpers.Render(kind, result);
    }
}

/// <summary>
/// <c>--input-xml</c> / <c>--out</c> / <c>--overwrite</c>: edit an AOT file offline and write the
/// result to a new path, instead of round-tripping the live object through the bridge.
/// </summary>
public abstract class MethodStagingSettings : D365OutputSettings
{
    [CommandOption("--input-xml <PATH>")]
    [System.ComponentModel.Description("Stage offline: read the object from this AOT file instead of the live object (no bridge needed). Requires --out; the object must be in a configured custom model.")]
    public string? InputXml { get; init; }

    [CommandOption("--out <PATH>")]
    [System.ComponentModel.Description("Where the staged result is written. Never the --input-xml file itself.")]
    public string? Out { get; init; }

    [CommandOption("--overwrite")]
    [System.ComponentModel.Description("Replace an existing --out file (a .bak is kept).")]
    public bool Overwrite { get; init; }

    public MethodModifyEngine.Staging? ToStaging() =>
        InputXml is null && Out is null ? null : new MethodModifyEngine.Staging(InputXml ?? "", Out ?? "", Overwrite);
}

internal static class MethodCommandRepository
{
    public static (MetadataRepository? Repo, int? Failure) Open(OutputMode.Kind kind, bool allowBridgeOnly = false)
    {
        try { return (RepoFactory.Create(), null); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                   or NotSupportedException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (allowBridgeOnly) return (null, null);
            return (null, RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.NoIndex,
                $"Could not open the metadata index: {ex.Message}",
                "Check D365FO_INDEX_DB, then run `d365fo index build` and `d365fo index extract` if needed.")));
        }
    }
}

/// <summary>Remove one method from a class, table or form of a configured custom model.</summary>
public sealed class ModifyRemoveMethodCommand : Command<ModifyRemoveMethodCommand.Settings>
{
    public sealed class Settings : MethodStagingSettings
    {
        [CommandArgument(0, "<KIND>")]
        [System.ComponentModel.Description("Object kind: class, table, or form.")]
        public string Kind { get; init; } = "";

        [CommandArgument(1, "<OBJECT>")]
        [System.ComponentModel.Description("Object name (resolved via the index; --model overrides). It must be in a configured custom model.")]
        public string ObjectName { get; init; } = "";

        [CommandArgument(2, "<METHOD>")]
        [System.ComponentModel.Description("The method to remove.")]
        public string Method { get; init; } = "";

        [CommandOption("--model <MODEL>")]
        [System.ComponentModel.Description("Owning model. Resolved via the index when omitted.")]
        public string? Model { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var (repo, indexFailure) = MethodCommandRepository.Open(kind);
        if (indexFailure is not null) return indexFailure.Value;

        return RenderHelpers.Render(kind, MethodModifyEngine.Remove(
            new MethodModifyEngine.RemoveRequest(settings.Kind, settings.ObjectName, settings.Method, settings.Model, settings.ToStaging()),
            repo));
    }
}

/// <summary>Replace a class declaration — its header and member variables — in a configured custom model.</summary>
public sealed class ModifyClassDeclarationCommand : Command<ModifyClassDeclarationCommand.Settings>
{
    public sealed class Settings : MethodStagingSettings
    {
        [CommandArgument(0, "<CLASS>")]
        [System.ComponentModel.Description("Class name (resolved via the index; --model overrides). It must be in a configured custom model.")]
        public string ClassName { get; init; } = "";

        [CommandOption("--source <XPP>")]
        [System.ComponentModel.Description("The whole declaration: attributes, modifiers, `class <CLASS>`, extends/implements, and one brace block of member variables. Method bodies and text outside it are refused. Exactly one of --source / --source-file.")]
        public string? Source { get; init; }

        [CommandOption("--source-file <PATH>")]
        [System.ComponentModel.Description("File holding the same declaration.")]
        public string? SourceFile { get; init; }

        [CommandOption("--model <MODEL>")]
        [System.ComponentModel.Description("Owning model. Resolved via the index when omitted.")]
        public string? Model { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var hasSource = !string.IsNullOrWhiteSpace(settings.Source);
        var hasFile = !string.IsNullOrWhiteSpace(settings.SourceFile);
        if (hasSource == hasFile)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                hasSource ? "Pass --source or --source-file, not both." : "--source <XPP> or --source-file <PATH> is required."));
        }
        if (hasFile && !File.Exists(settings.SourceFile))
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"No such file: {settings.SourceFile}"));
        var source = hasFile ? File.ReadAllText(settings.SourceFile!) : settings.Source!;

        var (repo, indexFailure) = MethodCommandRepository.Open(kind);
        if (indexFailure is not null) return indexFailure.Value;

        return RenderHelpers.Render(kind, MethodModifyEngine.ReplaceDeclaration(
            new MethodModifyEngine.DeclarationRequest(settings.ClassName, source, settings.Model, settings.ToStaging()), repo));
    }
}
