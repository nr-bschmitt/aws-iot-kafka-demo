# Architecture: topics and transactions

Which component writes each Kafka topic, and the New Relic transaction names. Source: [architecture-topics.mmd](architecture-topics.mmd). The trace-context detail is in [architecture.md](architecture.md).

```mermaid
flowchart LR
  subgraph EKS["EKS cluster (namespace iot-demo)"]
    SIM["<b>device-simulator</b><br/>APM app: iot-device-simulator<br/>txn: <b>IoT/PublishTelemetry</b><br/>span: PublishToIotCoreAsync"]
    ING["<b>ingest-consumer</b><br/>APM app: iot-ingest-consumer<br/>group: iot-ingest-consumer<br/>txn: <b>Kafka/IngestTelemetry</b><br/>span: PersistTelemetry"]
    PG[("<b>Postgres 17</b><br/>public.telemetry<br/>tracingspancontext column")]
    DBZ["<b>Kafka Connect + Debezium</b><br/>OTel service: debezium-connect<br/>spans: db-log-write, debezium-read"]
    CDC["<b>cdc-consumer</b><br/>APM app: iot-cdc-consumer<br/>group: iot-cdc-consumer<br/>txn: <b>Kafka/ProcessTelemetryChange</b><br/>span: EvaluateAlertRules"]
    COL["<b>kafka-monitoring</b><br/>NRDOT collector<br/>kafka_metrics receiver"]
    OSI["<b>opensearch-indexer</b><br/>APM app: iot-opensearch-indexer<br/>group: iot-opensearch-indexer<br/>txn: <b>Kafka/IndexTelemetry</b><br/>span: IndexDocument"]
    OS[("<b>OpenSearch 2.19</b><br/>index: iot-telemetry<br/>no spans")]
    PGCOL["<b>postgres-monitoring</b><br/>NRDOT collector<br/>nrpostgresql receiver<br/>user: newrelic (pg_monitor)"]
  end

  IOT["<b>AWS IoT Core</b><br/>rule: nr_iot_dt_demo_telemetry_to_msk<br/>no NR transaction, no spans"]

  subgraph MSK["Amazon MSK (SASL/SCRAM, 2 brokers)"]
    RAW[["<b>iot.telemetry.raw</b><br/>3 partitions, RF 2<br/>written by: IoT Core rule<br/>headers: traceparent, tracestate, newrelic"]]
    CDCT[["<b>iot.public.telemetry</b><br/>3 partitions, RF 2<br/>written by: Debezium<br/>headers: traceparent, tracestate"]]
    INT[["<b>debezium-connect-offsets / -configs / -status</b><br/>written by: Kafka Connect worker"]]
  end

  NR["<b>New Relic</b><br/>APM, Distributed Tracing,<br/>OTLP metrics"]

  SIM -- "MQTT 5 publish<br/>devices/{id}/telemetry<br/>(user props + payload.nrTrace)" --> IOT
  IOT -- "Kafka action (VPC destination)" --> RAW
  RAW -- "consume" --> ING
  ING -- "INSERT row<br/>+ trace context" --> PG
  PG -- "WAL (pgoutput)" --> DBZ
  DBZ -- "produce" --> CDCT
  DBZ -. "offsets, configs, status" .-> INT
  CDCT -- "consume" --> CDC
  CDCT -- "consume (2nd group)" --> OSI
  OSI -- "PUT _doc/id" --> OS

  SIM & ING & CDC & OSI -. "APM agents" .-> NR
  DBZ -. "OTLP spans (OTel javaagent)" .-> NR
  COL -. "topic, partition and consumer-group metrics" .-> MSK
  COL -. "OTLP metrics" .-> NR
  PGCOL -. "metrics, query samples, plans" .-> PG
  PGCOL -. "OTLP metrics + logs" .-> NR
```

Notes:
- No .NET transaction produces to Kafka. The IoT Core rule and Debezium write the two data topics, so the trace is carried by record headers, not by a producing span.
- `iot.telemetry.raw` and `iot.public.telemetry` are created by the topic Job (MSK has `auto.create.topics.enable=false`). Connect creates its own three internal topics.
- Transaction names are the `SetTransactionName` values in `SimulatorWorker`, `IngestWorker`, `CdcWorker` and `IndexWorker`.
