using IotDemo.DeviceSimulator;
using IotDemo.Shared.Logging;

var builder = Host.CreateApplicationBuilder(args);

builder.Logging.AddIotDemoLogging();

builder.Services.AddSingleton(SimulatorOptions.FromEnvironment());
builder.Services.AddHostedService<SimulatorWorker>();

builder.Build().Run();
