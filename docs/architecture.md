# Architecture

```mermaid
flowchart TD
  subgraph EKS["EKS cluster (namespace iot-demo)"]
    SIM["device-simulator<br/>.NET 10 + NR agent<br/><i>root transaction</i>"]
    ING["ingest-consumer<br/>.NET 10 + NR agent"]
    PG[("Postgres 17<br/>public.telemetry<br/>wal_level=logical")]
    DBZ["Kafka Connect (Strimzi)<br/>Debezium Postgres connector<br/>+ OTel Java agent"]
    CDC["cdc-consumer<br/>.NET 10 + NR agent"]
    OSI["opensearch-indexer<br/>.NET 10 + NR agent"]
    OS[("OpenSearch 2.19<br/>index iot-telemetry")]
    OSD["OpenSearch Dashboards<br/>make opensearch-ui"]
    NRI["nri-bundle<br/>infra · k8s · logs"]
    KMON["kafka-monitoring<br/>NRDOT collector<br/>kafka_metrics receiver"]
    PMON["postgres-monitoring<br/>NRDOT collector<br/>nrpostgresql receiver"]
  end

  IOT["AWS IoT Core<br/>topic rule → Kafka action<br/>(VPC destination)"]
  subgraph MSK["Amazon MSK (SASL/SCRAM)"]
    MSK1[["topic<br/>iot.telemetry.raw"]]
    MSK2[["topic<br/>iot.public.telemetry"]]
  end
  CW["CloudWatch Metric Stream<br/>include: AWS/Kafka, AWS/IoT<br/>OpenTelemetry 0.7"]
  FH["Kinesis Data Firehose<br/>HTTP endpoint<br/>(failed batches → S3)"]
  NR["New Relic (US)<br/>APM · Distributed Tracing · Logs<br/>Metrics · Database · AWS entities"]

  SIM -- "MQTT 5 / mTLS<br/>user props + payload.nrTrace" --> IOT
  IOT -- "Kafka headers:<br/>newrelic, traceparent, tracestate" --> MSK1
  MSK1 --> ING
  ING -- "INSERT … tracingspancontext" --> PG
  PG -- "WAL / pgoutput" --> DBZ
  DBZ -- "headers: traceparent, tracestate" --> MSK2
  MSK2 --> CDC
  MSK2 --> OSI
  OSI -- "PUT _doc/id" --> OS
  OSD --> OS

  SIM & ING & CDC & OSI -. "APM agent" .-> NR
  DBZ -. "OTLP" .-> NR
  NRI -.-> NR

  MSK -. "topics, offsets,<br/>consumer lag" .-> KMON
  PG -. "pg_stat_*, query<br/>samples, plans" .-> PMON
  KMON & PMON -. "OTLP" .-> NR

  MSK & IOT -. "CloudWatch metrics" .-> CW
  CW -.-> FH
  FH -. "license key" .-> NR

  classDef dark fill:#1a1a1a,stroke:#6b7280,color:#ffffff
  class SIM,ING,PG,DBZ,CDC,OSI,OS,OSD,NRI,KMON,PMON,IOT,MSK1,MSK2,CW,FH,NR dark
  style EKS fill:#000000,stroke:#6b7280,color:#ffffff
  style MSK fill:#000000,stroke:#6b7280,color:#ffffff
```

Browse the indexed data with `make opensearch-ui` (OpenSearch Dashboards on
`localhost:5601`; a hook Job creates the `iot-telemetry` index pattern on deploy) or
`make opensearch-peek` (count and newest documents). Each document carries a `trace_id`
field that matches the trace in New Relic.

## Topics and transactions

| Topic | Written by | Read by (consumer group) |
|-------|-----------|--------------------------|
| `iot.telemetry.raw` | IoT Core rule (Kafka action) | `iot-ingest-consumer` |
| `iot.public.telemetry` | Debezium | `iot-cdc-consumer`, `iot-opensearch-indexer` |
| `debezium-connect-offsets`, `-configs`, `-status` | Kafka Connect worker | Kafka Connect |

| Service (APM app / OTel service) | Transaction | Notable span |
|----------------------------------|-------------|--------------|
| `iot-device-simulator` | `IoT/PublishTelemetry` | `PublishToIotCoreAsync` |
| `iot-ingest-consumer` | `Kafka/IngestTelemetry` | `PersistTelemetry` |
| `debezium-connect` | none (OTel) | `db-log-write`, `debezium-read` |
| `iot-cdc-consumer` | `Kafka/ProcessTelemetryChange` | `EvaluateAlertRules` |
| `iot-opensearch-indexer` | `Kafka/IndexTelemetry` | `IndexDocument` |

- No .NET transaction produces to Kafka. IoT Core and Debezium write the two data topics,
  so the trace travels in record headers, not in a producing span.
- The topic Job creates the two data topics (MSK has `auto.create.topics.enable=false`).
  Connect creates its own three internal topics.
- Transaction names are the `SetTransactionName` values in `SimulatorWorker`, `IngestWorker`,
  `CdcWorker` and `IndexWorker`.

Monitoring paths besides the APM agents:

