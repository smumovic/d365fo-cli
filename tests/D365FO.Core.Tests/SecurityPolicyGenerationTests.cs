using System.Text.Json;
using System.Xml.Linq;
using D365FO.Core.Index;
using D365FO.Core.Validation;
using D365FO.Mcp;

namespace D365FO.Core.Tests;

public class SecurityPolicyGenerationTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"d365fo-policy-{Guid.NewGuid():N}.sqlite");
    private readonly ToolHandlers _handlers;

    public SecurityPolicyGenerationTests()
    {
        var repo = new MetadataRepository(_dbPath);
        repo.EnsureSchema();
        _handlers = new ToolHandlers(repo);
    }

    public void Dispose()
    {
        SqlitePool.ReleaseFor(_dbPath);
        foreach (var ext in new[] { "", "-wal", "-shm" })
        {
            var path = _dbPath + ext;
            if (File.Exists(path)) File.Delete(path);
        }
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void Mcp_security_policy_generation_accepts_constrained_paths()
    {
        var descriptor = ToolCatalog.All.Single(d => d.Name == "generate_object");
        using var args = JsonDocument.Parse("""
            {
              "objectType": "security-policy",
              "name": "SamplePolicy",
              "constrainedTable": "SampleParent",
              "policyQuery": "SamplePolicyQuery",
              "constrained": ["SampleHeader@HeaderParentRelation/SampleLine@LineHeaderRelation"]
            }
            """);

        var envelope = JsonDocument.Parse(D365Json.Serialize(descriptor.Invoke(_handlers, args.RootElement))).RootElement;
        Assert.True(envelope.GetProperty("ok").GetBoolean());
        var xml = envelope.GetProperty("data").GetProperty("xml").GetString()!;
        var doc = XDocument.Parse(xml);
        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";

        var header = Assert.Single(doc.Root!.Element("ConstrainedTables")!.Elements());
        Assert.Equal("AxSecurityPolicyConstrainedTable", (string?)header.Attribute(xsi + "type"));
        Assert.Equal("HeaderParentRelation", header.Element("TableRelation")!.Value);
        var line = Assert.Single(header.Element("ConstrainedTables")!.Elements());
        Assert.Equal("LineHeaderRelation", line.Element("TableRelation")!.Value);
        Assert.DoesNotContain(XppValidator.Validate(xml, XppValidator.CodeTypeXmlAny), v =>
            v.Rule is SecurityPolicyShapeRules.RuleMissingConstrainedTableType
                or SecurityPolicyShapeRules.RuleMissingTableRelation);
    }

    [Fact]
    public void Mcp_security_policy_generation_reports_an_unresolved_relation_as_bad_input()
    {
        var descriptor = ToolCatalog.All.Single(d => d.Name == "generate_object");
        using var args = JsonDocument.Parse("""
            {
              "objectType": "security-policy",
              "name": "SamplePolicy",
              "constrainedTable": "SampleParent",
              "policyQuery": "SamplePolicyQuery",
              "constrained": ["SampleChild"]
            }
            """);

        var envelope = JsonDocument.Parse(D365Json.Serialize(descriptor.Invoke(_handlers, args.RootElement))).RootElement;
        Assert.False(envelope.GetProperty("ok").GetBoolean());
        Assert.Equal("BAD_INPUT", envelope.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public void Mcp_security_policy_generation_rejects_a_malformed_constrained_segment()
    {
        var descriptor = ToolCatalog.All.Single(d => d.Name == "generate_object");
        using var args = JsonDocument.Parse("""
            {
              "objectType": "security-policy",
              "name": "SamplePolicy",
              "constrainedTable": "SampleParent",
              "constrained": ["SampleChild@FirstRelation@SecondRelation"]
            }
            """);

        var envelope = JsonDocument.Parse(D365Json.Serialize(descriptor.Invoke(_handlers, args.RootElement))).RootElement;
        Assert.False(envelope.GetProperty("ok").GetBoolean());
        Assert.Equal("BAD_INPUT", envelope.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public void Mcp_security_policy_generation_rejects_a_misspelled_unconstrained_marker()
    {
        var descriptor = ToolCatalog.All.Single(d => d.Name == "generate_object");
        using var args = JsonDocument.Parse("""
            {
              "objectType": "security-policy",
              "name": "SamplePolicy",
              "constrainedTable": "SampleParent",
              "constrained": ["SampleChild@ChildParentRelation:unconstraind"]
            }
            """);

        var envelope = JsonDocument.Parse(D365Json.Serialize(descriptor.Invoke(_handlers, args.RootElement))).RootElement;
        Assert.False(envelope.GetProperty("ok").GetBoolean());
        Assert.Equal("BAD_INPUT", envelope.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public void Mcp_security_policy_generation_rejects_a_blank_path_after_a_valid_path()
    {
        var descriptor = ToolCatalog.All.Single(d => d.Name == "generate_object");
        using var args = JsonDocument.Parse("""
            {
              "objectType": "security-policy",
              "name": "SamplePolicy",
              "constrainedTable": "SampleParent",
              "policyQuery": "SamplePolicyQuery",
              "constrained": ["SampleChild@ChildParentRelation", " "]
            }
            """);

        var envelope = JsonDocument.Parse(D365Json.Serialize(descriptor.Invoke(_handlers, args.RootElement))).RootElement;
        Assert.False(envelope.GetProperty("ok").GetBoolean());
        Assert.Equal("BAD_INPUT", envelope.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public void Mcp_security_policy_generation_resolves_a_relation_regardless_of_table_case()
    {
        var repo = new MetadataRepository(_dbPath);
        repo.ApplyExtract(ExtractBatch.Empty("SampleModel") with
        {
            Tables =
            [
                new ExtractedTable("SampleParent", null, "/SampleParent.xml", []),
                new ExtractedTable("SampleChild", null, "/SampleChild.xml", [])
                {
                    Relations = [new ExtractedTableRelation("ChildParentRelation", "SampleParent", "ZeroMore", "Association")],
                },
            ],
        });
        var descriptor = ToolCatalog.All.Single(d => d.Name == "generate_object");
        using var args = JsonDocument.Parse("""
            {
              "objectType": "security-policy",
              "name": "SamplePolicy",
              "constrainedTable": "SampleParent",
              "constrained": ["samplechild"]
            }
            """);

        var envelope = JsonDocument.Parse(D365Json.Serialize(descriptor.Invoke(_handlers, args.RootElement))).RootElement;
        Assert.True(envelope.GetProperty("ok").GetBoolean());
        var child = Assert.Single(XDocument.Parse(envelope.GetProperty("data").GetProperty("xml").GetString()!)
            .Root!.Element("ConstrainedTables")!.Elements());
        Assert.Equal("SampleChild", child.Element("Name")!.Value);
        Assert.Equal("ChildParentRelation", child.Element("TableRelation")!.Value);
    }

    [Fact]
    public void Mcp_security_policy_generation_rejects_an_unknown_context_type()
    {
        var descriptor = ToolCatalog.All.Single(d => d.Name == "generate_object");
        using var args = JsonDocument.Parse("""
            {
              "objectType": "security-policy",
              "name": "SamplePolicy",
              "constrainedTable": "SampleParent",
              "contextType": "Global"
            }
            """);

        var envelope = JsonDocument.Parse(D365Json.Serialize(descriptor.Invoke(_handlers, args.RootElement))).RootElement;
        Assert.False(envelope.GetProperty("ok").GetBoolean());
        Assert.Equal("BAD_INPUT", envelope.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public void Mcp_security_policy_generation_writes_a_context_string()
    {
        var descriptor = ToolCatalog.All.Single(d => d.Name == "generate_object");
        using var args = JsonDocument.Parse("""
            {
              "objectType": "security-policy",
              "name": "SamplePolicy",
              "constrainedTable": "SampleParent",
              "contextType": "ContextString",
              "contextValue": "SampleContext"
            }
            """);

        var envelope = JsonDocument.Parse(D365Json.Serialize(descriptor.Invoke(_handlers, args.RootElement))).RootElement;
        Assert.True(envelope.GetProperty("ok").GetBoolean());
        var xml = envelope.GetProperty("data").GetProperty("xml").GetString()!;
        Assert.Contains("<ContextString>SampleContext</ContextString>", xml);
        Assert.DoesNotContain("<RoleName>", xml);
    }
}
