using IotDemo.CdcConsumer;
using IotDemo.Shared;
using IotDemo.Shared.Logging;

var builder = Host.CreateApplicationBuilder(args);

builder.Logging.AddIotDemoLogging();

builder.Services.AddSingleton(KafkaSettings.FromEnvironment());
builder.Services.AddHostedService<CdcWorker>();

builder.Build().Run();
