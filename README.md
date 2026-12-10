# New Relic distributed tracing across IoT Core, MSK, Debezium and OpenSearch (.NET on EKS)

This demo shows one New Relic distributed trace that starts on a (simulated) IoT
device and survives two hops that APM agents can't see by themselves: the
**AWS IoT Core** rules engine and **Postgres change-data-capture via Debezium**.

```
device-simulator ──MQTT5──▶ IoT Core ──rule──▶ MSK [iot.telemetry.raw] ──▶ ingest-consumer ──INSERT──▶ Postgres
   (.NET, NR agent)                                                         (.NET, NR agent)              │ WAL
                                                                                                          ▼
                           cdc-consumer ◀── MSK [iot.public.telemetry] ◀── Debezium on Kafka Connect (OTel agent)
                          (.NET, NR agent)                │
                                                          └──▶ opensearch-indexer ──PUT──▶ OpenSearch
                                                               (.NET, NR agent)      (second consumer group)
```

See [docs/architecture.md](docs/architecture.md) for how the context crosses each hop,
and [docs/demo-script.md](docs/demo-script.md) for the walkthrough and NRQL.

## What gets deployed

| Layer | Resources |
|-------|-----------|
| Terraform (`infra/terraform`) | VPC (2 AZ, 1 NAT), EKS 1.34 (3× t3.large), MSK provisioned (2× kafka.t3.small, SASL/SCRAM), IoT thing/cert/policy, IoT topic rule → Kafka (VPC destination), ECR repos, K8s namespace + secrets + gp3 StorageClass |
| Operators (`make operators`) | Strimzi 0.48 (watching `iot-demo`), New Relic `nri-bundle` |
| Helm (`deploy/helm/iot-demo`) | device-simulator, ingest-consumer, cdc-consumer, opensearch-indexer, Postgres 17, OpenSearch 2.19 + Dashboards (single node, security off), KafkaConnect + Debezium KafkaConnector, topic-creation Job, Kafka toolbox |
| Kafka monitoring (`make otel-kafka`) | NRDOT collector that sends MSK topic and consumer-group metrics to New Relic (see [Kafka monitoring](#kafka-monitoring)) |
| PostgreSQL monitoring (`make otel-postgres`) | NRDOT collector with the `nrpostgresql` receiver, plus a read-only `newrelic` DB user created by the chart (see [PostgreSQL monitoring](#postgresql-monitoring)) |

The Kafka brokers and topics live in **Amazon MSK**, not in the cluster. Strimzi only
manages the Kafka Connect worker, which is an MSK client.

## Prerequisites
- AWS account and credentials with admin-ish rights. The region defaults to
  `us-east-1`; change it with `export TF_VAR_region=us-west-2` (see [Choosing a region](#choosing-a-region)).
- New Relic account (US datacenter), its **INGEST - LICENSE** key, and a **USER** API key
  (`NRAK-...`, used to link the AWS account for [AWS Metric Streams](#aws-metric-streams-msk-and-iot-core))
- `terraform` ≥ 1.6, `aws` CLI v2, `kubectl`, `helm` ≥ 3.14, `docker` (with buildx for linux/amd64), `make`
  (the stock macOS GNU Make 3.81 works)
- Optional: the .NET 10 SDK for `make test` / local builds. Without it, run the tests in a container:
  `docker run --rm -v "$PWD/src":/src -w /src mcr.microsoft.com/dotnet/sdk:10.0 dotnet test IotDemo.slnx`

## Quickstart
```bash
export AWS_PROFILE=...                 # or other AWS credentials
export NEW_RELIC_LICENSE_KEY=...       # INGEST - LICENSE key
export NEW_RELIC_API_KEY=...           # USER key (NRAK-...)
export NEW_RELIC_ACCOUNT_ID=...        # New Relic account ID
export TF_VAR_region=us-west-2         # optional, defaults to us-east-1

make up        # = infra-up kubeconfig login build push operators deploy otel-kafka otel-postgres
make status
make peek-raw  # headers written by IoT Core
make peek-cdc  # headers written by Debezium
```
Then in New Relic open **APM → iot-device-simulator → Distributed tracing**.

Useful targets: `make help`, `logs-device|logs-ingest|logs-cdc|logs-indexer|logs-connect`,
`connector-status`, `psql`, `opensearch-ui`, `opensearch-peek`, `iot-errors`, `restart`.

The apps have no web UI. Use New Relic, the `make` targets above, or `kubectl port-forward`
to `svc/debezium-connect-api` (8083) or `svc/postgres` (5432).

### Choosing a region
`region` is a Terraform variable, so `TF_VAR_region` (or `region = "..."` in
`terraform.tfvars`) is enough; no code change. `AWS_REGION` only affects the AWS CLI.
Set `TF_VAR_region` in every shell that runs `make`, because Terraform reads state for
one region at a time. If it's unset, Terraform plans to destroy the stack and rebuild it
in `us-east-1`. The `make` targets read the region back from Terraform output.

### Iterating on code
```bash
make build push TAG=v2 && make deploy TAG=v2
```
Use a new `TAG` for every change. Without commits, `TAG` defaults to `dev`, and a node
that already cached `:dev` keeps running the old image after you push a new one
(`imagePullPolicy: IfNotPresent`, and Strimzi doesn't expose a pull policy for Connect).

## OpenSearch
`opensearch-indexer` reads `iot.public.telemetry` in its own consumer group
(`iot-opensearch-indexer`), so it gets every change event the cdc-consumer does, and writes
each row to the `iot-telemetry` index. Its transaction `Kafka/IndexTelemetry` joins the
same trace and is a sibling of `Kafka/ProcessTelemetryChange` under `db-log-write`.
OpenSearch emits no spans, so the `IndexDocument` span is the only trace of the call.

- **Browse the data:** `make opensearch-ui` port-forwards OpenSearch Dashboards to
  http://localhost:5601. The `iot-telemetry` index pattern (time field `@timestamp`) is created
  and set as default by the `opensearch-dashboards-setup` hook Job on each deploy, so Discover
  works straight away. Widen the time range if it looks empty.
  `make opensearch-peek` prints the document count and the 3 newest documents.
- **Link to the trace:** each document has a `trace_id` field.
- **Demo only:** the security plugin is off (no TLS, no auth), and the single node has no
  replicas. It runs in the cluster and is not exposed.
- **Sizing:** OpenSearch uses a 384m heap (640Mi request, 896Mi limit) and Dashboards 384Mi
  to 768Mi. Raise them in `values.yaml` if a pod is OOM-killed.
- **Client:** plain `HttpClient`, not an OpenSearch client package. Whether the .NET agent
  also records the call as an external span has not been checked.

## Application logs
The four .NET services write one line per log event to stdout, and nri-bundle's Fluent Bit
ships it to New Relic. A shared console formatter (`src/Shared/Logging`) appends the
`NR-LINKING|...` token to each line, which links the log to the APM entity and, inside a
transaction, to the trace and span. The agent's own decoration isn't used: for
Microsoft.Extensions.Logging it only adds a scope, which the console formatters don't write.

Levels are Helm values:
- `logging.level` (default `Information`): minimum level written. Sets `Logging__LogLevel__Default`.
- `logging.perMessageLevel` (default `Information`): level of the per-message lines
  (`Published`, `Ingested`, `CDC`). Set it to `Debug` to hide them.

For example, `helm upgrade ... --set logging.level=Debug` also shows trace-header and
tombstone details.

## Kafka monitoring
`make otel-kafka` installs the `open-telemetry/opentelemetry-collector` chart as
`kafka-monitoring` in `iot-demo`, using the NRDOT collector. Its `kafka_metrics` receiver
connects to MSK over TLS with SASL/SCRAM and exports OTLP to New Relic. Config is in
[deploy/helm/values-otel-kafka.yaml](deploy/helm/values-otel-kafka.yaml), based on New
Relic's [Kafka OpenTelemetry docs](https://docs.newrelic.com/docs/opentelemetry/integrations/kafka/overview/).

- **Covered:** brokers, topics (partitions, replication, in-sync replicas), consumer-group
  lag, offsets and members, and per-partition offsets for throughput.
- **Not covered:** broker internals such as bytes in/out, request latency, CPU and disk.
  The documented JMX setup needs an exporter inside the broker JVM, which MSK doesn't allow.
  Get those from CloudWatch (`AWS/Kafka`) or MSK open monitoring.
- **Dashboard:** `make infra-up` creates it from [deploy/newrelic/kafka-dashboard.json](deploy/newrelic/kafka-dashboard.json)
  ([dashboard.tf](infra/terraform/dashboard.tf)), swapping in your account ID; the `kafka_dashboard_url`
  output has the link. To import by hand instead (Dashboards → Import), edit `accountIds` from `1234567` to yours.
  The **Gaps explained** page walks the three span-less gaps (IoT Core, MSK wait, commit-to-capture) in trace order.
  The **Data ingest** page estimates GB ingested by data type and by instrumentation source, with an `NrConsumption` cross-check.
- **Alerts:** [deploy/newrelic/kafka-alerts.graphql](deploy/newrelic/kafka-alerts.graphql) has
  NerdGraph mutations for high consumer lag and for a consumer group with no members.
- **Quick check:**
  `FROM Metric SELECT latest(kafka.consumer_group.lag_sum) WHERE kafka.cluster.name = 'nr-iot-dt-demo' FACET group, topic`.
  Lag is normally 0 at the default publish rate. Scale `deviceSimulator.deviceCount` up or
  scale a consumer to 0 to see it move.
- **Lag scenario:** `make scenario-lag-on` slows ingest-consumer so lag builds and traces
  stretch; `make scenario-lag-off` reverts. Walkthrough in [docs/demo-script.md](docs/demo-script.md#5-scenario-slow-ingest-consumer-lag-slows-the-trace).

### kafkametrics receiver vs. CloudWatch (`AWS/Kafka`)
Both feed New Relic and they cover different ground. This comparison is from the AWS
and OpenTelemetry docs and has not been diffed against this demo's live data.

| | `kafka_metrics` receiver (`make otel-kafka`) | CloudWatch via Metric Stream |
|---|---|---|
| Consumer lag | `kafka.consumer_group.lag`, `lag_sum`. No MSK setting needed. | `SumOffsetLag`, `MaxOffsetLag`, `OffsetLag`, and `EstimatedMaxTimeLag` (lag in seconds). Needs `enhanced_monitoring = "PER_TOPIC_PER_PARTITION"` on the cluster, which adds CloudWatch cost. |
| Offsets | Per-partition `current_offset` and `oldest_offset`, and per-group `offset_sum`. This is what the "produced/consumed per second" dashboard widgets use. | None. `MessagesInPerSec` approximates throughput and needs `PER_TOPIC_PER_BROKER`. |
| Consumer group members | `kafka.consumer_group.members` (used by the "no members" alert). | Not available. |
| Topic configuration | Partitions, replication factor, min in-sync replicas. | Not available. |
| In-sync replicas | Per topic and partition. | Cluster and broker counts only (`UnderReplicatedPartitions`, `UnderMinIsrPartitionCount`). |
| Broker internals | None (no JMX on MSK). | CPU, disk, bytes in/out, request latency, network. |
| Freshness | 30 s scrape, sent straight to New Relic. | 1 minute granularity plus Metric Stream and Firehose buffering, typically a few minutes behind. |
| What you run | A collector pod and SASL/SCRAM credentials. | Nothing in the cluster. |
| Portability | Works with any Kafka cluster. | MSK only. |

Use the receiver for live lag, offsets, membership and topic config. Use CloudWatch for
broker health and for `EstimatedMaxTimeLag`. For the lag demo scenario (see
[docs/demo-script.md](docs/demo-script.md)) prefer the receiver, because its 30 s
scrape shows lag building soon after `make scenario-lag-on`. CloudWatch lag lags behind.

## AWS Metric Streams (MSK and IoT Core)
`make infra-up` also creates a CloudWatch Metric Stream ([metric-streams.tf](infra/terraform/metric-streams.tf))
that ships **only** the `AWS/Kafka` (MSK) and `AWS/IoT` (IoT Core) namespaces to New Relic:

```
CloudWatch metric stream (include filter: AWS/Kafka, AWS/IoT, OpenTelemetry 0.7)
  -> Kinesis Data Firehose (HTTP endpoint https://aws-api.newrelic.com/cloudwatch-metrics/v1, license key)
     -> New Relic        (failed batches -> S3 bucket, expired after 7 days)
```

The AWS account is also linked to New Relic in **Metric Streams (PUSH)** mode
(`newrelic_cloud_aws_link_account` plus a read-only IAM role that New Relic assumes with your
account ID as external ID), so New Relic creates MSK cluster/broker and IoT entities.
That's why `infra-up` and `down` need `NEW_RELIC_API_KEY` and `NEW_RELIC_ACCOUNT_ID`.

- MSK stays at the free `DEFAULT` monitoring level: cluster and broker metrics only. Topic-level
  metrics and consumer lag come from the [Kafka monitoring](#kafka-monitoring) collector.
- IoT Core metrics only appear while there is traffic (rule matches, Kafka action success/failure, publishes).
- Stream other services by adding namespaces to `metric_stream_namespaces` in `terraform.tfvars`.
- EU accounts: set `new_relic_metric_stream_endpoint = "https://aws-api.eu01.nr-data.net/cloudwatch-metrics/v1"`
  and the provider `region` in [providers.tf](infra/terraform/providers.tf).

Check delivery with `make metric-stream-status` (stream state and Firehose
`DeliveryToHttpEndpoint.Success`; `1` means every batch landed), then in New Relic:

```sql
FROM Metric SELECT uniques(aws.Namespace) WHERE collector.name = 'cloudwatch-metric-streams' SINCE 30 minutes ago
FROM Metric SELECT uniques(metricName) WHERE aws.Namespace = 'AWS/Kafka' SINCE 30 minutes ago
FROM Metric SELECT uniques(metricName) WHERE aws.Namespace = 'AWS/IoT' SINCE 30 minutes ago
```

The first query should return only `AWS/Kafka` and `AWS/IoT`.

## PostgreSQL monitoring
`make otel-postgres` installs a second collector (`postgres-monitoring`) that sends
PostgreSQL metrics, top queries, query samples and query plans to New Relic. It follows New
Relic's [self-hosted PostgreSQL guide](https://docs.newrelic.com/docs/opentelemetry/db360/postgresql/hosted/);
config is in [deploy/helm/values-otel-postgres.yaml](deploy/helm/values-otel-postgres.yaml).
Run `make deploy` first.

- **What `make deploy` sets up:** Postgres starts with `pg_stat_statements` preloaded and
  the recommended `track_*` parameters (a Postgres restart on first upgrade). A post-install
  Job creates the `newrelic` user, the `otel` schema, the grants and the
  `pg_stat_statements` extension in the app database and in `postgres`, which the collector also
  queries. The password is generated once and kept in the `postgres-monitor` Secret.
- **Not read-only:** `newrelic` also has `INSERT` on `public.telemetry`. Postgres checks table
  privileges for `EXPLAIN`, so without it the collector can't get a plan for the ingest-consumer's
  INSERT and logs `permission denied for table telemetry`. Drop the grant (and accept those errors)
  if the monitoring user must stay read-only.
- **APM link:** the ingest-consumer sets
  `NEW_RELIC_TRANSACTION_TRACER_SQL_METADATA_COMMENTS_ENABLED=1`, so its SQL carries
  `nr_service_guid` and New Relic can show which service drives which queries (needs .NET
  agent 10.54.0+). The collector uses `postgres:5432`, the address the app connects to, because the
  link matches on connection address and port.
- **No TLS:** the receiver defaults to `sslmode=require` and the demo Postgres has no TLS, so
  `tls.insecure` is set. Enable TLS on Postgres before using this outside a demo.
- **Find it:** New Relic **All Capabilities → Databases**, entity type **PostgreSQL instance**.
  Query samples and top queries are logs with `db.system.name = 'postgresql'`.
- **Log noise:** the receiver may log `could not determine data type of parameter $2` for
  statements it can't `EXPLAIN` (parameterized queries). Set `events.db.server.query_plan.enabled`
  to `false` in the values file to stop collecting plans.

## Teardown
```bash
make down
```
This writes a kubeconfig entry for the demo cluster, uninstalls the Helm releases, deletes the
PersistentVolumeClaims (Postgres and OpenSearch) so their EBS volumes are released, and runs
`terraform destroy`. Volumes left behind by a StatefulSet would otherwise keep billing. If Terraform output has no cluster,
it skips the Helm step. Check for leftover EBS volumes, ENIs or MSK configurations if
destroy fails part-way.

## Cost
While it's running, expect roughly **$12–15/day** (EKS control plane, 3× t3.large,
NAT gateway, 2× MSK kafka.t3.small, EBS) plus New Relic ingest. The metric stream adds
CloudWatch's per-metric-update charge and Firehose ingest; with only two namespaces this is cents a day.
OpenSearch and Dashboards add about 1Gi of memory requests. If a pod stays `Pending`, check
`kubectl describe pod` and add a node. **Tear it down after demos.**

## Troubleshooting

| Symptom | Cause and fix |
|---------|---------------|
| `AddressLimitExceeded` creating the NAT's EIP, then nodes `Instances failed to join` | The region's Elastic IP quota (default 5) is used up. The NAT gateway needs one, and without it the private nodes have no route out. Free an EIP, request a quota increase (L-0263D0A3), or use another region. |
| `kubectl` or `helm` says `no such host` for an EKS endpoint | The kubeconfig entry is from a previous cluster with the same name. Run `make kubeconfig`. Do this after every rebuild. |
| `make deploy`, `make otel-kafka` or `kubectl` hits the wrong cluster | They use your current kube context. `make kubeconfig` switches it to the demo cluster. |
| `docker push` says `authorization token has expired` | ECR tokens last 12 hours. Run `make login`. |
| `Error acquiring the state lock` | Another Terraform run is active, often in another terminal. Wait for it. If none is running, `terraform force-unlock <ID>`. |
| An apply fails on a timeout or a dropped connection, but the resource exists in AWS | Terraform marks the resource tainted and would replace it. Check it's healthy, then `terraform untaint <address>` before applying again. |
| `terraform destroy` fails on refresh for resources already deleted | Check each in AWS. `terraform state rm` only entries that are really gone. An IoT policy attachment can look missing but still exist; detach it with `aws iot detach-policy`. |

## Security notes (this is a demo)
- The EKS API endpoint is public. MSK is reachable only from inside the VPC.
- The Postgres user is the superuser created by the image, and Debezium uses it too.
- Every virtual device shares one IoT certificate. Real fleets use one certificate per device.
- The Kafka monitoring collector reuses the same MSK SCRAM credentials as the apps.
- The PostgreSQL collector connects as a read-only `newrelic` user (`pg_monitor`) without TLS.
- OpenSearch runs with the security plugin off: no TLS, no authentication. It is only reachable
  inside the cluster (and through `make opensearch-ui`'s port-forward).
- Terraform state contains the IoT private key, the SCRAM password and the NR license
  key. Use an encrypted remote backend if you share it.

## Known limitations
- **Best-effort delivery.** Consumers log a failed message and move on. Nothing retries or
  dead-letters it, so an OpenSearch outage loses documents from the index.
- **Sampled traces.** Only sampled traces are stored, so a given trace id may not exist. An
  unsampled trace (`-00` flag) has no downstream spans.
- **Gaps with no spans.** IoT Core and the time a record waits in a Kafka topic emit no spans.
  The waterfall shows empty space there. `msk.delivery.latency.ms` and the consumer-lag panels
  explain it.
- **Postgres is not a service in the trace.** The INSERT is a datastore span owned by
  `iot-ingest-consumer`, and Debezium is its sibling, not its child. See
  [docs/architecture.md](docs/architecture.md).
- **Topics are not entities.** Kafka topics don't appear on the entity map because nothing
  emits produce or consume spans.
- **OpenSearch** is a single node with no replicas and a short refresh delay before a new
  document is searchable. That delay is not part of `e2e.latency.ms`.

## If you run this yourself
The repo is mainly a reference, but it deploys end to end with `make up`. You need an AWS
account and a New Relic account with the keys listed under [Prerequisites](#prerequisites).
It runs EKS, MSK and a NAT gateway, which bill by the hour (see [Cost](#cost)), so run
`make down` when you finish. The region defaults to `us-east-1`; see
[Choosing a region](#choosing-a-region).

## Repo layout
```
infra/terraform/         AWS + k8s bootstrap
src/                     .NET 10 solution (IotDemo.slnx) + one Dockerfile for all services
  Shared/                Kafka settings, trace-context helpers
  DeviceSimulator/       MQTT 5 publisher (trace root)
  IngestConsumer/        MSK → Postgres
  CdcConsumer/           Debezium topic consumer (trace leaf)
  OpenSearchIndexer/     Second consumer group on the Debezium topic; indexes rows into OpenSearch
  Shared.Tests/          xUnit tests for the trace-context helpers
docker/kafka-connect/    Strimzi Connect image with Debezium + OTel
deploy/helm/             iot-demo chart, nri-bundle values, Kafka and PostgreSQL collector values
deploy/newrelic/         Kafka dashboard JSON and alert mutations
docs/                    Architecture and demo script
```

## Known caveats
1. **IoT rule header templates.** Headers come from `${nrTrace.traceparent}` (payload).
   The field is `nrTrace`, not `_trace`, because IoT SQL identifiers can't start with `_`.
   If you'd rather use the MQTT 5 user properties, change the template to
   `${get(get_user_property('traceparent'), 0)}` in `infra/terraform/iot.tf`.
   This rule hasn't been exercised against IoT Core since the rename.
2. **Debezium tracing SMT classpath.** `ActivateTracingSpan` needs the OpenTelemetry
   API jars in the plugin directory (`docker/kafka-connect/Dockerfile`). Without
   `opentelemetry-common` the connector task fails on its first event with
   `NoClassDefFoundError: io/opentelemetry/common/ComponentLoader`. The list there now
   includes it; if you hit another `NoClassDefFoundError: io/opentelemetry/...`, add that artifact.
   Check with `make connector-status` (task state must be `RUNNING`).
3. **Version pins.** Strimzi image tag, Debezium, OTel agent and API versions are
   build ARGs, and the NuGet packages float on major versions (`10.*`, `2.*`). Pin
   them once you have a working build. The Kafka collector is pinned to NRDOT `2.9.0`.
4. **IoT Core and MSK emit no spans.** They show up as a gap in the waterfall. The
   `iot.core.latency.ms` and `msk.delivery.latency.ms` attributes on the
   ingest-consumer transaction measure that gap.
5. **Sampling.** New Relic records spans only for sampled traces. A `traceparent` ending in
   `-00` (visible in `make peek-cdc` and the cdc-consumer log) is an unsampled trace, so it
   has no cdc-consumer spans even though the trace id carries through.
6. **cdc-consumer parent span.** Debezium puts the `db-log-write` span id in the record
   header, so `Kafka/ProcessTelemetryChange` appears as a sibling of `debezium-read`
   under `db-log-write`, not nested inside it.
7. **Gap inside `db-log-write`.** `db-log-write` starts at the Postgres commit time and
   `debezium-read` starts when the connector captured the change. The uninstrumented time
   between them is mostly Debezium sleeping while the replication stream is idle, up to
   `debezium.pollIntervalMs` (50 ms here, Debezium's default is 500). The two timestamps come
   from different clocks (Postgres vs. the Connect JVM), so node clock skew is included too.
