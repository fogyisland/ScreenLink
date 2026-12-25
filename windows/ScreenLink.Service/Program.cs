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

// ⚠️⚠️ **不要**把 `screenlink.json` 挂成宿主的 JSON 配置：
//
//    设置锁启用后，配置文件是**加密**的（AES-256-GCM，文件头 "SCFG1\0"），
//    而 `Microsoft.Extensions.Configuration` 的 JSON provider 只会当普通 JSON 解析
//    → 宿主构建时直接抛
//    `InvalidDataException: Failed to load configuration from file ...`
//    → **服务进程起不来**。
//
//    症状特别有迷惑性：不是"服务没装上"，而是
//    * MSI：ServiceInstall 成功、但 **StartServices 等 60 秒超时**
//      → **Error 1920**（"无法安装服务"）→ 整个安装回滚 → 装完等于没装；
//    * 平时：服务崩溃循环，事件日志里是 .NET Runtime 1026
//      （`'S' is an invalid start of a value` —— 那个 S 就是 "SCFG1\0" 的 S）。
//
//    （2026-12-25 实测踩过：上锁之后 MSI 一装就炸，根因就是这一行。）
//
//    配置的读取**统一走 OptionsStore**（它认识加密格式、也管"没密钥"的情况）。
//    服务里没有任何人读 IConfiguration，所以这里不挂就是对的。
builder.Services.AddSingleton<ServiceOptions>(_ => OptionsStore.Load());
builder.Services.AddHostedService<ScreenLinkWorker>();

var host = builder.Build();
await host.RunAsync();
