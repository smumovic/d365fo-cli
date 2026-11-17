using D365FO.Cli.Commands.Generate;
using D365FO.Core.Index;

namespace D365FO.Cli.Tests;

public class GenerateSecurityPolicyCommandTests
{
    [Fact]
    public void Constrained_option_parses_a_nested_path_with_explicit_relations()
    {
        var parsed = GenerateSecurityPolicyCommand.ParseConstrained(
            ["SampleHeader@HeaderParentRelation/SampleLine@LineHeaderRelation"],
            "SampleParent",
            _ => throw new InvalidOperationException("Explicit relations should not query the index."));

        var header = Assert.Single(parsed);
        Assert.Equal("SampleHeader", header.Name);
        Assert.Equal("HeaderParentRelation", header.TableRelation);
        Assert.True(header.Constrained);

        var line = Assert.Single(header.Children!);
        Assert.Equal("SampleLine", line.Name);
        Assert.Equal("LineHeaderRelation", line.TableRelation);
    }

    [Fact]
    public void Constrained_option_resolves_only_a_unique_relation_to_the_parent()
    {
        var parsed = GenerateSecurityPolicyCommand.ParseConstrained(
            ["SampleChild"],
            "SampleParent",
            _ => [new RelationInfo("SampleChild", "SampleParent", null, "ChildParentRelation")]);

        Assert.Equal("ChildParentRelation", Assert.Single(parsed).TableRelation);
    }

    [Fact]
    public void Constrained_option_rejects_missing_or_ambiguous_relations()
    {
        var noRelation = Assert.Throws<ArgumentException>(() =>
            GenerateSecurityPolicyCommand.ParseConstrained(["SampleChild"], "SampleParent", _ => []));
        Assert.Contains("--constrained SampleChild@", noRelation.Message);

        var ambiguous = Assert.Throws<ArgumentException>(() =>
            GenerateSecurityPolicyCommand.ParseConstrained(
                ["SampleChild"],
                "SampleParent",
                _ =>
                [
                    new RelationInfo("SampleChild", "SampleParent", null, "FirstRelation"),
                    new RelationInfo("SampleChild", "SampleParent", null, "SecondRelation"),
                ]));
        Assert.Contains("No unique relation", ambiguous.Message);
    }

    [Theory]
    [InlineData("SampleChild@FirstRelation@SecondRelation")]
    [InlineData("@ChildParentRelation")]
    [InlineData("SampleHeader@HeaderParentRelation/@LineHeaderRelation")]
    [InlineData("SampleChild@ChildParentRelation:unconstraind")]
    [InlineData("SampleChild@ChildParentRelation:")]
    [InlineData(":unconstrained")]
    [InlineData("SampleHeader@HeaderParentRelation//SampleLine@LineHeaderRelation")]
    [InlineData("Sample Child@ChildParentRelation")]
    [InlineData("SampleChild@Child-Parent")]
    [InlineData("")]
    [InlineData("   ")]
    public void Constrained_option_rejects_malformed_segments(string spec)
    {
        Assert.Throws<ArgumentException>(() =>
            GenerateSecurityPolicyCommand.ParseConstrained([spec], "SampleParent", _ => []));
    }

    [Fact]
    public void Constrained_option_uses_the_indexed_table_spelling()
    {
        var parsed = GenerateSecurityPolicyCommand.ParseConstrained(
            ["samplechild"],
            "SampleParent",
            table => table == "SampleChild"
                ? [new RelationInfo("SampleChild", "SampleParent", null, "ChildParentRelation")]
                : [],
            table => table.Equals("SampleChild", StringComparison.OrdinalIgnoreCase) ? "SampleChild" : null);

        var child = Assert.Single(parsed);
        Assert.Equal("SampleChild", child.Name);
        Assert.Equal("ChildParentRelation", child.TableRelation);
    }

    [Fact]
    public void Unconstrained_marker_applies_to_the_leaf_not_its_path()
    {
        var parsed = GenerateSecurityPolicyCommand.ParseConstrained(
            ["SampleHeader@HeaderParentRelation/SampleLine@LineHeaderRelation:unconstrained"],
            "SampleParent",
            _ => []);

        var header = Assert.Single(parsed);
        var line = Assert.Single(header.Children!);
        Assert.True(header.Constrained);
        Assert.False(line.Constrained);
    }
}
