using ACadSharp;
using ACadSharp.IO;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.UseSwaggerUI(c => c.SwaggerEndpoint("/openapi/v1.json", "DwgViewer v1"));
}

app.MapGet("/test-2018-format", (IWebHostEnvironment env) =>
{
    var input = Path.Combine(
        env.ContentRootPath,
        "dwg_samples",
        "autodesk-support-technical-article",
        "blocks_and_tables_-_metric.dwg");

    var output = Path.Combine(
        env.ContentRootPath,
        "dwg_samples",
        "autodesk-support-technical-article-regen",
        "blocks_and_tables_2018.dwg");

    Directory.CreateDirectory(Path.GetDirectoryName(output)!);

    var notifications = new List<NotifyEntry>();

    try
    {
        var source = DwgReader.Read(input, notification: (s, e) =>
            notifications.Add(new NotifyEntry("Read", e.NotificationType.ToString(), e.Message)));

        var sourceCounts = new
        {
            entities = source.Entities.Count,
            layers = source.Layers.Count,
            blocks = source.BlockRecords.Count
        };
        var sourceVersion = source.Header.Version.ToString();

        source.Header.Version = ACadVersion.AC1032;

        DwgWriter.Write(output, source, notification: (s, e) =>
            notifications.Add(new NotifyEntry("Write", e.NotificationType.ToString(), e.Message)));

        var roundTrip = DwgReader.Read(output, notification: (s, e) =>
            notifications.Add(new NotifyEntry("Verify", e.NotificationType.ToString(), e.Message)));

        var roundTripCounts = new
        {
            entities = roundTrip.Entities.Count,
            layers = roundTrip.Layers.Count,
            blocks = roundTrip.BlockRecords.Count
        };

        var errors = notifications
            .Where(n => n.Type.Contains("Error", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var warnings = notifications
            .Where(n => n.Type.Contains("Warning", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var notImplemented = notifications
            .Where(n => n.Type.Contains("NotImplemented", StringComparison.OrdinalIgnoreCase)
                     || n.Message.Contains("not implemented", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var countsMatch = sourceCounts.entities == roundTripCounts.entities
                       && sourceCounts.layers == roundTripCounts.layers
                       && sourceCounts.blocks == roundTripCounts.blocks;

        return Results.Ok(new
        {
            input,
            output,
            outputBytes = new FileInfo(output).Length,
            sourceVersion,
            roundTripVersion = roundTrip.Header.Version.ToString(),
            sourceCounts,
            roundTripCounts,
            countsMatch,
            notificationCount = notifications.Count,
            errorCount = errors.Count,
            warningCount = warnings.Count,
            notImplementedCount = notImplemented.Count,
            errors,
            notImplementedSample = notImplemented.Take(20).ToList(),
            warningsSample = warnings.Take(20).ToList(),
            notificationTypeBreakdown = notifications
                .GroupBy(n => $"{n.Phase}/{n.Type}")
                .ToDictionary(g => g.Key, g => g.Count())
        });
    }
    catch (Exception ex)
    {
        return Results.Problem(
            title: $"{ex.GetType().Name}: {ex.Message}",
            detail: ex.ToString(),
            extensions: new Dictionary<string, object?>
            {
                ["notificationCount"] = notifications.Count,
                ["notifications"] = notifications.Take(50).ToList()
            });
    }
})
.WithName("Test2018Format");

app.Run();

record NotifyEntry(string Phase, string Type, string Message);
