using F1Game.Api;
using F1Game.Api.Rooms;
using F1Game.Infrastructure;
using Microsoft.AspNetCore.HttpOverrides;

var builder = WebApplication.CreateBuilder(args);

// Origins of F1Game.Web allowed to call this API and open sockets, e.g. Cors__Origins__0=https://f1.example.com
var origins = builder.Configuration.GetSection("Cors:Origins").Get<string[]>() ?? ["http://localhost:5070"];

builder.Services.AddValidation();
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();
builder.Services.AddResponseCompression(o => o.EnableForHttps = true);
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.WithOrigins(origins).AllowAnyHeader().WithMethods("GET", "POST")));
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    // Behind nginx or another reverse proxy on Linux.
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Clear();
});
builder.Services.AddF1Game(
    Path.GetFullPath(builder.Configuration["DatabasePath"] ?? Path.Combine(builder.Environment.ContentRootPath, "App_Data", "f1game.db")),
    Path.GetFullPath(builder.Configuration["CircuitsFolder"] ?? Path.Combine(AppContext.BaseDirectory, "circuits")));
builder.Services.AddSingleton<RoomManager>();
builder.Services.AddHostedService<GameLoop>();

var app = builder.Build();
await app.Services.CreateGameDatabaseAsync();

app.UseForwardedHeaders();
if (!app.Environment.IsDevelopment()) app.UseExceptionHandler();
app.UseResponseCompression();
app.UseCors();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) });

app.MapOpenApi();
app.MapGameApi();
app.MapRoomSocket(origins);

app.Run();
