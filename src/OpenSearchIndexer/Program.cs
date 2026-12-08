using IotDemo.OpenSearchIndexer;
using IotDemo.Shared;
using IotDemo.Shared.Logging;

var builder = Host.CreateApplicationBuilder(args);

builder.Logging.AddIotDemoLogging();

builder.Services.AddSingleton(KafkaSettings.FromEnvironment());
builder.Services.AddSingleton(new OpenSearchClient(
    new HttpClient { BaseAddress = new Uri(Env.Get("OPENSEARCH_URL", "http://opensearch:9200")), Timeout = TimeSpan.FromSeconds(10) },
    Env.Get("OPENSEARCH_INDEX", "iot-telemetry")));
builder.Services.AddHostedService<IndexWorker>();

builder.Build().Run();