- **kafka-monitoring** ([values-otel-kafka.yaml](../deploy/helm/values-otel-kafka.yaml), `make otel-kafka`) connects to the brokers over SASL/SCRAM and reports topic, offset and consumer-lag metrics.
- **postgres-monitoring** ([values-otel-postgres.yaml](../deploy/helm/values-otel-postgres.yaml), `make otel-postgres`) logs in as the `newrelic` user and reports metrics, query samples and plans for Database 360. The ingest-consumer's agent prepends `/*nr_service_guid="..."*/` to its SQL (`NEW_RELIC_TRANSACTION_TRACER_SQL_METADATA_COMMENTS_ENABLED`), and the collector reads that comment to link each query to the APM service.
- **AWS Metric Streams** ([metric-streams.tf](../infra/terraform/metric-streams.tf), `make infra-up`) streams CloudWatch's `AWS/Kafka` (cluster and broker) and `AWS/IoT` metrics through Firehose. The AWS account is linked in PUSH mode, so New Relic creates MSK and IoT entities.

## How trace context crosses each hop

| # | Hop | Carrier | Who writes it | Who reads it |
|---|-----|---------|---------------|--------------|
| 1 | Device → IoT Core | MQTT 5 user properties **and** a `nrTrace` object in the JSON payload | `ITransaction.InsertDistributedTraceHeaders` in `SimulatorWorker.PublishTelemetryAsync` | IoT rule substitution templates |
| 2 | IoT Core → MSK | Kafka record headers `newrelic`, `traceparent`, `tracestate` | IoT rule Kafka action `headers` (`${nrTrace.traceparent}` …) | — |
| 3 | MSK → ingest-consumer | Kafka headers | — | `AcceptDistributedTraceHeaders(..., TransportType.Kafka)` in `IngestWorker.HandleMessage` |
| 4 | ingest-consumer → Postgres | `tracingspancontext` column (java.util.Properties text: `traceparent=…\ntracestate=…`) | `InsertDistributedTraceHeaders` inside the `PersistTelemetry` span | Debezium `ActivateTracingSpan` SMT |
| 5 | Debezium → MSK | Kafka headers `traceparent`, `tracestate` (W3C) | Debezium SMT via the OpenTelemetry propagator | — |
| 6 | MSK → cdc-consumer | Kafka headers | — | `AcceptDistributedTraceHeaders` in `CdcWorker.HandleChangeEvent` |
| 7 | MSK → opensearch-indexer | Kafka headers (same record as hop 6, separate consumer group) | — | `AcceptDistributedTraceHeaders` in `IndexWorker.HandleChangeEvent` |

### Expected trace shape

```
iot-device-simulator   IoT/PublishTelemetry                       (root)
└─ PublishToIotCoreAsync  (MQTT publish + PUBACK)
   ┆  ⟵ gap: IoT Core rules engine + MSK (managed, no spans; see iot.core.latency.ms)
   └─ iot-ingest-consumer   Kafka/IngestTelemetry
      └─ PersistTelemetry
         ├─ Datastore/statement/Postgres/telemetry/insert
         └─ debezium-connect   db-log-write        (OTel, starts at the source commit)
            ┆  ⟵ gap: commit → capture (Debezium idle sleep, up to poll.interval.ms)
            ├─ debezium-read                       (starts when the connector captured the change)
            ├─ iot-cdc-consumer   Kafka/ProcessTelemetryChange
            │  └─ EvaluateAlertRules
            └─ iot-opensearch-indexer   Kafka/IndexTelemetry
               └─ IndexDocument   (HTTP PUT to OpenSearch; OpenSearch emits no spans)
```

When consumer lag builds (see the slow-consumer scenario in [demo-script.md](demo-script.md)),
the gap before `Kafka/IngestTelemetry` grows. The message waits in `iot.telemetry.raw`
behind the backlog, and no span covers that wait. `msk.delivery.latency.ms` measures it.

### Why both the `newrelic` and the W3C headers?

The .NET agent emits both. New Relic agents prefer W3C `traceparent`/`tracestate`
when they're present, and the `newrelic` header is a fallback for older agents.
OpenTelemetry (Debezium) only understands W3C, so only `traceparent`/`tracestate`
go into the Postgres column. The cdc-consumer gets W3C headers only, and New Relic
accepts them natively.

### Why explicit `[Transaction]` + `AcceptDistributedTraceHeaders` in the consumers?

The NR .NET agent auto-instruments `Confluent.Kafka` `Consume()`. Each consumer
also wraps message handling in an explicit `[Transaction]` and accepts the headers
itself. If the agent already has a consume transaction open, the attribute joins it
and the accept call does nothing. If not, the attribute starts a transaction and the
accept call links it. Either way the trace stays connected, and the code shows the
pattern you'd use for any transport the agent doesn't know about.

### Why is the javaagent's Kafka instrumentation disabled on Connect?

`OTEL_INSTRUMENTATION_KAFKA_ENABLED=false`. The Debezium SMT already injects the
right `traceparent` into each record. The agent's producer instrumentation would
start a producer span from whatever context is current on the send thread, which
is *not* the SMT's span, and could overwrite that header. You can flip
`kafkaConnect.otel.kafkaInstrumentation=true` to compare.
