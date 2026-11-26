using CFactory.Dashboard;
using CFactory.Dashboard.Components;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();
builder.Services.AddFactoryHub();

var app = builder.Build();

app.UseFactoryHubGuard();
app.UseBlazorOriginGuard();

// Configure the HTTP request pipeline. The container serves plain HTTP on 8080: no HTTPS redirection or HSTS.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);

app.UseAntiforgery();

app.MapGet("/healthz", () => "ok");
app.MapFactoryHub();

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
