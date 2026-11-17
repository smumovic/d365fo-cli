using System.Xml;
using System.Xml.Linq;

namespace D365FO.Core.Validation;

/// <summary>Checks XDS constrained-table entries for types and relations required by database sync.</summary>
public static class SecurityPolicyShapeRules
{
    private static readonly XNamespace Xsi = "http://www.w3.org/2001/XMLSchema-instance";

    /// <summary>A constrained item has no concrete table type, so sync cannot cast it to a table.</summary>
    public const string RuleMissingConstrainedTableType = "XML015";

    /// <summary>A constrained table has no relation connecting it to its parent.</summary>
    public const string RuleMissingTableRelation = "XML016";

    /// <summary>Appends XDS constrained-table shape violations found in <paramref name="xml"/>.</summary>
    public static void Check(string xml, List<XppViolation> violations)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml, LoadOptions.SetLineInfo);
        }
        catch (XmlException)
        {
            return;
        }

        var root = doc.Root;
        if (root?.Name.LocalName != "AxSecurityPolicy") return;

        foreach (var item in root.Descendants()
                     .Where(e => e.Name.LocalName == "AxSecurityPolicyConstrainedEntity"))
        {
            var declaredType = ((string?)item.Attribute(Xsi + "type"))?.Trim();
            var typeName = declaredType?.Split(':').Last();
            var path = "AxSecurityPolicy/ConstrainedTables/AxSecurityPolicyConstrainedEntity";

            if (string.IsNullOrWhiteSpace(typeName) || typeName == "AxSecurityPolicyConstrainedEntity")
            {
                violations.Add(new XppViolation(
                    RuleMissingConstrainedTableType,
                    "error",
                    (item as IXmlLineInfo)?.LineNumber,
                    path,
                    "This item deserializes as AxSecurityPolicyConstrainedEntity, not a concrete table. " +
                    "Set i:type=\"AxSecurityPolicyConstrainedTable\"; database sync casts every policy item to that table type."));
                continue;
            }

            if (typeName != "AxSecurityPolicyConstrainedTable") continue;

            var relation = item.Elements().FirstOrDefault(e => e.Name.LocalName == "TableRelation")?.Value;
            if (!string.IsNullOrWhiteSpace(relation)) continue;

            violations.Add(new XppViolation(
                RuleMissingTableRelation,
                "error",
                (item as IXmlLineInfo)?.LineNumber,
                path + "/TableRelation",
                "A constrained table must name the relation declared on it that joins its parent. " +
                "Set a non-empty <TableRelation> or database synchronization can fail."));
        }
    }
}
