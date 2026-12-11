var builder = WebApplication.CreateBuilder(args);

var options = builder.Configuration.GetSection(ServiceOptions.SectionName).Get<ServiceOptions>()
              ?? new ServiceOptions();
builder.Services.AddSingleton(options);
builder.Services.AddSingleton<LatencyLog>();
builder.Services.AddSingleton<WorkEndpoint>();

var app = builder.Build();

app.UseMiddleware<LatencyMiddleware>();

app.MapGet("/work", static (WorkEndpoint work) => work.Handle());

app.MapPost(
    "/admin/dump",
    (LatencyLog log, CancellationToken cancellationToken) =>
        log.WriteCsvAsync(options.DumpDirectory, cancellationToken));

app.Run();
