using Microsoft.AspNetCore.DataProtection;
using TyresoApartments;
using TyresoApartments.Components;

var builder = WebApplication.CreateBuilder(args);
if (builder.Environment.IsDevelopment() &&
    builder.Configuration["DataProtection:DevelopmentKeyDirectory"] is { Length: > 0 } keyDirectory)
{
    builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(keyDirectory));
}
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddSingleton<ListingStore>();
builder.Services.AddHostedService<SyncWorker>();

var app = builder.Build();
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}
app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseAntiforgery();
app.MapStaticAssets();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
app.Run();
