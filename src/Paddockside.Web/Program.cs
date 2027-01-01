using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Paddockside.Web;
using Paddockside.Web.Services;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

builder.Services.AddScoped(_ => new HttpClient { BaseAddress = new Uri(builder.HostEnvironment.BaseAddress) });
builder.Services.AddScoped<PaddocksideApi>();
builder.Services.AddScoped<SessionState>();
builder.Services.AddScoped<StaffRail>();
builder.Services.AddScoped<CreateRequests>();
builder.Services.AddScoped<MailoutSelection>();
builder.Services.AddScoped<OwnerSessionState>();
builder.Services.AddScoped<UpdateOutbox>();
builder.Services.AddScoped<UpdateDialogs>();
builder.Services.AddScoped<BuildCheck>();
builder.Services.AddScoped<TermsState>();

await builder.Build().RunAsync();
