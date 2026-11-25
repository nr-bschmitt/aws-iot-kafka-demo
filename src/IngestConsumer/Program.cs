using IotDemo.IngestConsumer;
using IotDemo.Shared;
using IotDemo.Shared.Logging;
using Npgsql;

var builder = Host.CreateApplicationBuilder(args);

builder.Logging.AddIotDemoLogging();

var connectionString =
    $"Host={Env.Get("PG_HOST", "postgres")};Port={Env.Get("PG_PORT", "5432")};" +
    $"Database={Env.Required("PG_DATABASE")};Username={Env.Required("PG_USER")};Password={Env.Required("PG_PASSWORD")};" +
    "Pooling=true;Maximum Pool Size=10;Application Name=iot-ingest-consumer";

builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton(KafkaSettings.FromEnvironment());
builder.Services.AddHostedService<IngestWorker>();

builder.Build().Run();
