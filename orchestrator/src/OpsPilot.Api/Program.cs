using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using OpsPilot.Api;
using OpsPilot.Api.Agents;
using OpsPilot.Api.Data;
using OpsPilot.Api.Endpoints;
using OpsPilot.Api.Events;
using OpsPilot.Api.Messaging;
using OpsPilot.Api.Messaging.RabbitMq;
using OpsPilot.Api.Workflow;

var builder = WebApplication.CreateBuilder(args);

builder.Services.ConfigureHttpJsonOptions(o => Json.Configure(o.SerializerOptions));
builder.Services.AddProblemDetails();

builder.Services.AddDbContext<OpsPilotDbContext>(o =>
    o.UseSqlite(builder.Configuration.GetConnectionString("Db") ?? "Data Source=opspilot.db",
        sqlite => sqlite.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery)));

builder.Services.Configure<AgentsOptions>(builder.Configuration.GetSection(AgentsOptions.Section));
builder.Services.Configure<WorkflowOptions>(builder.Configuration.GetSection(WorkflowOptions.Section));

builder.Services.Configure<MessagingOptions>(builder.Configuration.GetSection(MessagingOptions.Section));
var messaging = builder.Configuration.GetSection(MessagingOptions.Section).Get<MessagingOptions>() ?? new();
var agentsOptions = builder.Configuration.GetSection(AgentsOptions.Section).Get<AgentsOptions>() ?? new();
if (messaging.UseRabbitMq || agentsOptions.UseRabbitMq)
    builder.Services.AddSingleton<RabbitMqConnection>();

// Agent calls go to an LLM, so they are slow and sometimes flaky: generous timeouts, retries with
// backoff and a circuit breaker, all from Microsoft.Extensions.Http.Resilience (Polly v8).
builder.Services.AddHttpClient<AgentsClient>((sp, http) =>
    {
        http.BaseAddress = new Uri(sp.GetRequiredService<IOptions<AgentsOptions>>().Value.BaseUrl);
        http.Timeout = Timeout.InfiniteTimeSpan; // the resilience pipeline owns timeouts
    })
    .AddStandardResilienceHandler(o =>
    {
        o.AttemptTimeout.Timeout = TimeSpan.FromSeconds(90);
        o.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(180);
        o.TotalRequestTimeout.Timeout = TimeSpan.FromMinutes(4);
        o.Retry.MaxRetryAttempts = 2;
    });
if (agentsOptions.UseRabbitMq)
    builder.Services.AddSingleton<IAgentsClient, RabbitMqAgentsClient>();
else
    builder.Services.AddTransient<IAgentsClient>(sp => sp.GetRequiredService<AgentsClient>());
builder.Services.AddHttpClient(AgentsHealthCheck.ClientName, (sp, http) =>
{
    http.BaseAddress = new Uri(sp.GetRequiredService<IOptions<AgentsOptions>>().Value.BaseUrl);
    http.Timeout = TimeSpan.FromSeconds(3);
});

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<WorkerIdentity>();
builder.Services.AddSingleton<IRunEventBus, InMemoryRunEventBus>();
builder.Services.AddSingleton<OutboxSignal>();
if (messaging.UseRabbitMq)
{
    builder.Services.AddSingleton<IMessagePublisher, RabbitMqPublisher>();
    builder.Services.AddSingleton<IRunQueueConsumer, RabbitMqRunConsumer>();
}
else
{
    builder.Services.AddSingleton<InMemoryBroker>();
    builder.Services.AddSingleton<IMessagePublisher>(sp => sp.GetRequiredService<InMemoryBroker>());
    builder.Services.AddSingleton<IRunQueueConsumer>(sp => sp.GetRequiredService<InMemoryBroker>());
}
builder.Services.AddScoped<IncidentWorkflow>();
builder.Services.AddHostedService<OutboxPublisher>();
builder.Services.AddHostedService<WorkflowWorker>();
var health = builder.Services.AddHealthChecks().AddDbContextCheck<OpsPilotDbContext>("db");
if (messaging.UseRabbitMq || agentsOptions.UseRabbitMq) health.AddCheck<RabbitMqHealthCheck>("rabbitmq");
if (!agentsOptions.UseRabbitMq) health.AddCheck<AgentsHealthCheck>("agents");

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    // Demo setup: create the schema on start. A real service would use EF migrations.
    scope.ServiceProvider.GetRequiredService<OpsPilotDbContext>().Database.EnsureCreated();
}

app.UseExceptionHandler();
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapHealthChecks("/health");
app.MapIncidentEndpoints();

app.Run();

public partial class Program; // for WebApplicationFactory in tests
