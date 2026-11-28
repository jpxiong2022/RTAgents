using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using RTAgents.Client;
using RTAgents.Web;
using RTAgents.Web.Services;

// RTAgents web dashboard (Blazor WebAssembly). Served by RTAgents.Server from the same origin, so the browser's Windows
// sign-in applies to every API call. Shares RTAgents.Client (API client + view-models) with the Avalonia desktop app.
var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

var baseAddress = new Uri(builder.HostEnvironment.BaseAddress);
builder.Services.AddSingleton<DevIdentity>();
builder.Services.AddSingleton(sp => new HttpClient(new DevIdentityHandler(sp.GetRequiredService<DevIdentity>()) { InnerHandler = new HttpClientHandler() })
{
    BaseAddress = baseAddress,
});
builder.Services.AddSingleton<RTAgentsApi>();
builder.Services.AddSingleton<SessionViewModel>();
builder.Services.AddSingleton<JobListViewModel>(sp => new JobListViewModel(sp.GetRequiredService<RTAgentsApi>()));
builder.Services.AddSingleton<JobDetailViewModel>(sp => new JobDetailViewModel(sp.GetRequiredService<RTAgentsApi>(), sp.GetRequiredService<SessionViewModel>()));
builder.Services.AddSingleton(sp => new PlanChatViewModel(sp.GetRequiredService<RTAgentsApi>(), sp.GetRequiredService<SessionViewModel>(),
    sp.GetRequiredService<JobDetailViewModel>()));
builder.Services.AddSingleton(sp => new LiveUpdates(new Uri(baseAddress, "hubs/jobs"), sp.GetRequiredService<SessionViewModel>(),
    sp.GetRequiredService<JobListViewModel>(), sp.GetRequiredService<JobDetailViewModel>(), sp.GetRequiredService<PlanChatViewModel>()));

await builder.Build().RunAsync();
