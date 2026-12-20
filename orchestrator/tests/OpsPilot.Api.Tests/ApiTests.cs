using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpsPilot.Api.Agents;

namespace OpsPilot.Api.Tests;

public sealed class ApiTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"opspilot-test-{Guid.NewGuid():N}.db");
    private WebApplicationFactory<Program>? _factory;

    private HttpClient Client(FakeAgentsClient agents)
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:Db", $"Data Source={_dbPath};Pooling=false");
            b.ConfigureServices(s =>
            {
                s.RemoveAll<IAgentsClient>();
                s.AddSingleton<IAgentsClient>(agents);
            });
        });
        return _factory.CreateClient();
    }

    public void Dispose()
    {
        _factory?.Dispose();
        File.Delete(_dbPath);
    }

    private static readonly object Incident = new
    {
        title = "Orders queue keeps growing",
        description = "250k ready messages, ack rate near zero",
        service = "order-processor",
        severity = "high",
    };

    private static async Task<Guid> Create(HttpClient http)
    {
        var create = await http.PostAsJsonAsync("/api/incidents", Incident);
        Assert.Equal(HttpStatusCode.Accepted, create.StatusCode);
        var id = (await create.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        Assert.Equal($"/api/incidents/{id}", create.Headers.Location!.ToString());
        return id;
    }

    private static async Task<JsonElement> WaitFor(HttpClient http, Guid id, params string[] statuses)
    {
        JsonElement run = default;
        for (var i = 0; i < 100; i++)
        {
            run = await http.GetFromJsonAsync<JsonElement>($"/api/incidents/{id}");
            if (statuses.Contains(run.GetProperty("status").GetString())) return run;
            await Task.Delay(50);
        }
        Assert.Fail($"Run stayed in {run.GetProperty("status")}");
        return run;
    }

    [Fact]
    public async Task Create_incident_then_poll_until_completed()
    {
        var http = Client(new FakeAgentsClient(false, true));
        var id = await Create(http);

        var run = await WaitFor(http, id, "completed", "failed", "needs_human_review");

        Assert.Equal("completed", run.GetProperty("status").GetString());
        Assert.Equal(1, run.GetProperty("revisions").GetInt32());
        Assert.Equal(7, run.GetProperty("steps").GetArrayLength());
        Assert.True(run.GetProperty("final_review").GetProperty("approved").GetBoolean());
        Assert.Equal("deploy", run.GetProperty("investigation").GetProperty("confirmed_topic").GetString());

        var report = await http.GetStringAsync($"/api/incidents/{id}/report");
        Assert.Contains("## Action plan", report);
        Assert.Contains("## Evidence from live data (1 tool calls)", report);
        Assert.Contains("kubectl scale deploy/c --replicas=4", report);
        Assert.Contains("| 7 | reviewer | 1 |", report);

        var list = await http.GetFromJsonAsync<JsonElement>("/api/incidents");
        Assert.Contains(list.EnumerateArray(), r => r.GetProperty("id").GetGuid() == id);
    }

    [Fact]
    public async Task High_risk_action_is_approved_by_a_human_before_the_run_completes()
    {
        var http = Client(new FakeAgentsClient(true) { IncludeHighRiskAction = true });
        var id = await Create(http);

        var run = await WaitFor(http, id, "awaiting_approval");
        var approval = run.GetProperty("approvals")[0];
        Assert.Equal(2, approval.GetProperty("action_order").GetInt32());
        Assert.Equal("pending", approval.GetProperty("decision").GetString());

        var wrong = await http.PostAsJsonAsync($"/api/incidents/{id}/approvals",
            new { decisions = new[] { new { action_order = 1, decision = "approve" } } });
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode); // action 1 is not high risk

        var ok = await http.PostAsJsonAsync($"/api/incidents/{id}/approvals", new
        {
            decided_by = "roman",
            decisions = new[] { new { action_order = 2, decision = "reject", comment = "Messages are not safe to lose" } },
        });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);

        run = await http.GetFromJsonAsync<JsonElement>($"/api/incidents/{id}");
        Assert.Equal("completed", run.GetProperty("status").GetString());
        Assert.Equal("rejected", run.GetProperty("approvals")[0].GetProperty("decision").GetString());
        var report = await http.GetStringAsync($"/api/incidents/{id}/report");
        Assert.Contains("rejected by roman: Messages are not safe to lose", report);

        var again = await http.PostAsJsonAsync($"/api/incidents/{id}/approvals",
            new { decisions = new[] { new { action_order = 2, decision = "approve" } } });
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }

    [Fact]
    public async Task Events_stream_sends_a_snapshot_and_ends_when_the_run_is_done()
    {
        var http = Client(new FakeAgentsClient(true));
        var id = await Create(http);
        await WaitFor(http, id, "completed");

        using var resp = await http.GetAsync($"/api/incidents/{id}/events", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal("text/event-stream", resp.Content.Headers.ContentType!.MediaType);
        var body = await resp.Content.ReadAsStringAsync(); // finishes because the run is terminal
        Assert.StartsWith("event: snapshot", body);
        Assert.Contains("\"status\":\"completed\"", body);
    }

    [Fact]
    public async Task Invalid_incident_returns_validation_problem()
    {
        var resp = await Client(new FakeAgentsClient()).PostAsJsonAsync("/api/incidents", new { title = "x", description = "", severity = "urgent" });

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        var errors = (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors");
        Assert.True(errors.TryGetProperty("title", out _));
        Assert.True(errors.TryGetProperty("severity", out _));
    }

    [Fact]
    public async Task Unknown_incident_returns_404()
    {
        var resp = await Client(new FakeAgentsClient()).GetAsync($"/api/incidents/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }
}
