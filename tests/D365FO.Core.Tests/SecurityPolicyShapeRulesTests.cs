using D365FO.Core.Validation;

namespace D365FO.Core.Tests;

public class SecurityPolicyShapeRulesTests
{
    private const string Xsi = "http://www.w3.org/2001/XMLSchema-instance";

    private static IReadOnlyList<XppViolation> Validate(string xml)
        => XppValidator.Validate(xml, XppValidator.CodeTypeXmlAny);

    [Fact]
    public void Policy_items_without_a_concrete_type_are_rejected()
    {
        var violations = Validate("""
            <AxSecurityPolicy>
              <ConstrainedTables>
                <AxSecurityPolicyConstrainedEntity>
                  <Name>SampleChild</Name>
                  <TableRelation>SampleParentRelation</TableRelation>
                </AxSecurityPolicyConstrainedEntity>
              </ConstrainedTables>
            </AxSecurityPolicy>
            """);

        var finding = Assert.Single(violations, v => v.Rule == SecurityPolicyShapeRules.RuleMissingConstrainedTableType);
        Assert.Equal("error", finding.Severity);
        Assert.Contains("AxSecurityPolicyConstrainedTable", finding.Fix);
    }

    [Fact]
    public void Explicit_base_type_is_rejected_too()
    {
        var xml = $"""
            <AxSecurityPolicy xmlns:i="{Xsi}">
              <ConstrainedTables>
                <AxSecurityPolicyConstrainedEntity i:type="AxSecurityPolicyConstrainedEntity">
                  <Name>SampleChild</Name>
                </AxSecurityPolicyConstrainedEntity>
              </ConstrainedTables>
            </AxSecurityPolicy>
            """;

        Assert.Contains(Validate(xml), v => v.Rule == SecurityPolicyShapeRules.RuleMissingConstrainedTableType);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Concrete_table_without_a_relation_is_rejected(string? relation)
    {
        var relationElement = relation is null ? string.Empty : $"<TableRelation>{relation}</TableRelation>";
        var xml = $"""
            <AxSecurityPolicy xmlns:i="{Xsi}">
              <ConstrainedTables>
                <AxSecurityPolicyConstrainedEntity i:type="AxSecurityPolicyConstrainedTable">
                  <Name>SampleChild</Name>
                  {relationElement}
                </AxSecurityPolicyConstrainedEntity>
              </ConstrainedTables>
            </AxSecurityPolicy>
            """;

        Assert.Contains(Validate(xml), v => v.Rule == SecurityPolicyShapeRules.RuleMissingTableRelation);
    }

    [Fact]
    public void Concrete_nested_tables_with_relations_pass()
    {
        var xml = $"""
            <AxSecurityPolicy xmlns:i="{Xsi}">
              <ConstrainedTables>
                <AxSecurityPolicyConstrainedEntity i:type="AxSecurityPolicyConstrainedTable">
                  <Name>SampleHeader</Name>
                  <ConstrainedTables>
                    <AxSecurityPolicyConstrainedEntity i:type="AxSecurityPolicyConstrainedTable">
                      <Name>SampleLine</Name>
                      <TableRelation>SampleHeaderRelation</TableRelation>
                    </AxSecurityPolicyConstrainedEntity>
                  </ConstrainedTables>
                  <TableRelation>SampleParentRelation</TableRelation>
                </AxSecurityPolicyConstrainedEntity>
              </ConstrainedTables>
            </AxSecurityPolicy>
            """;

        Assert.DoesNotContain(Validate(xml), v =>
            v.Rule is SecurityPolicyShapeRules.RuleMissingConstrainedTableType
                or SecurityPolicyShapeRules.RuleMissingTableRelation);
    }

    [Fact]
    public void Constrained_expression_subtypes_are_not_treated_as_tables()
    {
        var xml = $"""
            <AxSecurityPolicy xmlns:i="{Xsi}">
              <ConstrainedTables>
                <AxSecurityPolicyConstrainedEntity i:type="AxSecurityPolicyConstrainedExpression">
                  <Name>SampleExpression</Name>
                  <Value>SampleValue</Value>
                </AxSecurityPolicyConstrainedEntity>
              </ConstrainedTables>
            </AxSecurityPolicy>
            """;

        Assert.DoesNotContain(Validate(xml), v =>
            v.Rule is SecurityPolicyShapeRules.RuleMissingConstrainedTableType
                or SecurityPolicyShapeRules.RuleMissingTableRelation);
    }

    [Fact]
    public void The_rule_does_not_apply_to_other_aot_families()
    {
        var xml = $"""
            <AxTable xmlns:i="{Xsi}">
              <Name>SampleTable</Name>
              <Fields>
                <AxSecurityPolicyConstrainedEntity i:type="AxSecurityPolicyConstrainedTable" />
              </Fields>
            </AxTable>
            """;

        Assert.DoesNotContain(Validate(xml), v =>
            v.Rule is SecurityPolicyShapeRules.RuleMissingConstrainedTableType
                or SecurityPolicyShapeRules.RuleMissingTableRelation);
    }
}
