var builder = WebApplication.CreateBuilder(args);

var app = builder.Build();

app.MapGet("/healthz", () => Results.Text("ok"));

app.Run();

// Exposed for WebApplicationFactory<Program> in the test project.
public partial class Program { }
