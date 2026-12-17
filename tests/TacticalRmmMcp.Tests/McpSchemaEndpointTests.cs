using System.Text.Json;
using TacticalRmmMcp.Modules.Authentication.Endpoints;
using Xunit;

namespace TacticalRmmMcp.Tests;

public class McpSchemaEndpointTests {
    [Fact]
    public void Schema_includes_tools_and_standard_top_level_fields() {
        var schema = McpSchemaEndpoint.BuildSchemaDocument();

        Assert.Equal(JsonValueKind.Object, schema.ValueKind);
        Assert.True(schema.TryGetProperty("name", out _));
        Assert.True(schema.TryGetProperty("description", out _));
        Assert.True(schema.TryGetProperty("tools", out var tools));
        Assert.True(schema.TryGetProperty("resources", out var resources));
        Assert.True(schema.TryGetProperty("prompts", out var prompts));

        Assert.Equal(JsonValueKind.Array, tools.ValueKind);
        Assert.NotEmpty(tools.EnumerateArray());
        Assert.Equal(JsonValueKind.Array, resources.ValueKind);
        Assert.Equal(JsonValueKind.Array, prompts.ValueKind);
    }

    [Fact]
    public void Schema_contains_trmm_list_agents_tool_with_input_schema() {
        var schema = McpSchemaEndpoint.BuildSchemaDocument();
        var tool = schema.GetProperty("tools")
            .EnumerateArray()
            .FirstOrDefault(t =>
                t.TryGetProperty("name", out var name) &&
                string.Equals(name.GetString(), "trmm_list_agents", StringComparison.Ordinal));

        Assert.True(tool.ValueKind == JsonValueKind.Object, "Expected trmm_list_agents in schema.");
        Assert.True(tool.TryGetProperty("inputSchema", out var inputSchema));
        Assert.True(inputSchema.TryGetProperty("properties", out var properties));
        Assert.True(properties.TryGetProperty("limit", out _));
        Assert.True(properties.TryGetProperty("status", out _));
        Assert.True(properties.TryGetProperty("client_id", out _));
        Assert.True(properties.TryGetProperty("site_id", out _));
        Assert.True(properties.TryGetProperty("search", out _));
    }
}
