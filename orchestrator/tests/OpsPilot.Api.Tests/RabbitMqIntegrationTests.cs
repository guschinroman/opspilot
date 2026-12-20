using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpsPilot.Api.Agents;

namespace OpsPilot.Api.Tests;

/// <summary>
/// Runs the outbox -> RabbitMQ -> worker path against a real broker. Set RABBITMQ_URI to enable
/// (CI starts RabbitMQ as a service container); without it the test returns immediately.
/// </summary>
public sealed class RabbitMqIntegrationTests : IDisposable
{
    private static readonly string? Uri = Environment.GetEnvironmentVariable("RABBITMQ_URI");
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"opspilot-rmq-{Guid.NewGuid():N}.db");
    private WebApplicationFactory<Program>? _factory;

    public void Dispose()
    {
        _factory?.Dispose();
        File.Delete(_dbPath);
    }

    [Fact]
    public async Task Run_requested_through_the_outbox_is_consumed_from_rabbitmq()
    {
        if (string.IsNullOrEmpty(Uri)) return; // no broker in this environment

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:Db", $"Data Source={_dbPath};Pooling=false");
            b.UseSetting("Messaging:Transport", "rabbitmq");
            b.UseSetting("Messaging:RabbitMqUri", Uri);
            b.ConfigureServices(s =>
            {
                s.RemoveAll<IAgentsClient>();
                s.AddSingleton<IAgentsClient>(new FakeAgentsClient(true));
            });
        });
        var http = _factory.CreateClient();

        var create = await http.PostAsJsonAsync("/api/incidents", new { title = "Via RabbitMQ", description = "outbox test" });
        var id = (await create.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var status = "";
        for (var i = 0; i < 100 && status != "completed"; i++)
        {
            await Task.Delay(100);
            status = (await http.GetFromJsonAsync<JsonElement>($"/api/incidents/{id}")).GetProperty("status").GetString()!;
        }
        Assert.Equal("completed", status);
    }
}
