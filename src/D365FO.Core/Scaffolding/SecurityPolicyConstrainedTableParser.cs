using D365FO.Core.Index;

namespace D365FO.Core.Scaffolding;

/// <summary>Parses constrained-table paths for security-policy generation.</summary>
public static class SecurityPolicyConstrainedTableParser
{
    /// <summary>
    /// Converts table paths into the nested policy tree, resolving omitted relations only when
    /// the index contains exactly one relation from each table to its parent.
    /// </summary>
    /// <param name="raw">Paths of the form <c>Table[@Relation][/Child[@Relation]…][:unconstrained]</c>.</param>
    /// <param name="primaryTable">The policy's primary table, parent of each path's first segment.</param>
    /// <param name="relationsForTable">Relations touching a table, by its indexed spelling.</param>
    /// <param name="resolveTableName">
    /// Optional case-insensitive lookup of a table's indexed spelling. Names it resolves are written
    /// and matched in that spelling; unknown names are kept as given.
    /// </param>
    public static List<SecurityPolicyScaffolder.ConstrainedEntity> Parse(
        string[] raw,
        string primaryTable,
        Func<string, IReadOnlyList<RelationInfo>> relationsForTable,
        Func<string, string?>? resolveTableName = null)
    {
        ArgumentNullException.ThrowIfNull(raw);
        ArgumentNullException.ThrowIfNull(relationsForTable);

        var roots = new List<SecurityPolicyScaffolder.ConstrainedEntity>();
        foreach (var specValue in raw)
        {
            if (string.IsNullOrWhiteSpace(specValue))
                throw new ArgumentException("A constrained-table path cannot be empty.");

            var spec = specValue.Trim();
            var body = spec;
            var constrained = true;
            var marker = spec.IndexOf(':');
            if (marker >= 0)
            {
                var suffix = spec[(marker + 1)..].Trim();
                if (marker == 0 || !suffix.Equals("unconstrained", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException(
                        $"Invalid constrained-table path '{spec}'. The only suffix is ':unconstrained'.");
                body = spec[..marker];
                constrained = false;
            }

            var segments = body.Split('/', StringSplitOptions.TrimEntries);
            if (segments.Any(s => s.Length == 0))
                throw new ArgumentException($"Invalid constrained-table path '{spec}': empty segment.");

            var names = new string[segments.Length];
            var relations = new string[segments.Length];
            for (var i = 0; i < segments.Length; i++)
            {
                var parts = segments[i].Split('@', StringSplitOptions.TrimEntries);
                if (parts.Length > 2 || !IsIdentifier(parts[0]) || (parts.Length == 2 && !IsIdentifier(parts[1])))
                    throw new ArgumentException(
                        $"Invalid constrained-table segment '{segments[i]}'. Use <Table> or <Table>@<Relation>.");

                names[i] = resolveTableName?.Invoke(parts[0]) ?? parts[0];
                var parent = i == 0 ? primaryTable : names[i - 1];
                var relation = parts.Length == 2
                    ? parts[1]
                    : ResolveRelation(relationsForTable(names[i]), names[i], parent);
                if (string.IsNullOrWhiteSpace(relation))
                    throw new ArgumentException(
                        $"No unique relation from '{names[i]}' to '{parent}'. Name it explicitly: --constrained {names[i]}@<RelationName>.");
                relations[i] = relation;
            }

            SecurityPolicyScaffolder.ConstrainedEntity? node = null;
            for (var i = segments.Length - 1; i >= 0; i--)
            {
                node = new SecurityPolicyScaffolder.ConstrainedEntity(
                    names[i],
                    Constrained: node is null ? constrained : true,
                    Children: node is null ? null : [node],
                    TableRelation: relations[i]);
            }
            roots.Add(node!);
        }

        return roots;
    }

    private static bool IsIdentifier(string token)
        => token.Length > 0
           && (char.IsAsciiLetter(token[0]) || token[0] == '_')
           && token.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    private static string? ResolveRelation(IReadOnlyList<RelationInfo> relations, string child, string parent)
    {
        var matches = relations
            .Where(r => string.Equals(r.FromTable, child, StringComparison.OrdinalIgnoreCase)
                     && string.Equals(r.ToTable, parent, StringComparison.OrdinalIgnoreCase)
                     && !string.IsNullOrWhiteSpace(r.RelationName))
            .Select(r => r.RelationName!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return matches.Count == 1 ? matches[0] : null;
    }
}
