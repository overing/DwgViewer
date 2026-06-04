using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using DwgViewer.Endpoints;
using DwgViewer.Jobs;
using DwgViewer.Mapping;

var builder = WebApplication.CreateBuilder(args);

builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = 50 * 1024 * 1024;
});

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
});

builder.Services.AddOpenApi();

builder.Services.AddSingleton(_ => Channel.CreateUnbounded<DwgJob>(new UnboundedChannelOptions
{
    SingleReader = true,
    SingleWriter = false,
}));
builder.Services.AddSingleton(sp => sp.GetRequiredService<Channel<DwgJob>>().Reader);
builder.Services.AddSingleton(sp => sp.GetRequiredService<Channel<DwgJob>>().Writer);

builder.Services.AddSingleton<IJobStore, InMemoryJobStore>();
builder.Services.AddSingleton<IJobEventBus, InMemoryJobEventBus>();
builder.Services.AddSingleton<IJobCache, InMemoryJobCache>();
builder.Services.AddScoped<IDwgMapper, AcadSharpDwgMapper>();
builder.Services.AddHostedService<DwgParseWorker>();
builder.Services.AddHostedService<JobTtlSweeper>();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.UseSwaggerUI(c => c.SwaggerEndpoint("/openapi/v1.json", "DwgViewer v1"));
}

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapApiEndpoints();

app.Run();
