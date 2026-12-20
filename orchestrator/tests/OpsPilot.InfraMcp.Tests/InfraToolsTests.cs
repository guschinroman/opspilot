using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using OpsPilot.InfraMcp.Simulation;
using OpsPilot.InfraMcp.Tools;

namespace OpsPilot.InfraMcp.Tests;

public class InfraToolsTests
{
    private readonly InfraTools _tools = new(InfraWorld.Default());
    private static JsonElement J(object o) => JsonSerializer.SerializeToElement(o);

    [Fact]
    public void Deploy_history_shows_the_breaking_release()
    {
        var r = J(_tools.GetRecentDeploys("order-processor"));
        Assert.Equal(55, r.GetProperty("last_deploy_minutes_ago").GetInt32());
        Assert.Equal("2.14.0", r.GetProperty("deploys")[0].GetProperty("version").GetString());
    }

    [Fact]
    public void Queue_stats_show_a_growing_backlog_with_zero_acks()
    {
        var q = J(_tools.GetQueueStats("order-processor"))[0];
        Assert.Equal(250_000, q.GetProperty("ready_messages").GetInt32());
        Assert.Equal(0, q.GetProperty("ack_rate").GetDouble());
    }

    [Fact]
    public void Metrics_series_ramp_after_the_change_point()
    {
        var m = J(_tools.GetMetrics("checkout-api", "db_active_connections")).GetProperty("metrics")[0];
        Assert.Equal(35, m.GetProperty("hour_ago").GetDouble());
        Assert.Equal(100, m.GetProperty("current").GetDouble());
        Assert.Equal(13, m.GetProperty("series").GetArrayLength());
    }

    [Fact]
    public void Unknown_service_lists_the_known_ones()
    {
        var r = J(_tools.GetMetrics("nope"));
        Assert.Contains("Unknown service", r.GetProperty("error").GetString());
        Assert.True(r.GetProperty("known_services").GetArrayLength() >= 8);
    }
}

/// <summary>Talks to the server through the real MCP protocol (Streamable HTTP), as the agents do.</summary>
public class McpProtocolTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private async Task<McpClient> Connect()
    {
        var http = factory.CreateClient();
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "/mcp") }, http, ownsHttpClient: true);
        return await McpClient.CreateAsync(transport);
    }

    [Fact]
    public async Task Lists_read_only_tools()
    {
        await using var client = await Connect();
        var tools = await client.ListToolsAsync();

        Assert.Equal(
            ["get_db_connections", "get_metrics", "get_queue_stats", "get_recent_deploys", "list_services", "search_logs"],
            tools.Select(t => t.Name).Order());
        Assert.All(tools, t => Assert.True(t.ProtocolTool.Annotations?.ReadOnlyHint));
    }

    [Fact]
    public async Task Calls_a_tool_and_gets_snake_case_json()
    {
        await using var client = await Connect();
        var result = await client.CallToolAsync("get_db_connections", new Dictionary<string, object?> { ["service"] = "checkout-api" });

        var text = Assert.IsType<TextContentBlock>(result.Content.Single()).Text;
        var json = JsonDocument.Parse(text).RootElement;
        Assert.Equal(63, json.GetProperty("idle_in_transaction").GetInt32());
        Assert.Equal(100.0, json.GetProperty("used_pct").GetDouble());
    }
}
