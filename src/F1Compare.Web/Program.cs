using F1Compare.Infrastructure;
using F1Compare.Web;
using F1Compare.Web.Components;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorComponents();
builder.Services.AddValidation();
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();
builder.Services.AddResponseCompression(o => o.EnableForHttps = true);
builder.Services.AddF1Data(
    Path.Combine(builder.Environment.ContentRootPath, builder.Configuration["DatabasePath"] ?? "App_Data/f1compare.db"),
    Path.Combine(builder.Environment.WebRootPath, "circuits"));

var app = builder.Build();
await app.Services.CreateF1DatabaseAsync();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler();
    app.UseHsts();
    app.UseHttpsRedirection();
}
app.UseResponseCompression();
app.UseStatusCodePagesWithReExecute("/not-found");
app.UseAntiforgery();

app.MapStaticAssets();
app.MapOpenApi();
app.MapF1Api();
app.MapRazorComponents<App>();

app.Run();
