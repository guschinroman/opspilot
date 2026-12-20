using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using OpsPilot.InfraMcp.Simulation;
using OpsPilot.InfraMcp.Tools;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(InfraWorld.Default());
builder.Services
    .AddMcpServer(o => o.ServerInfo = new() { Name = "opspilot-infra", Version = "1.0.0" })
    .WithHttpTransport(o => o.Stateless = true) // no session affinity needed, scales like any HTTP API
    .WithTools<InfraTools>(new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    });

var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapMcp("/mcp");

app.Run();

public partial class Program;
