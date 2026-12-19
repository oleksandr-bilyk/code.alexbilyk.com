var app = WebApplication.Create(args);
app.MapGet("/", () => Results.Ok(new
{
    database = app.Configuration["DEMO_DATABASE"] ?? "demo",
    otlpEndpoint = app.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]
}));
app.Run();
