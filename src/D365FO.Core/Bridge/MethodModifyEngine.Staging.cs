using System.Xml.Linq;
using D365FO.Core.Index;

namespace D365FO.Core.Bridge;

/// <summary>
/// Where the method-level edits read and write an object: the live object through the bridge,
/// or — staged — an AOT file read from one path and written to another, with no bridge at all.
/// </summary>
public static partial class MethodModifyEngine
{
    /// <summary>
    /// Offline staging: read the object from <c>InputXml</c> (an AOT file) and write the edited
    /// document to <c>Out</c> instead of round-tripping the live object through the bridge.
    /// </summary>
    /// <remarks>
    /// The input is never written in place, the object must belong to a configured custom model
    /// (an explicit model may name an owner the index lacks, but cannot contradict one it has),
    /// and the file's root must be the kind's own type — an extension root
    /// (<c>AxTableExtension</c>, <c>AxFormExtension</c>) has no <c>SourceCode</c> in its contract.
    /// </remarks>
    public sealed record Staging(string InputXml, string Out, bool Overwrite = false);

    /// <summary>Run <paramref name="run"/> against the staged file, or the live object through the bridge.</summary>
    private static ToolResult<object> WithStore(
        string command, Staging? stage, BridgeOptions? bridgeOptions, Func<ObjectStore, ToolResult<object>> run)
        => stage is not null
            ? run(new StagedStore(stage))
            : WithBridge(command, bridgeOptions, client => run(new LiveStore(client, null)));

    private abstract class ObjectStore
    {
        /// <summary>The result's <c>source</c>: <c>bridge</c> or <c>staged</c>.</summary>
        public abstract string Name { get; }

        /// <summary>The written file, for a staged edit.</summary>
        public virtual string? Output => null;

        public bool IsLive => this is LiveStore;

        /// <summary>Refusals of this store, checked before anything is read, journaled or written.</summary>
        public virtual ToolResult<object>? Admit(string kind, string objectName, string model, MetadataRepository? repo) => null;

        public abstract (string? Xml, XDocument? Doc, ToolResult<object>? Failure) Read(string kind, string objectName);

        /// <summary>Journals the pre-image and writes <paramref name="doc"/>; null on success.</summary>
        public abstract ToolResult<object>? Write(
            string kind, string objectName, string model, string preXml, XDocument doc, string command);
    }

    private sealed class LiveStore(BridgeClient client, string? journalDbOverride) : ObjectStore
    {
        public override string Name => "bridge";

        public override (string? Xml, XDocument? Doc, ToolResult<object>? Failure) Read(string kind, string objectName)
            => ReadLive(client, kind, objectName);

        public override ToolResult<object>? Write(
            string kind, string objectName, string model, string preXml, XDocument doc, string command)
        {
            // The pre-image goes in first, so a crash mid-write still leaves an undo record.
            ObjectModifyEngine.RecordJournalEntry(
                new ObjectModifyEngine.WriteTarget(kind, objectName, model, IsExtension: false, Exists: true),
                preXml, command, journalDbOverride);
            return WriteBack(client, kind, objectName, model, doc.ToString(SaveOptions.DisableFormatting));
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
            {
                return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"Staging supports {string.Join(", ", Roots.Keys)}, not '{kind}'.");
            }
            if (string.IsNullOrWhiteSpace(staging.InputXml) || string.IsNullOrWhiteSpace(staging.Out))
            {
                return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "Staging needs both the input file and the output path.",
                    "CLI: --input-xml <PATH> --out <PATH>. MCP: `inputXml` and `out`.");
            }
            var input = Path.GetFullPath(staging.InputXml);
            var output = Path.GetFullPath(staging.Out);
            if (string.Equals(input, output, StringComparison.OrdinalIgnoreCase)
                || string.Equals(input, output + ".bak", StringComparison.OrdinalIgnoreCase))
            {
                return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    "The staged output or its backup may not overwrite its input.",
                    "Write to a separate path and review it before copying it over.");
            }

            // Without the bridge, the model only decides whether the edit is allowed at all, so an
            // explicit one must not stand in for the owner the index records.
            var indexed = IndexedOwner(kind, objectName, repo);
            if (!string.IsNullOrWhiteSpace(indexed) && !string.Equals(indexed, model, StringComparison.OrdinalIgnoreCase))
            {
                return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"Model '{model}' does not match the indexed owner '{indexed}' of {kind} '{objectName}'.",
                    "Refresh the index if it is stale, or omit --model to use the indexed owner.");
            }
            if (!ObjectModifyEngine.IsCustomModel(model, repo))
            {
                return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"{kind} '{objectName}' belongs to model '{model}', which is not a configured custom model, so it cannot be staged for editing.",
                    "Add the model to D365FO_CUSTOM_MODELS if you own it; otherwise work in an extension class.");
            }
            return null;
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
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
            {
                return (null, null, ToolResult<object>.Fail("READ_FAILED", $"Could not read {staging.InputXml}: {ex.Message}"));
            }

            var rootName = doc.Root?.Name.LocalName ?? string.Empty;
            if (!string.Equals(rootName, Roots[kind], StringComparison.Ordinal))
            {
                var extension = rootName.EndsWith("Extension", StringComparison.Ordinal);
                return (null, null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    extension
                        ? $"{rootName} has no SourceCode in its contract, so it cannot hold methods or a declaration."
                        : $"The staged file's root is <{rootName}>, but a {kind} is <{Roots[kind]}>.",
                    extension ? "Put the code in an extension class instead (`d365fo generate coc`)." : null));
            }
            var name = doc.Root!.Elements().FirstOrDefault(e => e.Name.LocalName == "Name")?.Value;
            if (!string.Equals(name, objectName, StringComparison.OrdinalIgnoreCase))
            {
                return (null, null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"The staged file holds '{name}', not '{objectName}'."));
            }
            return (xml, doc, null);
        }

        public override ToolResult<object>? Write(
            string kind, string objectName, string model, string preXml, XDocument doc, string command)
        {
            if (File.Exists(staging.Out) && !staging.Overwrite)
            {
                return ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists,
                    $"{Path.GetFullPath(staging.Out)} already exists.", "Pass --overwrite (MCP: overwrite=true) to replace it.");
            }
            try
            {
                // Boundary-guarded and journaled by the writer itself.
                D365FO.Core.Scaffolding.ScaffoldFileWriter.Write(doc, staging.Out, staging.Overwrite);
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                return ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed, $"Could not write {staging.Out}: {ex.Message}");
            }
        }
    }
}
