using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using ScreenLink.Service;
using ScreenLink.Windows.Core.Configuration;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "ScreenLink";
});

// 配置：%ProgramData%\ScreenLink\screenlink.json
string configDir = OptionsStore.ConfigDirectory;
builder.Configuration.AddJsonFile(
    Path.Combine(configDir, ServiceOptions.FileName),
    optional: true,
    reloadOnChange: true);

builder.Services.AddSingleton<ServiceOptions>(_ => OptionsStore.Load());
builder.Services.AddHostedService<ScreenLinkWorker>();

var host = builder.Build();
await host.RunAsync();
