using System.Text.Json;
using D365FO.Core.Index;
using D365FO.Mcp;
using Xunit;

namespace D365FO.Core.Tests;

public sealed class SecurityPolicyContextTests
{
    [Fact]
    public void Mcp_security_policy_surface_accepts_optional_context_values()
    {
        var descriptor = ToolCatalog.All.Single(d => d.Name == "generate_object");
        var properties = descriptor.InputSchema["properties"]!.AsObject();
        Assert.True(properties.ContainsKey("contextType"));
        Assert.True(properties.ContainsKey("contextValue"));

        var dbPath = Path.Combine(Path.GetTempPath(), $"mcp-policy-{Guid.NewGuid():N}.sqlite");
        var repository = new MetadataRepository(dbPath);
        repository.EnsureSchema();
        using var args = JsonDocument.Parse(
            """{"objectType":"security-policy","name":"SamplePolicy","constrainedTable":"SampleMessage","policyQuery":"SampleMessageQuery","contextType":"RoleName","contextValue":"SampleSupportRole"}""");
        Assert.Contains("contextType", descriptor.Description);
        Assert.Equal("RoleName", args.RootElement.GetProperty("contextType").GetString());
        try
        {
            var result = Assert.IsType<D365FO.Core.ToolResult<object>>(descriptor.Invoke(
                new ToolHandlers(repository), args.RootElement));
            Assert.True(result.Ok, result.Error?.Message);
            using var data = JsonDocument.Parse(JsonSerializer.Serialize(result.Data));
            Assert.Contains("<RoleName>SampleSupportRole</RoleName>", data.RootElement.GetProperty("xml").GetString());
        }
        finally
        {
            SqlitePool.ReleaseFor(dbPath);
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                var file = dbPath + suffix;
                if (File.Exists(file)) File.Delete(file);
            }
        }
    }
}
