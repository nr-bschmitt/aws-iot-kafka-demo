# Demo script

**Story.** Customers say items are slow to appear in the online portal. The portal reads from
OpenSearch, so the question is where the time goes between a device reading and the item
being searchable. This demo assumes the slowness is already known and starts from a slow
trace. Section 5 creates one on demand with `make scenario-lag-on`.

## 0. Before the audience arrives
- `make up` (first time ~30–40 min). Then `make status`: every pod should be `Running`,
  and the KafkaConnect and KafkaConnector should show `READY=True`.
- Let it run for 5+ minutes so New Relic has data.

## 1. Show the plumbing (2 min)
```bash
make logs-device      # "Published sensor-003 ... trace.id=4bf9..."
make peek-raw         # Kafka headers set by the IoT Core rule: traceparent / tracestate / newrelic
make psql             # tracingspancontext column: "traceparent=00-4bf9...-...-01 tracestate=..."
make peek-cdc         # Debezium event headers: traceparent with the SAME trace id
make logs-cdc         # "CDC c telemetry.id=... e2e=850ms ... trace.id=4bf9..."
```
Copy a `trace.id` from the device log and show that it appears at every stage.
Each line ends with `NR-LINKING|<entity guid>|<host>|<trace.id>|<span.id>|<app name>|`.
New Relic parses that token into attributes, which is what links the line to the entity and trace.

## 2. New Relic: one trace, five services (5 min)
1. **APM & Services → iot-device-simulator → Distributed tracing.** Open a recent
   `IoT/PublishTelemetry` trace.
2. Walk the waterfall: device → (gap = IoT Core + MSK) → ingest consumer → Postgres
   INSERT → debezium-connect `db-log-write` / `debezium-read` → cdc-consumer, with
   opensearch-indexer (`Kafka/IndexTelemetry`) as a sibling branch.
3. Click the Postgres datastore span. It shows the SQL, the duration and the database instance.
4. Click a cdc-consumer span → **Logs** tab. These are logs in context from Fluent Bit plus agent decoration.
5. **Service map**: entity relationships are inferred from the traces.

## 3. NRQL to have ready

All five services in each trace (device, ingest, Debezium, cdc, indexer):
```sql
FROM Span SELECT uniqueCount(entity.name) AS services, uniques(entity.name)
FACET trace.id SINCE 15 minutes ago LIMIT 20
```

Hop-by-hop latency (custom attributes on the consumer transactions):
```sql
FROM Transaction SELECT average(iot.core.latency.ms), average(msk.delivery.latency.ms)
WHERE appName = 'iot-ingest-consumer' SINCE 30 minutes ago TIMESERIES
```
```sql
FROM Transaction SELECT average(e2e.latency.ms), percentile(e2e.latency.ms, 95),
       average(debezium.capture.latency.ms), average(cdc.latency.ms)
WHERE appName = 'iot-cdc-consumer' SINCE 30 minutes ago TIMESERIES
```

Business events joined to traces:
```sql
FROM IotTelemetryProcessed SELECT count(*), filter(count(*), WHERE alert IS TRUE) AS alerts
FACET deviceId SINCE 1 hour ago
```

## 4. "What if it breaks?" (optional)
- `kubectl -n iot-demo scale deploy/cdc-consumer --replicas=0` → traces stop at
  `debezium-read`, and lag builds up. Scale back up and watch it catch up.
- `helm upgrade ... --set kafkaConnect.otel.kafkaInstrumentation=true` → compare
  trace continuity on the Debezium hop.

## 5. Scenario: slow ingest consumer (lag slows the trace)

To narrate it on a dashboard, open the **Gaps explained** page of the MSK dashboard and
read it top to bottom: total delay, gap A (IoT Core), gap B (MSK wait), gap C
(commit to capture), the comparison, then this scenario.

Start here for the "items are slow to appear" story: open **Distributed tracing**, sort by
duration, and open a slow trace. The `e2e.latency.ms` attribute on `Kafka/IndexTelemetry`
and the dashboard panel "Time for an item to appear in OpenSearch" give the number.

Shows consumer lag building on `iot.telemetry.raw` and the same backlog stretching
traces. Nothing is wrong with the code path; the consumer is just too slow for the
input rate.

1. Baseline: open the MSK dashboard. Lag is ~0 and `msk.delivery.latency.ms` is low.
2. `make scenario-lag-on` (default `DELAY=1500` ms per message; the simulator sends
   ~1 msg/s, so the consumer drains ~0.67 msg/s). The ConfigMap change reaches the
   pod in up to ~60 s; `make scenario-status` shows when it has. For a faster
   build-up, add devices: `helm upgrade --reuse-values --set deviceSimulator.deviceCount=10`
   (2 msg/s, so lag grows ~1.3 msg/s).
3. After 1-3 min: lag for group `iot-ingest-consumer` climbs and
   `msk.delivery.latency.ms` rises with it.
4. Open a recent trace. The `SimulatedSlowProcessing` span is the per-message delay,
   but the bigger effect is the widening gap between `PublishToIotCoreAsync` and
   `Kafka/IngestTelemetry`: the message sat in the topic behind the backlog. The CDC
   hops stay fast, yet `e2e.latency.ms` grows because it counts from the device timestamp.
5. `make scenario-lag-off`. Lag drains and latencies fall back.

```sql
FROM Transaction SELECT average(msk.delivery.latency.ms), average(scenario.ingest.delay.ms)
WHERE appName = 'iot-ingest-consumer' SINCE 30 minutes ago TIMESERIES
```
```sql
FROM Transaction SELECT average(e2e.latency.ms) WHERE appName = 'iot-cdc-consumer'
SINCE 30 minutes ago TIMESERIES
```
```sql
FROM Span SELECT max(timestamp) - min(timestamp) AS 'trace span ms' WHERE entity.name = 'iot-ingest-consumer'
OR entity.name = 'iot-device-simulator' FACET trace.id SINCE 30 minutes ago LIMIT 20
```

## 6. Browse the data in OpenSearch
1. `make opensearch-ui`, open http://localhost:5601, then open Discover. The `iot-telemetry`
   index pattern (time field `@timestamp`) is created by a hook Job on deploy. Widen the
   time range if it looks empty.
2. Pick a document and copy its `trace_id`. Find the trace in New Relic by that id; the
   `IndexDocument` span is the OpenSearch call.
3. Quick check without the UI: `make opensearch-peek`.
4. The indexer's consumer group `iot-opensearch-indexer` shows up on the lag panels alongside
   `iot-cdc-consumer`. Two groups read one topic and each tracks its own offsets.

## 7. Postgres: which service drives which query
Needs `make otel-postgres` (part of `make up`). Let it run a few minutes first.
1. In the Postgres datastore span from section 2, look at the SQL. It starts with
   `/*nr_service_guid="..."*/`. The .NET agent adds that comment (SQL metadata comments), and
   it is the APM entity GUID of `iot-ingest-consumer`.
2. **All Capabilities → Databases → PostgreSQL instance.** Open the demo instance.
   Show top queries and query samples. The `INSERT INTO public.telemetry` entry links back to
   `iot-ingest-consumer` because the collector reads the same comment.
3. Open a query plan for the INSERT. The `newrelic` monitoring user needs `INSERT` on
   `public.telemetry` for this, otherwise the collector logs `permission denied`.

```sql
FROM Log SELECT count(*) WHERE db.system.name = 'postgresql' FACET event.name SINCE 30 minutes ago
```
Attribute names are unchecked against live data. If a query returns nothing, run
`SELECT *` on one event and use the real names.
