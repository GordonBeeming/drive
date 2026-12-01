using Drive.Contracts;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

// Every route, including chunk uploads, stays under the request cap; the API rejects anything larger
// before reading it so one oversized upload cannot tie up a connection.
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = DriveLimits.RequestMaxBytes);

var app = builder.Build();

app.MapDefaultEndpoints();

// Handlers are added to this group, which is where the JWT requirement is attached.
app.MapGroup(Routes.Prefix);

app.Run();

/// <summary>Entry point marker so integration tests can host the API in memory.</summary>
public partial class Program;
