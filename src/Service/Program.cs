var builder = WebApplication.CreateBuilder(args);

var options = builder.Configuration.GetSection(ServiceOptions.SectionName).Get<ServiceOptions>()
              ?? new ServiceOptions();
if (options.StallMode is not ("none" or "lock"))
{
    throw new InvalidOperationException($"Service:StallMode must be none or lock, got '{options.StallMode}'.");
}

builder.Services.AddSingleton(options);
builder.Services.AddSingleton<LatencyLog>();
builder.Services.AddSingleton<WorkEndpoint>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<InProcessStall>();

var app = builder.Build();

app.UseMiddleware<LatencyMiddleware>();

if (options.StallMode == "lock")
{
    app.MapGet(
        "/work",
        static async (WorkEndpoint work, InProcessStall stall) =>
        {
            await stall.WaitAsync();
            return work.Handle();
        });

    app.MapPost(
        "/admin/stalls",
        ([AsParameters] StallSchedule schedule, InProcessStall stall) =>
            stall.TryStart(schedule, app.Lifetime.ApplicationStopping) ? Results.Accepted() : Results.Conflict());
}
else
{
    app.MapGet("/work", static (WorkEndpoint work) => work.Handle());
}

app.MapPost(
    "/admin/dump",
    async (LatencyLog log, InProcessStall stall, CancellationToken cancellationToken) =>
    {
        await stall.WriteCsvAsync(options.DumpDirectory, cancellationToken);
        return await log.WriteCsvAsync(options.DumpDirectory, cancellationToken);
    });

app.Run();