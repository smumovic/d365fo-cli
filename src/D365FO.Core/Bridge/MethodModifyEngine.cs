// <copyright file="MethodModifyEngine.cs" company="d365fo-cli contributors">
// MIT
// </copyright>

using System.Text.Json.Nodes;
using System.Xml.Linq;
using D365FO.Core.Guardrails;
using D365FO.Core.Index;
using D365FO.Core.Validation;
using D365FO.Core.Bridge;

namespace D365FO.Core.Bridge;

/// <summary>
/// Structured method-level modify via <c>D365FO.Bridge</c> (issue #112) — the CLI/MCP
/// parity feature for upstream <c>d365fo_file(action=modify)</c>. Round-trips a single
/// method body through Microsoft's <c>IMetadataProvider</c>:
/// <list type="number">
/// <item><description>read the live object as XML via the bridge's <c>readObjectXml</c>
/// (never the on-disk file, never the SQLite index — those only supply the owning
/// model name and better error messages),</description></item>
/// <item><description>locate the target <c>&lt;Method&gt;</c> with <see cref="XDocument"/>
/// element navigation (never raw string/regex surgery on the XML text),</description></item>
/// <item><description>run <see cref="ReferenceResolver"/> + <see cref="XppValidator"/> over
/// the replacement body and fail closed on any error-severity violation,</description></item>
/// <item><description>write the modified document back via the bridge's
/// <c>updateObject</c>, which itself round-trips through <c>IMetadataProvider</c>.</description></item>
/// </list>
/// There is deliberately no on-disk fallback: when the bridge is unavailable (non-Windows,
/// or <c>D365FO_BRIDGE_ENABLED</c> not set) this fails <see cref="D365FoErrorCodes.BridgeRequired"/>
/// rather than falling back to CDATA string-replacement, which is exactly the failure mode
/// this command replaces (see docs/MIGRATION_FROM_MCP.md).
/// </summary>
public static class MethodModifyEngine
{
    private static readonly IReadOnlyDictionary<string, string> SupportedKinds =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["class"] = "class",
            ["table"] = "table",
            ["edt"] = "edt",
            ["form"] = "form",
        };

    /// <summary>Inputs for a single method replacement.</summary>
    /// <remarks>
    /// Exactly one of <c>NewBody</c> and <c>NewSource</c> is supplied. <c>NewBody</c> is statements
    /// only: they replace what sits between the method's outer braces, and the doc comment,
    /// attributes and signature are kept (issue #231). <c>NewSource</c> is the whole method and
    /// replaces the <c>&lt;Source&gt;</c> as given.
    /// </remarks>
    public sealed record ModifyRequest(
        string Kind,
        string ObjectName,
        string MethodName,
        string? NewBody,
        string? Model = null,
        string? GroundingToken = null,
        string? NewSource = null,
        Staging? Stage = null);

    /// <summary>
    /// Offline staging: read the object from <c>InputXml</c> (an AOT file) and write the edited
    /// document to <c>Out</c> instead of round-tripping the live object through the bridge.
    /// </summary>
    /// <remarks>
    /// The input is never written in place, the object must belong to a configured custom model,
    /// and the file's root must be the kind's own type — an extension root (<c>AxTableExtension</c>,
    /// <c>AxFormExtension</c>) has no <c>SourceCode</c> in its contract, so it is refused.
    /// </remarks>
    public sealed record Staging(string InputXml, string Out, bool Overwrite = false);

    /// <summary>
    /// Build <see cref="BridgeOptions"/> from the unified config resolver (env vars or
    /// settings.json).
    /// </summary>
    /// <remarks>
    /// This was a copy of <see cref="BridgeGate.DefaultOptions"/>, kept because the gate lived in
    /// the CLI project and Core cannot depend upwards. The gate is in Core now, so the copy —
    /// four settings keys that had to be kept identical in three places or the bridge would be
    /// configured differently depending on which entry point reached it — is gone.
    /// </remarks>
    public static BridgeOptions DefaultBridgeOptions() => BridgeGate.DefaultOptions();

    /// <summary>
    /// Entry point used by the CLI (<c>d365fo modify method</c>) and the MCP
    /// <c>modify_method</c> tool. Spawns (or resolves) the bridge process itself and
    /// fails <see cref="D365FoErrorCodes.BridgeRequired"/> up front when it is not
    /// available — no XML fallback is attempted.
    /// </summary>
    public static ToolResult<object> Modify(ModifyRequest request, MetadataRepository? repo, BridgeOptions? bridgeOptions = null)
    {
        if (CheckInput(request) is { } inputFailure)
            return inputFailure;
        return Dispatch("modify method", request.Stage, bridgeOptions, store => ModifyCore(request, repo, store));
    }

    /// <summary>Run <paramref name="core"/> against the staged file, or the live object through the bridge.</summary>
    private static ToolResult<object> Dispatch(
        string command, Staging? stage, BridgeOptions? bridgeOptions, Func<ObjectStore, ToolResult<object>> core)
    {
        if (stage is not null)
            return core(new StagedStore(stage));

        var options = bridgeOptions ?? DefaultBridgeOptions();
        var switchedOff = BridgeGate.ExplicitlyDisabled();
        if (switchedOff || !BridgeClient.IsAvailable(options))
            return BridgeUnavailable(command, switchedOff);

        using var client = new BridgeClient(options);
        return core(new LiveStore(client, null));
    }

    private static ToolResult<object> BridgeUnavailable(string command, bool switchedOff)
        => ToolResult<object>.Fail(D365FoErrorCodes.BridgeRequired,
                $"d365fo {command} requires D365FO.Bridge (.NET Framework 4.8, Windows-only, IMetadataProvider-backed) — " +
                (switchedOff
                    ? "it is switched off here (D365FO_BRIDGE_ENABLED is set to something other than 1/true)."
                    : "it is not available in this environment (non-Windows OS, or the bridge executable could not be resolved)."),
                "Run on a D365FO VM with D365FO_BRIDGE_ENABLED=1 and D365FO_BRIDGE_PATH / D365FO_PACKAGES_PATH set. " +
                "This command intentionally has no raw-XML fallback (see docs/MIGRATION_FROM_MCP.md, issue #112).");

    /// <summary>
    /// The bridge round-trip itself, decoupled from process spawning so tests can pass
    /// a fake in-process <see cref="BridgeClient"/> (see <c>BridgeClientTests.FakeBridge</c>
    /// pattern). Callers are responsible for the <see cref="D365FoErrorCodes.BridgeRequired"/>
    /// availability gate — <see cref="Modify"/> does that for real callers.
    /// </summary>
    internal static ToolResult<object> ModifyCore(
        ModifyRequest request, MetadataRepository? repo, BridgeClient client, string? journalDbOverride = null)
        => ModifyCore(request, repo, new LiveStore(client, journalDbOverride));

    private static ToolResult<object> ModifyCore(ModifyRequest request, MetadataRepository? repo, ObjectStore store)
    {
        var kind = (request.Kind ?? string.Empty).Trim().ToLowerInvariant();
        if (!SupportedKinds.ContainsKey(kind))
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"Unsupported object kind '{request.Kind}'. Supported: {string.Join(", ", SupportedKinds.Keys)}.",
                "Enums have no method bodies to modify; use `d365fo generate enum` to change values.");
        }
        if (string.IsNullOrWhiteSpace(request.ObjectName))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "Object name is required.");
        if (string.IsNullOrWhiteSpace(request.MethodName))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "Method name is required.");
        if (CheckInput(request) is { } inputFailure)
            return inputFailure;
        var hasBody = !string.IsNullOrWhiteSpace(request.NewBody);

        // ---- 1. Resolve the owning model ----
        var (model, modelFailure) = ResolveModel(kind, request.ObjectName, request.Model, repo);
        if (modelFailure is not null) return modelFailure;
        if (string.IsNullOrWhiteSpace(model))
            return ModelNotResolved(kind, request.ObjectName);
        if (store.Admit(kind, request.ObjectName, model!, repo) is { } refused)
            return refused;

        // ---- 2-3. Read the object (live via the bridge, or the staged file), then locate the target method ----
        var (xml, doc, readFailure) = store.Read(kind, request.ObjectName);
        if (readFailure is not null) return readFailure;

        var methodsContainer = LocateMethodsContainer(doc!.Root);
        if (methodsContainer is null)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.MethodNotFound,
                $"{kind} '{request.ObjectName}' has no top-level <Methods> container — nothing to modify.");
        }

        var existing = methodsContainer.Elements()
            .FirstOrDefault(e => e.Name.LocalName == "Method" &&
                                  string.Equals(Local(e, "Name"), request.MethodName, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            var known = methodsContainer.Elements()
                .Where(e => e.Name.LocalName == "Method")
                .Select(e => Local(e, "Name"))
                .Where(n => !string.IsNullOrEmpty(n))
                .ToList();
            return ToolResult<object>.Fail(D365FoErrorCodes.MethodNotFound,
                $"Method '{request.MethodName}' does not exist on {kind} '{request.ObjectName}'.",
                known.Count > 0
                    ? $"Existing methods: {string.Join(", ", known)}."
                    : $"{request.ObjectName} declares no methods. Use `d365fo generate` commands to scaffold a new object instead.");
        }

        var oldBody = Local(existing, "Source") ?? string.Empty;

        // ---- 3b. Build the new <Source> before anything is validated or journaled ----
        // --body is spliced between the outer braces, so the doc comment, attributes and
        // signature survive (issue #231). It used to become the whole <Source>.
        string newSource;
        if (hasBody)
        {
            if (kind == "class" && IsInterface(doc.Root))
            {
                return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"'{request.ObjectName}' is an interface, and an interface method has no body to replace.",
                    "Implement the method in a class that implements the interface.");
            }

            var spliced = MethodSourceSplicer.Splice(oldBody, request.NewBody!, request.MethodName);
            if (spliced.Error is not null)
                return ToolResult<object>.Fail(spliced.Code!, spliced.Error, spliced.Hint);
            newSource = spliced.Source!;
        }
        else
        {
            newSource = request.NewSource!;
        }

        // ---- 4. Grounding + fail-closed validation gate ----
        var warnings = new List<string>();
        var (grounding, gateFailure) = CheckGrounding(request, repo, warnings);
        if (gateFailure is not null) return gateFailure;

        // ---- 5. Structured replace: only the <Source> CDATA of the matched <Method> ----
        var srcEl = existing.Elements().FirstOrDefault(e => e.Name.LocalName == "Source");
        if (srcEl is null)
        {
            srcEl = new XElement(existing.Name.Namespace + "Source");
            existing.Add(srcEl);
        }
        srcEl.ReplaceAll(new XCData(newSource));

        // ---- 6. Journal the exact pre-image, then write (bridge: IMetadataProvider; staged: --out) ----
        // The journal entry goes in first so a crash mid-write still leaves an undo record.
        if (store.Write(kind, request.ObjectName, model!, xml!, doc,
                $"modify method {kind} {request.ObjectName} {request.MethodName}", warnings, request.MethodName) is { } writeFailure)
            return writeFailure;

        return ToolResult<object>.Success(new
        {
            kind,
            name = request.ObjectName,
            method = request.MethodName,
            model,
            source = store.Name,
            output = store.Output,
            mode = hasBody ? "body" : "source",
            oldBody,
            newBody = newSource,
            grounding,
        }, warnings);
    }

    // ------------------------------------------------------------------ add a method (#256)

    /// <summary>Kinds a method can be added to.</summary>
    private static readonly IReadOnlySet<string> AddableKinds =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "class", "table", "form" };

    /// <summary>Inputs for adding one new method to an existing object (issue #256).</summary>
    /// <remarks>
    /// <c>Source</c> is the whole method: doc comment, attributes, signature and body. It is stored
    /// as given, so <c>static</c> in the signature is what makes the method a class (static) method.
    /// </remarks>
    public sealed record AddRequest(
        string Kind,
        string ObjectName,
        string MethodName,
        string Source,
        string? Model = null,
        string? GroundingToken = null,
        Staging? Stage = null);

    /// <summary>
    /// Entry point for <c>d365fo modify add-method</c> and MCP <c>modify_method</c> with
    /// <c>add=true</c>. Fails <see cref="D365FoErrorCodes.BridgeRequired"/> when the bridge is absent
    /// and the call is not staged.
    /// </summary>
    public static ToolResult<object> Add(AddRequest request, MetadataRepository? repo, BridgeOptions? bridgeOptions = null)
    {
        if (CheckAddInput(request) is { } inputFailure)
            return inputFailure;
        return Dispatch("modify add-method", request.Stage, bridgeOptions, store => AddCore(request, repo, store));
    }

    /// <summary>
    /// The add round-trip: read the object, refuse a name it already has, validate the
    /// source, append one <c>&lt;Method&gt;</c>, journal the pre-image and write back. The class
    /// declaration and every other member stay as they were read.
    /// </summary>
    internal static ToolResult<object> AddCore(
        AddRequest request, MetadataRepository? repo, BridgeClient client, string? journalDbOverride = null)
        => AddCore(request, repo, new LiveStore(client, journalDbOverride));

    private static ToolResult<object> AddCore(AddRequest request, MetadataRepository? repo, ObjectStore store)
    {
        if (CheckAddInput(request) is { } inputFailure)
            return inputFailure;
        var kind = request.Kind.Trim().ToLowerInvariant();

        // ---- 1. Owning model, and whether this installation may write into it ----
        var (model, modelFailure) = ResolveModel(kind, request.ObjectName, request.Model, repo);
        if (modelFailure is not null) return modelFailure;
        if (string.IsNullOrWhiteSpace(model))
            return ModelNotResolved(kind, request.ObjectName);

        // A new method on an object of a Microsoft or ISV model is an overlayering change. The
        // modify family redirects such writes to an extension, but a method added there is a
        // member of the extension class, written in a different way: refuse rather than guess.
        if (RequireCustomModel(kind, request.ObjectName, model!, repo, "a method cannot be added to it") is { } notCustom)
            return notCustom;
        if (store.Admit(kind, request.ObjectName, model!, repo) is { } refused)
            return refused;

        // ---- 2. Read the object ----
        var (xml, doc, readFailure) = store.Read(kind, request.ObjectName);
        if (readFailure is not null) return readFailure;

        var root = doc!.Root!;
        var container = LocateMethodsContainer(root);
        var existing = container?.Elements()
            .Where(e => e.Name.LocalName == "Method")
            .Select(e => Local(e, "Name"))
            .FirstOrDefault(n => string.Equals(n, request.MethodName, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists,
                $"{kind} '{request.ObjectName}' already has a method '{existing}'.",
                $"To change it, use `d365fo modify method {kind} {request.ObjectName} {existing} --source ...` (or --body).");
        }

        // ---- 3. Grounding + fail-closed validation gate (the same one `modify method` runs) ----
        var warnings = new List<string>();
        var (grounding, gateFailure) = CheckGrounding(
            new ModifyRequest(kind, request.ObjectName, request.MethodName, null, model, request.GroundingToken, request.Source),
            repo, warnings);
        if (gateFailure is not null) return gateFailure;

        // ---- 4. Append one <Method>; create SourceCode/<Methods> only when the object has none ----
        // AxTable, AxClass and AxForm all hold their methods in SourceCode: none of the three
        // contracts declares a root <Methods>, so one written there is dropped on read. A table
        // without a declaration gets the standard one, since the provider expects it beside the methods.
        var createdContainer = false;
        if (container is null)
        {
            var sourceCode = root.Elements().FirstOrDefault(e => e.Name.LocalName == "SourceCode")
                             ?? AddChild(root, "SourceCode");
            if (kind == "table" && EnsureTableDeclaration(sourceCode, request.ObjectName) is { } declarationFailure)
                return declarationFailure;
            container = AddChild(sourceCode, "Methods");
            createdContainer = true;
        }
        var ns = container.Name.Namespace;
        container.Add(new XElement(ns + "Method",
            new XElement(ns + "Name", request.MethodName),
            new XElement(ns + "Source", new XCData(request.Source))));

        // A container appended after a later-ordered sibling is dropped by the AOT reader;
        // ObjectModifyEngine canonicalises for the same reason.
        if (createdContainer) D365FO.Core.Scaffolding.ContractOrderCanonicalizer.Apply(doc);

        // ---- 5. Journal the pre-image, then write ----
        if (store.Write(kind, request.ObjectName, model!, xml!, doc,
                $"modify add-method {kind} {request.ObjectName} {request.MethodName}", warnings, request.MethodName) is { } writeFailure)
            return writeFailure;

        return ToolResult<object>.Success(new
        {
            kind,
            name = request.ObjectName,
            method = request.MethodName,
            model,
            source = store.Name,
            output = store.Output,
            mode = "add",
            isStatic = AotMethodSourceRules.DeclaresStatic(request.Source),
            newBody = request.Source,
            grounding,
        }, warnings);
    }

    /// <summary>
    /// Checks that need no bridge: a kind that holds methods, the names, and a source that
    /// declares exactly this one method. Run before the bridge gate, so a malformed call is
    /// answered the same way on any machine.
    /// </summary>
    internal static ToolResult<object>? CheckAddInput(AddRequest request)
    {
        var kind = (request.Kind ?? string.Empty).Trim();
        if (!AddableKinds.Contains(kind))
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"A method cannot be added to kind '{request.Kind}'. Supported: {string.Join(", ", AddableKinds)}.",
                "Form data source and control methods: `d365fo generate datasource-method` / `generate control-method`.");
        }
        if (string.IsNullOrWhiteSpace(request.ObjectName))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "Object name is required.");
        if (string.IsNullOrWhiteSpace(request.MethodName))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "Method name is required.");
        if (string.IsNullOrWhiteSpace(request.Source))
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "The method source is required: the whole new method, signature and body.",
                "CLI: --source <XPP> or --source-file <PATH>. MCP: `source`.");
        }

        // The header walk skips a body by brace matching and does not notice one left open, so
        // count the braces outside strings and comments first.
        var masked = XppLexer.Mask(request.Source);
        var declared = masked.Count(c => c == '{') == masked.Count(c => c == '}')
            ? MethodSourceSplicer.DeclaredMethodNames(request.Source)
            : null;
        if (declared is null)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "The source cannot be checked statically (a macro-declared method, or unbalanced braces).",
                "Pass one complete X++ method with balanced braces.");
        }
        if (declared.Count == 0)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"The source declares no method. It must be the whole method '{request.MethodName}': signature, braces and body.",
                $"For example: public void {request.MethodName}() {{ ... }}, or public static ... for a class (static) method.");
        }
        if (declared.Count > 1)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"The source declares {declared.Count} methods ({string.Join(", ", declared)}). One call adds one method.",
                "Run the command once per method.");
        }
        if (!string.Equals(declared[0], request.MethodName, StringComparison.OrdinalIgnoreCase))
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"The source declares '{declared[0]}', but the method being added is '{request.MethodName}'.",
                "Use the same name in the command and in the signature.");
        }
        return null;
    }

    // ------------------------------------------------------------------ remove a method

    /// <summary>Inputs for removing one method from an object of a custom model.</summary>
    public sealed record RemoveRequest(
        string Kind,
        string ObjectName,
        string MethodName,
        string? Model = null,
        Staging? Stage = null);

    /// <summary>Entry point for <c>d365fo modify remove-method</c> and MCP <c>modify_method</c> with <c>remove=true</c>.</summary>
    public static ToolResult<object> Remove(RemoveRequest request, MetadataRepository? repo, BridgeOptions? bridgeOptions = null)
    {
        if (CheckNames(request.Kind, request.ObjectName, request.MethodName) is { } inputFailure)
            return inputFailure;
        return Dispatch("modify remove-method", request.Stage, bridgeOptions, store => RemoveCore(request, repo, store));
    }

    internal static ToolResult<object> RemoveCore(
        RemoveRequest request, MetadataRepository? repo, BridgeClient client, string? journalDbOverride = null)
        => RemoveCore(request, repo, new LiveStore(client, journalDbOverride));

    private static ToolResult<object> RemoveCore(RemoveRequest request, MetadataRepository? repo, ObjectStore store)
    {
        if (CheckNames(request.Kind, request.ObjectName, request.MethodName) is { } inputFailure)
            return inputFailure;
        var kind = request.Kind.Trim().ToLowerInvariant();

        var (model, modelFailure) = ResolveModel(kind, request.ObjectName, request.Model, repo);
        if (modelFailure is not null) return modelFailure;
        if (string.IsNullOrWhiteSpace(model))
            return ModelNotResolved(kind, request.ObjectName);
        if (RequireCustomModel(kind, request.ObjectName, model!, repo, "a method cannot be removed from it") is { } notCustom)
            return notCustom;
        if (store.Admit(kind, request.ObjectName, model!, repo) is { } refused)
            return refused;

        var (xml, doc, readFailure) = store.Read(kind, request.ObjectName);
        if (readFailure is not null) return readFailure;

        var existing = LocateMethodsContainer(doc!.Root)?.Elements()
            .FirstOrDefault(e => e.Name.LocalName == "Method" &&
                                 string.Equals(Local(e, "Name"), request.MethodName, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.MethodNotFound,
                $"Method '{request.MethodName}' does not exist on {kind} '{request.ObjectName}', so there is nothing to remove.");
        }
        var oldBody = Local(existing, "Source") ?? string.Empty;
        existing.Remove();

        var warnings = new List<string>();
        if (store.Write(kind, request.ObjectName, model!, xml!, doc,
                $"modify remove-method {kind} {request.ObjectName} {request.MethodName}", warnings, request.MethodName) is { } writeFailure)
            return writeFailure;

        warnings.Add("Callers of the removed method are not checked — run `d365fo find refs` and a build.");
        return ToolResult<object>.Success(new
        {
            kind,
            name = request.ObjectName,
            method = request.MethodName,
            model,
            source = store.Name,
            output = store.Output,
            mode = "remove",
            oldBody,
        }, warnings);
    }

    // ------------------------------------------------------------------ class declaration

    /// <summary>Inputs for replacing a class declaration (header and member variables).</summary>
    public sealed record DeclarationRequest(
        string ClassName,
        string Source,
        string? Model = null,
        Staging? Stage = null);

    /// <summary>Entry point for <c>d365fo modify class-declaration</c> and MCP <c>modify_method</c> with <c>declaration=true</c>.</summary>
    public static ToolResult<object> ReplaceDeclaration(DeclarationRequest request, MetadataRepository? repo, BridgeOptions? bridgeOptions = null)
    {
        if (CheckDeclaration(request.Source, request.ClassName) is { } inputFailure)
            return inputFailure;
        return Dispatch("modify class-declaration", request.Stage, bridgeOptions, store => DeclarationCore(request, repo, store));
    }

    internal static ToolResult<object> DeclarationCore(
        DeclarationRequest request, MetadataRepository? repo, BridgeClient client, string? journalDbOverride = null)
        => DeclarationCore(request, repo, new LiveStore(client, journalDbOverride));

    private static ToolResult<object> DeclarationCore(DeclarationRequest request, MetadataRepository? repo, ObjectStore store)
    {
        if (CheckDeclaration(request.Source, request.ClassName) is { } inputFailure)
            return inputFailure;
        const string kind = "class";

        var (model, modelFailure) = ResolveModel(kind, request.ClassName, request.Model, repo);
        if (modelFailure is not null) return modelFailure;
        if (string.IsNullOrWhiteSpace(model))
            return ModelNotResolved(kind, request.ClassName);
        if (RequireCustomModel(kind, request.ClassName, model!, repo, "its declaration cannot be replaced") is { } notCustom)
            return notCustom;
        if (store.Admit(kind, request.ClassName, model!, repo) is { } refused)
            return refused;

        var (xml, doc, readFailure) = store.Read(kind, request.ClassName);
        if (readFailure is not null) return readFailure;

        var root = doc!.Root!;
        var sourceCode = root.Elements().FirstOrDefault(e => e.Name.LocalName == "SourceCode") ?? AddChild(root, "SourceCode");
        var declaration = sourceCode.Elements().FirstOrDefault(e => e.Name.LocalName == "Declaration");
        var oldDeclaration = declaration?.Value ?? string.Empty;
        if (declaration is null)
        {
            declaration = AddChild(sourceCode, "Declaration");
            D365FO.Core.Scaffolding.ContractOrderCanonicalizer.Apply(doc);
        }
        declaration.ReplaceAll(new XCData(request.Source));

        var warnings = new List<string>();
        if (store.Write(kind, request.ClassName, model!, xml!, doc,
                $"modify class-declaration {request.ClassName}", warnings, "classDeclaration") is { } writeFailure)
            return writeFailure;

        return ToolResult<object>.Success(new
        {
            kind,
            name = request.ClassName,
            model,
            source = store.Name,
            output = store.Output,
            mode = "declaration",
            oldDeclaration,
            newDeclaration = request.Source,
        }, warnings);
    }

    private static readonly System.Text.RegularExpressions.Regex DeclarationHeader = new(
        @"^\s*(?:\[[^\[\]]*(?:\[[^\[\]]*\][^\[\]]*)*\]\s*)*" +
        @"(?:(?:public|internal|private|protected|final|abstract|static)\s+)*" +
        @"(?:class|interface)\s+(?<name>\w+)" +
        @"(?:\s+extends\s+\w+(?:\s*,\s*\w+)*)?(?:\s+implements\s+\w+(?:\s*,\s*\w+)*)?\s*$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// A declaration is one header — attributes, modifiers, <c>class</c>/<c>interface</c>, the
    /// class's own name, <c>extends</c>/<c>implements</c> — and one brace block of member
    /// declarations. Anything before the header, after the closing brace, or a nested block
    /// (a method body) is refused: the provider would keep it in the declaration verbatim.
    /// </summary>
    internal static ToolResult<object>? CheckDeclaration(string? source, string? className)
    {
        if (string.IsNullOrWhiteSpace(className))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "Class name is required.");
        if (string.IsNullOrWhiteSpace(source))
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "The declaration source is required: the class header and its member variables in braces.",
                "CLI: --source <XPP> or --source-file <PATH>. MCP: `source` with declaration=true.");
        }

        var masked = XppLexer.Mask(source);
        var open = masked.IndexOf('{');
        var header = open < 0 ? null : DeclarationHeader.Match(masked[..open]);
        if (header is null || !header.Success)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "The declaration must start with the class header (attributes, modifiers, `class <Name>`, extends/implements) " +
                "followed by `{` — nothing else may come before it.",
                $"For example: public class {className} extends RunBase {{ int counter; }}");
        }
        var name = header.Groups["name"].Value;
        if (!string.Equals(name, className, StringComparison.OrdinalIgnoreCase))
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"The declaration names class '{name}', but the class being changed is '{className}'.",
                "Renaming a class is not a declaration change.");
        }

        var close = -1;
        for (var i = open + 1; i < masked.Length; i++)
        {
            if (masked[i] == '{')
            {
                return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "The declaration contains a nested block — a method body belongs in its own method, not the declaration.",
                    $"Add methods with `d365fo modify add-method class {className} <METHOD> --source ...`.");
            }
            if (masked[i] == '}') { close = i; break; }
        }
        if (close < 0)
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "The declaration's brace block is not closed.");
        if (!string.IsNullOrWhiteSpace(masked[(close + 1)..]))
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "Text follows the declaration's closing brace. A declaration is the header and one brace block only.",
                $"Add methods with `d365fo modify add-method class {className} <METHOD> --source ...`.");
        }
        return null;
    }

    // ------------------------------------------------------------------ shared legs

    private static ToolResult<object>? CheckNames(string? kind, string? objectName, string? methodName)
    {
        if (!AddableKinds.Contains((kind ?? string.Empty).Trim()))
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"Kind '{kind}' is not supported here. Supported: {string.Join(", ", AddableKinds)}.");
        }
        if (string.IsNullOrWhiteSpace(objectName))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "Object name is required.");
        if (string.IsNullOrWhiteSpace(methodName))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "Method name is required.");
        return null;
    }

    /// <summary>
    /// Refuses an object outside the configured custom models. Runs before anything is read,
    /// journaled or written: the source-level edits here are overlayering when aimed at a
    /// Microsoft or ISV model.
    /// </summary>
    private static ToolResult<object>? RequireCustomModel(
        string kind, string objectName, string model, MetadataRepository? repo, string consequence)
    {
        if (ObjectModifyEngine.IsCustomModel(model, repo)) return null;
        return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
            $"{kind} '{objectName}' belongs to model '{model}', which is not a configured custom model, so {consequence}.",
            kind == "class"
                ? $"Work in an extension class in your model instead (`d365fo generate coc {objectName}` " +
                  "creates one), or add the model to D365FO_CUSTOM_MODELS if you own it."
                : $"Work in an extension class of the {kind} in your model instead, " +
                  "or add the model to D365FO_CUSTOM_MODELS if you own it.");
    }

    /// <summary>
    /// A table's methods sit beside its declaration, <c>public class &lt;Table&gt; extends common</c>.
    /// Adds the standard one when it is missing; refuses one that names another type.
    /// </summary>
    private static ToolResult<object>? EnsureTableDeclaration(XElement sourceCode, string table)
    {
        var declaration = sourceCode.Elements().FirstOrDefault(e => e.Name.LocalName == "Declaration");
        if (declaration is null || string.IsNullOrWhiteSpace(declaration.Value))
        {
            declaration ??= AddChild(sourceCode, "Declaration");
            declaration.ReplaceAll(new XCData($"\npublic class {table} extends common\n{{\n}}\n"));
            return null;
        }
        var masked = XppLexer.Mask(declaration.Value);
        var open = masked.IndexOf('{');
        var header = open < 0 ? null : DeclarationHeader.Match(masked[..open]);
        if (header is { Success: true }
            && string.Equals(header.Groups["name"].Value, table, StringComparison.OrdinalIgnoreCase)
            && System.Text.RegularExpressions.Regex.IsMatch(masked[..open], @"\bextends\s+common\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return null;
        return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
            $"Table '{table}' has a declaration that is not `public class {table} extends common`; it is left as it is.",
            "Fix the table's declaration in Visual Studio, then add the method again.");
    }

    /// <summary>Where an object is read from and written to: the live object, or a staged file.</summary>
    private abstract class ObjectStore
    {
        public abstract string Name { get; }

        public virtual string? Output => null;

        /// <summary>Store-specific refusals, checked before anything is read, journaled or written.</summary>
        public virtual ToolResult<object>? Admit(string kind, string objectName, string model, MetadataRepository? repo) => null;

        public abstract (string? Xml, XDocument? Doc, ToolResult<object>? Failure) Read(string kind, string objectName);

        /// <summary>Journals the pre-image and writes <paramref name="doc"/>; null on success.</summary>
        public abstract ToolResult<object>? Write(
            string kind, string objectName, string model, string preXml, XDocument doc, string command,
            List<string> warnings, string member);
    }

    private sealed class LiveStore(BridgeClient client, string? journalDbOverride) : ObjectStore
    {
        public override string Name => "bridge";

        public override (string? Xml, XDocument? Doc, ToolResult<object>? Failure) Read(string kind, string objectName)
            => ReadLive(client, kind, objectName);

        public override ToolResult<object>? Write(
            string kind, string objectName, string model, string preXml, XDocument doc, string command,
            List<string> warnings, string member)
        {
            // The pre-image goes in first, so a crash mid-write still leaves an undo record.
            ObjectModifyEngine.RecordJournalEntry(
                new ObjectModifyEngine.WriteTarget(kind, objectName, model, IsExtension: false, Exists: true),
                preXml, command, journalDbOverride);
            if (WriteBack(client, kind, objectName, model, doc.ToString(SaveOptions.DisableFormatting)) is { } failure)
                return failure;

            // Index refresh is model-scoped, so it is suggested rather than run re-entrantly here.
            warnings.Add($"Index not auto-refreshed — run `d365fo index refresh --model {model}` so '{member}' is searchable.");
            return null;
        }
    }

    private sealed class StagedStore(Staging staging) : ObjectStore
    {
        private static readonly IReadOnlyDictionary<string, string> Roots = new Dictionary<string, string>
        {
            ["class"] = "AxClass",
            ["table"] = "AxTable",
            ["form"] = "AxForm",
        };

        public override string Name => "staged";

        public override string? Output => Path.GetFullPath(staging.Out);

        public override ToolResult<object>? Admit(string kind, string objectName, string model, MetadataRepository? repo)
        {
            if (!Roots.ContainsKey(kind))
                return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"Staging supports {string.Join(", ", Roots.Keys)}, not '{kind}'.");
            if (string.IsNullOrWhiteSpace(staging.InputXml) || string.IsNullOrWhiteSpace(staging.Out))
                return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "Staging needs both the input file and the output path.", "CLI: --input-xml <PATH> --out <PATH>.");
            var input = Path.GetFullPath(staging.InputXml);
            var output = Path.GetFullPath(staging.Out);
            if (string.Equals(input, output, StringComparison.OrdinalIgnoreCase)
                || string.Equals(input, output + ".bak", StringComparison.OrdinalIgnoreCase))
                return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "The staged output or its backup may not overwrite its input.",
                    "Write to a separate path and review it before copying it over.");
            return RequireCustomModel(kind, objectName, model, repo, "it cannot be staged for editing");
        }

        public override (string? Xml, XDocument? Doc, ToolResult<object>? Failure) Read(string kind, string objectName)
        {
            if (!File.Exists(staging.InputXml))
                return (null, null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"No such file: {staging.InputXml}"));
            string xml;
            XDocument doc;
            try
            {
                xml = File.ReadAllText(staging.InputXml);
                doc = XDocument.Parse(xml);
            }
            catch (Exception ex)
            {
                return (null, null, ToolResult<object>.Fail("READ_FAILED", $"Could not read {staging.InputXml}: {ex.Message}"));
            }

            var rootName = doc.Root?.Name.LocalName ?? string.Empty;
            if (!string.Equals(rootName, Roots[kind], StringComparison.Ordinal))
            {
                return (null, null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    rootName.EndsWith("Extension", StringComparison.Ordinal)
                        ? $"{rootName} has no SourceCode in its contract, so it cannot hold methods or a declaration."
                        : $"The staged file's root is <{rootName}>, but a {kind} is <{Roots[kind]}>.",
                    rootName.EndsWith("Extension", StringComparison.Ordinal)
                        ? "Put the code in an extension class instead (`d365fo generate coc`)."
                        : null));
            }
            var name = doc.Root!.Elements().FirstOrDefault(e => e.Name.LocalName == "Name")?.Value;
            if (!string.Equals(name, objectName, StringComparison.OrdinalIgnoreCase))
                return (null, null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"The staged file holds '{name}', not '{objectName}'."));
            return (xml, doc, null);
        }

        public override ToolResult<object>? Write(
            string kind, string objectName, string model, string preXml, XDocument doc, string command,
            List<string> warnings, string member)
        {
            try
            {
                // Boundary-guarded and journaled by the writer itself; refuses an existing file without Overwrite.
                D365FO.Core.Scaffolding.ScaffoldFileWriter.Write(doc, staging.Out, staging.Overwrite);
                return null;
            }
            catch (IOException ex) when (File.Exists(staging.Out) && !staging.Overwrite)
            {
                return ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists, ex.Message, "Pass --overwrite (MCP: overwrite=true) to replace it.");
            }
            catch (Exception ex)
            {
                return ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed, $"Could not write {staging.Out}: {ex.Message}");
            }
        }
    }

    private static (string? Model, ToolResult<object>? Failure) ResolveModel(
        string kind, string objectName, string? model, MetadataRepository? repo)
    {
        var indexedModel = repo is null ? null : kind switch
        {
            "class" => repo.GetClassDetails(objectName)?.Class.Model,
            "table" => repo.GetTableDetails(objectName)?.Table.Model,
            "edt" => repo.GetEdt(objectName)?.Model,
            "form" => repo.GetForm(objectName)?.Form.Model,
            _ => null,
        };
        if (!string.IsNullOrWhiteSpace(model) && !string.IsNullOrWhiteSpace(indexedModel)
            && !string.Equals(model, indexedModel, StringComparison.OrdinalIgnoreCase))
        {
            return (null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"Model '{model}' does not match the indexed owner '{indexedModel}' of {kind} '{objectName}'.",
                "Refresh the index if it is stale, or omit --model to use the indexed owner."));
        }
        return (indexedModel ?? model, null);
    }

    private static ToolResult<object> ModelNotResolved(string kind, string objectName)
        => ToolResult<object>.Fail(NotFoundCodeFor(kind),
            $"{kind} '{objectName}' was not found in the SQLite index and no --model override was supplied.",
            "Run `d365fo index build` + `d365fo index extract`, or pass --model <MODEL> explicitly.");

    /// <summary>Read the live object as XML through the bridge and parse it.</summary>
    private static (string? Xml, XDocument? Doc, ToolResult<object>? Failure) ReadLive(
        BridgeClient client, string kind, string objectName)
    {
        JsonObject? readResult;
        try
        {
            readResult = client.SendAsync("readObjectXml", new JsonObject { ["kind"] = kind, ["name"] = objectName })
                .GetAwaiter().GetResult();
        }
        catch (BridgeException ex)
        {
            return (null, null, ToolResult<object>.Fail(D365FoErrorCodes.BridgeRequired, "Bridge error while reading the object: " + ex.Message));
        }
        if (readResult is null)
            return (null, null, ToolResult<object>.Fail(D365FoErrorCodes.BridgeRequired, "Bridge returned no result for readObjectXml."));
        if ((bool?)readResult["ok"] != true)
        {
            var code = (string?)readResult["error"] ?? "READ_FAILED";
            var msg = (string?)readResult["message"] ?? "unknown error";
            return (null, null, ToolResult<object>.Fail(code == "NOT_FOUND" ? NotFoundCodeFor(kind) : code,
                $"Bridge could not read {kind} '{objectName}': {msg}"));
        }
        var xml = (string?)readResult["xml"];
        if (string.IsNullOrWhiteSpace(xml))
            return (null, null, ToolResult<object>.Fail("READ_FAILED", "Bridge returned an empty xml payload for " + objectName + "."));

        try
        {
            return (xml, XDocument.Parse(xml), null);
        }
        catch (Exception ex)
        {
            return (null, null, ToolResult<object>.Fail("READ_FAILED", "Could not parse XML returned by the bridge: " + ex.Message));
        }
    }

    /// <summary>Write the edited object back through the bridge's <c>updateObject</c>; null on success.</summary>
    private static ToolResult<object>? WriteBack(BridgeClient client, string kind, string objectName, string model, string newXml)
    {
        JsonObject? updateResult;
        try
        {
            updateResult = client.SendAsync("updateObject", new JsonObject
            {
                ["kind"] = kind,
                ["name"] = objectName,
                ["model"] = model,
                ["xml"] = newXml,
            }).GetAwaiter().GetResult();
        }
        catch (BridgeException ex)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed, "Bridge error while writing the object: " + ex.Message);
        }
        if (updateResult is null)
            return ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed, "Bridge returned no result for updateObject.");
        if ((bool?)updateResult["ok"] != true)
        {
            var code = (string?)updateResult["error"] ?? D365FoErrorCodes.WriteFailed;
            var msg = (string?)updateResult["message"] ?? "unknown error";
            return ToolResult<object>.Fail(code, $"Bridge could not update {kind} '{objectName}': {msg}");
        }
        return null;
    }

    private static XElement AddChild(XElement parent, string localName)
    {
        var child = new XElement(parent.Name.Namespace + localName);
        parent.Add(child);
        return child;
    }

    /// <summary>
    /// Grounding token (opt-in enforcement, same convention as
    /// <c>D365FO.Cli.Commands.Generate.GroundingGate</c>) plus an <b>unconditional</b>
    /// reference/BP validation gate — acceptance criteria for #112 requires the write
    /// to be blocked on validation failure regardless of D365FO_GROUNDING_ENFORCE,
    /// since this mutates a live, already-shipped object rather than a scaffold file.
    /// </summary>
    private static (object Grounding, ToolResult<object>? Failure) CheckGrounding(
        ModifyRequest request, MetadataRepository? repo, List<string> warnings)
    {
        int refErrors = 0, refWarnings = 0, bpErrors = 0, bpWarnings = 0, verified = 0;
        var violationDetails = new List<string>();

        if (repo is not null)
        {
            try
            {
                var code = (string.IsNullOrWhiteSpace(request.NewBody) ? request.NewSource : request.NewBody) ?? string.Empty;
                var resolved = ReferenceResolver.Resolve(code, repo);
                verified = resolved.VerifiedCount;
                foreach (var v in resolved.Violations)
                {
                    if (v.Severity == "error") refErrors++; else refWarnings++;
                    violationDetails.Add($"[{v.Kind}] line {v.Line}: {v.Identifier} — {v.Detail}");
                }

                var stats = repo.HasPropertyStats() ? repo : (IPropertyStatsProvider?)null;
                foreach (var v in XppValidator.Validate(code, XppValidator.CodeTypeXpp, stats, ownerKind: request.Kind))
                {
                    if (v.Severity == "error") bpErrors++; else bpWarnings++;
                    violationDetails.Add($"[{v.Rule}] line {v.Line}: {v.Excerpt} — {v.Fix}");
                }
            }
            catch (Exception ex)
            {
                warnings.Add("validation self-check skipped: " + ex.Message);
            }
        }
        else
        {
            warnings.Add("validation self-check skipped: no index available (run `d365fo index build` + `d365fo index extract`).");
        }

        var enforceToken = ProvenanceStore.EnforcementEnabled;
        bool tokenValid = false;
        string? tokenReason = null;
        if (!string.IsNullOrWhiteSpace(request.GroundingToken) || enforceToken)
        {
            (tokenValid, var reason) = ProvenanceStore.Validate(request.GroundingToken, request.ObjectName);
            if (!tokenValid)
            {
                tokenReason = reason;
                if (enforceToken)
                {
                    var groundingFail = new
                    {
                        enforced = true,
                        tokenValid = false,
                    };
                    return (groundingFail, ToolResult<object>.Fail(D365FoErrorCodes.GroundingRequired, reason,
                        $"Run `d365fo prepare change {request.ObjectName} --method {request.MethodName}` and pass the returned token via --grounding-token."));
                }
                warnings.Add("grounding: " + reason);
            }
        }

        var grounding = new
        {
            enforced = enforceToken,
            tokenSupplied = !string.IsNullOrWhiteSpace(request.GroundingToken),
            tokenValid,
            tokenReason,
            verifiedReferences = verified,
            referenceErrors = refErrors,
            referenceWarnings = refWarnings,
            bpErrors,
            bpWarnings,
            violations = violationDetails.Count > 0 ? violationDetails : null,
        };

        if (refErrors > 0 || bpErrors > 0)
        {
            return (grounding, ToolResult<object>.Fail(D365FoErrorCodes.ValidationFailed,
                $"New body for {request.ObjectName}::{request.MethodName} contains {refErrors} unresolved reference(s) " +
                $"and {bpErrors} BP error(s):\n" + string.Join("\n", violationDetails),
                "Fix the identifiers / BP issues (`d365fo validate references`, `d365fo validate xpp`), then retry. " +
                "Unlike `generate`, this gate is not bypassable via D365FO_GROUNDING_ENFORCE — it always blocks writes to a live object."));
        }

        foreach (var detail in violationDetails)
            warnings.Add("validation: " + detail);

        return (grounding, null);
    }

    /// <summary>
    /// Checks that need no bridge: exactly one of body and source, a body that is not a whole
    /// declaration, a source that declares this one method. <see cref="Modify"/> runs them before
    /// the bridge gate, so a malformed call is answered the same way on any machine.
    /// </summary>
    internal static ToolResult<object>? CheckInput(ModifyRequest request)
    {
        var hasBody = !string.IsNullOrWhiteSpace(request.NewBody);
        var hasSource = !string.IsNullOrWhiteSpace(request.NewSource);
        if (hasBody == hasSource)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                hasBody
                    ? "Pass either a body or a full source, not both."
                    : "A method body (or a full method source) is required.",
                "--body (MCP: `body`) takes the statements between the braces and keeps the signature. " +
                "--source (MCP: `source`) replaces the whole method, signature included.");
        }

        // A full declaration passed as a body would be spliced inside the old method's braces.
        if (hasBody && MethodSourceSplicer.RefuseDeclarationAsBody(request.NewBody!, request.MethodName ?? string.Empty) is { } refusal)
            return ToolResult<object>.Fail(refusal.Code!, refusal.Error!, refusal.Hint);

        return hasSource ? CheckFullSource(request.NewSource!, request.MethodName ?? string.Empty) : null;
    }

    /// <summary>
    /// A full source must declare exactly one method, under the method's own name. Otherwise the
    /// write would leave a <c>&lt;Method&gt;</c> node the metadata provider rejects (XML014).
    /// </summary>
    private static ToolResult<object>? CheckFullSource(string source, string methodName)
    {
        var declared = MethodSourceSplicer.DeclaredMethodNames(source);
        if (declared is null)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                "The source cannot be checked statically (a macro-declared method, or unbalanced braces).",
                "Pass a complete X++ method with balanced braces, or edit this method in Visual Studio.");
        }

        if (declared.Count == 0)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"--source declares no method. It replaces the whole method, so it needs the signature of '{methodName}' and its braces.",
                "To replace only the statements and keep the signature, use --body (MCP: `body`) instead.");
        }

        if (declared.Count > 1)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"--source declares {declared.Count} methods ({string.Join(", ", declared)}). One <Method> node holds one method.",
                "Pass one method. Add further methods with `generate` instead.");
        }

        if (!string.Equals(declared[0], methodName, StringComparison.OrdinalIgnoreCase))
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"--source declares '{declared[0]}', but the method being replaced is '{methodName}'.",
                "Keep the method's name. Renaming a method is not a body change.");
        }

        return null;
    }

    /// <summary>
    /// True for an interface: the <c>IsInterface</c> property when the XML carries it, else the
    /// <c>interface</c> keyword in the declaration's header (the on-disk AOT file has only that).
    /// </summary>
    private static bool IsInterface(XElement? root)
    {
        var value = root?.Elements().FirstOrDefault(e => e.Name.LocalName == "IsInterface")?.Value?.Trim();
        if (string.Equals(value, "Yes", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase))
            return true;

        var declaration = root?.Descendants().FirstOrDefault(e => e.Name.LocalName == "Declaration")?.Value;
        if (string.IsNullOrEmpty(declaration)) return false;
        var blanked = AotMethodSourceRules.BlankComments(declaration);
        var open = blanked.IndexOf('{');
        var header = open < 0 ? blanked : blanked[..open];
        return System.Text.RegularExpressions.Regex.IsMatch(header, @"\binterface\b");
    }

    private static string NotFoundCodeFor(string kind) => kind switch
    {
        "class" => D365FoErrorCodes.ClassNotFound,
        "table" => D365FoErrorCodes.TableNotFound,
        "edt" => D365FoErrorCodes.EdtNotFound,
        "form" => D365FoErrorCodes.FormNotFound,
        _ => "NOT_FOUND",
    };

    /// <summary>
    /// Locate the top-level method container: a direct child <c>&lt;Methods&gt;</c>
    /// of the root (AxTable's shape) or a <c>&lt;Methods&gt;</c> whose parent is
    /// <c>&lt;SourceCode&gt;</c> (AxClass/AxForm's shape) — mirrors the same
    /// resolution order <c>MetadataExtractor.ExtractMethodsWithSources</c> uses, so
    /// "the method the index knows about" and "the method this command edits" never
    /// disagree. Deliberately ignores nested Methods containers under DataSources/
    /// DataControls (form datasource/control override methods — see
    /// <c>FormMethodScaffolder</c>, which has its own dedicated commands).
    /// </summary>
    internal static XElement? LocateMethodsContainer(XElement? root)
    {
        if (root is null) return null;
        return root.Elements().FirstOrDefault(x => x.Name.LocalName == "Methods")
               ?? root.Descendants().FirstOrDefault(x =>
                   x.Name.LocalName == "Methods" &&
                   x.Parent is { } p && p.Name.LocalName == "SourceCode");
    }

    private static string? Local(XElement parent, string localName)
        => parent.Elements().FirstOrDefault(e => e.Name.LocalName == localName)?.Value;
}
