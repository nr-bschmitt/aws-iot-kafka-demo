# New Relic end-to-end distributed tracing demo
#
#   export NEW_RELIC_LICENSE_KEY=...   # INGEST - LICENSE key, NR US datacenter
#   export NEW_RELIC_API_KEY=...       # USER key (NRAK-...), links AWS account for Metric Streams
#   export NEW_RELIC_ACCOUNT_ID=...    # New Relic account ID
#   make up                            # infra + images + operators + app (~30-40 min first time)
#   make status / make peek-raw / make peek-cdc / make psql
#   make down                          # tear everything down

# Load .env if present and export it to recipes. Use plain KEY=value lines
# (no quotes, no `export` prefix): make keeps quotes as part of the value.
ifneq (,$(wildcard .env))
include .env
export
endif

SHELL := /bin/bash
.SHELLFLAGS := -eu -o pipefail -c

TF_DIR        := infra/terraform
CHART_DIR     := deploy/helm/iot-demo
NAMESPACE     := iot-demo
RELEASE       := iot-demo
STRIMZI_VER   := 0.48.0
PLATFORM      := linux/amd64
TAG           ?= $(shell git rev-parse --short HEAD 2>/dev/null || echo dev)

# Lazily read from Terraform state (only after `make infra-up`).
tf_out = $(shell terraform -chdir=$(TF_DIR) output -raw $(1) 2>/dev/null)
REGION         = $(call tf_out,region)
CLUSTER        = $(call tf_out,cluster_name)
REGISTRY       = $(call tf_out,ecr_registry)
REPO_PREFIX    = $(call tf_out,ecr_repository_prefix)
BOOTSTRAP      = $(call tf_out,msk_bootstrap_brokers_sasl_scram)
MSK_USER       = $(call tf_out,msk_username)

# helm --set treats commas as separators; escape them in the broker list.
comma := ,
BOOTSTRAP_ESC   = $(subst $(comma),\$(comma),$(BOOTSTRAP))

DOTNET_SERVICES := device-simulator:DeviceSimulator ingest-consumer:IngestConsumer cdc-consumer:CdcConsumer opensearch-indexer:OpenSearchIndexer

.PHONY: otel-postgres otel-kafka help up infra-up kubeconfig login build push operators deploy test status logs-device logs-ingest \
        logs-cdc logs-indexer logs-connect connector-status peek-raw peek-cdc psql opensearch-ui opensearch-peek iot-errors restart down check-license \
        check-nr-api metric-stream-status scenario-lag-on scenario-lag-off scenario-status

help: ## Show targets
	@grep -E '^[a-zA-Z_-]+:.*?## ' $(MAKEFILE_LIST) | awk 'BEGIN {FS = ":.*?## "}; {printf "  \033[36m%-18s\033[0m %s\n", $$1, $$2}'

up: infra-up kubeconfig login build push operators deploy otel-kafka otel-postgres ## Everything, end to end

check-license:
	@test -n "$${NEW_RELIC_LICENSE_KEY:-}" || { echo "NEW_RELIC_LICENSE_KEY is not set"; exit 1; }

check-nr-api:
	@test -n "$${NEW_RELIC_API_KEY:-}" || { echo "NEW_RELIC_API_KEY (USER key) is not set"; exit 1; }
	@test -n "$${NEW_RELIC_ACCOUNT_ID:-}" || { echo "NEW_RELIC_ACCOUNT_ID is not set"; exit 1; }

infra-up: check-license check-nr-api ## terraform apply (VPC, EKS, MSK, IoT Core, ECR, k8s secrets, metric stream)
	terraform -chdir=$(TF_DIR) init -upgrade
	TF_VAR_new_relic_license_key="$$NEW_RELIC_LICENSE_KEY" \
	TF_VAR_new_relic_api_key="$$NEW_RELIC_API_KEY" \
	TF_VAR_new_relic_account_id="$$NEW_RELIC_ACCOUNT_ID" \
	  terraform -chdir=$(TF_DIR) apply -auto-approve

kubeconfig: ## Point kubectl at the demo cluster
	aws eks update-kubeconfig --region $(REGION) --name $(CLUSTER)

login: ## docker login to ECR
	aws ecr get-login-password --region $(REGION) | docker login --username AWS --password-stdin $(REGISTRY)

build: ## Build all images (linux/amd64)
	for svc in $(DOTNET_SERVICES); do \
	  name=$${svc%%:*}; project=$${svc##*:}; \
	  docker build --platform $(PLATFORM) -f src/Dockerfile --build-arg PROJECT=$$project \
	    -t $(REPO_PREFIX)/$$name:$(TAG) src; \
	done
	docker build --platform $(PLATFORM) -t $(REPO_PREFIX)/kafka-connect:$(TAG) docker/kafka-connect

push: ## Push all images to ECR
	for name in device-simulator ingest-consumer cdc-consumer opensearch-indexer kafka-connect; do \
	  docker push $(REPO_PREFIX)/$$name:$(TAG); \
	done

operators: check-license ## Install Strimzi operator + New Relic nri-bundle
	helm upgrade --install strimzi oci://quay.io/strimzi-helm/strimzi-kafka-operator \
	  --version $(STRIMZI_VER) --namespace strimzi --create-namespace \
	  --set watchNamespaces="{$(NAMESPACE)}" --wait
	helm repo add newrelic https://helm-charts.newrelic.com >/dev/null 2>&1 || true
	helm repo update newrelic
	helm upgrade --install newrelic-bundle newrelic/nri-bundle \
	  --namespace newrelic --create-namespace \
	  -f deploy/helm/values-nri-bundle.yaml \
	  --set global.licenseKey="$$NEW_RELIC_LICENSE_KEY" \
	  --set global.cluster=$(CLUSTER)

deploy: ## helm upgrade --install the demo chart
	helm upgrade --install $(RELEASE) $(CHART_DIR) --namespace $(NAMESPACE) \
	  --set image.repositoryPrefix=$(REPO_PREFIX) \
	  --set image.tag=$(TAG) \
	  --set-string "kafka.bootstrapServers=$(BOOTSTRAP_ESC)" \
	  --set kafka.username=$(MSK_USER)

otel-kafka: ## OTel collector: MSK topic/consumer-lag metrics to New Relic (kafkametrics receiver)
	helm repo add open-telemetry https://open-telemetry.github.io/opentelemetry-helm-charts >/dev/null 2>&1 || true
	helm repo update open-telemetry
	helm upgrade --install kafka-monitoring open-telemetry/opentelemetry-collector \
	  --namespace $(NAMESPACE) -f deploy/helm/values-otel-kafka.yaml \
	  --set "config.receivers.kafka_metrics/cluster.brokers={$(BOOTSTRAP)}"

otel-postgres: ## OTel collector: PostgreSQL metrics, query samples and plans to New Relic (needs `make deploy` first)
	helm repo add open-telemetry https://open-telemetry.github.io/opentelemetry-helm-charts >/dev/null 2>&1 || true
	helm repo update open-telemetry
	helm upgrade --install postgres-monitoring open-telemetry/opentelemetry-collector \
	  --namespace $(NAMESPACE) -f deploy/helm/values-otel-postgres.yaml

restart: ## Restart the .NET workloads (e.g. after pushing the same tag)
	kubectl -n $(NAMESPACE) rollout restart deploy/device-simulator deploy/ingest-consumer deploy/cdc-consumer deploy/opensearch-indexer

DELAY ?= 1500

scenario-lag-on: ## Slow ingest-consumer by DELAY ms/message (default 1500) so lag builds; takes up to ~60s to apply
	kubectl -n $(NAMESPACE) patch configmap scenario-control --type merge -p '{"data":{"ingest-delay-ms":"$(DELAY)"}}'

scenario-lag-off: ## Remove the ingest-consumer delay; lag drains
	kubectl -n $(NAMESPACE) patch configmap scenario-control --type merge -p '{"data":{"ingest-delay-ms":"0"}}'

scenario-status: ## Show the scenario delay (ConfigMap vs. what the pod sees)
	@echo "configmap: $$(kubectl -n $(NAMESPACE) get configmap scenario-control -o jsonpath='{.data.ingest-delay-ms}') ms"
	@echo "pod sees:  $$(kubectl -n $(NAMESPACE) exec deploy/ingest-consumer -- cat /etc/scenario/ingest-delay-ms 2>/dev/null) ms"

test: ## Run .NET unit tests (needs the .NET 10 SDK)
	dotnet test src/IotDemo.slnx

status: ## Pods, Connect and connector readiness
	kubectl -n $(NAMESPACE) get pods,kafkaconnect,kafkaconnector

connector-status: ## Debezium connector/task state from the Connect REST API
	pod=$$(kubectl -n $(NAMESPACE) get pod -l strimzi.io/kind=KafkaConnect -o name | head -1); \
	kubectl -n $(NAMESPACE) exec "$$pod" -- curl -s http://localhost:8083/connectors/telemetry-cdc/status; \
	echo

logs-device: ## Tail device simulator logs
	kubectl -n $(NAMESPACE) logs -f deploy/device-simulator
logs-ingest: ## Tail ingest consumer logs
	kubectl -n $(NAMESPACE) logs -f deploy/ingest-consumer
logs-cdc: ## Tail CDC consumer logs
	kubectl -n $(NAMESPACE) logs -f deploy/cdc-consumer
logs-indexer: ## Tail OpenSearch indexer logs
	kubectl -n $(NAMESPACE) logs -f deploy/opensearch-indexer
logs-connect: ## Tail Kafka Connect / Debezium logs
	kubectl -n $(NAMESPACE) logs -f -l strimzi.io/cluster=debezium,strimzi.io/kind=KafkaConnect

peek-raw: ## Show 5 records (with headers) that IoT Core wrote to MSK
	kubectl -n $(NAMESPACE) exec deploy/kafka-toolbox -- bash -c \
	  '/opt/kafka/bin/kafka-console-consumer.sh --bootstrap-server "$$KAFKA_BOOTSTRAP_SERVERS" \
	   --consumer.config /tmp/client.properties --topic iot.telemetry.raw --max-messages 5 \
	   --property print.headers=true --property print.key=true'

peek-cdc: ## Show 5 Debezium change events (with headers)
	kubectl -n $(NAMESPACE) exec deploy/kafka-toolbox -- bash -c \
	  '/opt/kafka/bin/kafka-console-consumer.sh --bootstrap-server "$$KAFKA_BOOTSTRAP_SERVERS" \
	   --consumer.config /tmp/client.properties --topic iot.public.telemetry --max-messages 5 \
	   --property print.headers=true --property print.key=true'

opensearch-ui: ## Open OpenSearch Dashboards at http://localhost:5601 (Ctrl-C to stop)
	@echo "Dashboards: http://localhost:5601  (Discover: create index pattern iot-telemetry*)"
	kubectl -n $(NAMESPACE) port-forward svc/opensearch-dashboards 5601:5601

opensearch-peek: ## Show doc count and the 3 newest documents in the iot-telemetry index
	kubectl -n $(NAMESPACE) exec sts/opensearch -- sh -c \
	  'curl -s "localhost:9200/iot-telemetry/_count?pretty"; curl -s "localhost:9200/iot-telemetry/_search?size=3&sort=@timestamp:desc&pretty"'

psql: ## Show the latest rows and their stored trace context
	kubectl -n $(NAMESPACE) exec postgres-0 -- bash -c \
	  'psql -U "$$POSTGRES_USER" -d "$$POSTGRES_DB" -c "SELECT id, device_id, temperature_c, device_ts_ms, replace(tracingspancontext, chr(10), chr(32)) AS tracingspancontext FROM telemetry ORDER BY id DESC LIMIT 5"'

metric-stream-status: ## CloudWatch metric stream state + Firehose deliveries to New Relic (last 15 min)
	aws cloudwatch get-metric-stream --region $(REGION) --name $(call tf_out,metric_stream_name) \
	  --query '{state:State,format:OutputFormat,namespaces:IncludeFilters[].Namespace}'
	aws cloudwatch get-metric-statistics --region $(REGION) --namespace AWS/Firehose \
	  --metric-name DeliveryToHttpEndpoint.Success \
	  --dimensions Name=DeliveryStreamName,Value=$(call tf_out,metric_stream_firehose_name) \
	  --start-time $$(date -u -v-15M +%Y-%m-%dT%H:%M:%SZ 2>/dev/null || date -u -d '15 min ago' +%Y-%m-%dT%H:%M:%SZ) \
	  --end-time $$(date -u +%Y-%m-%dT%H:%M:%SZ) --period 300 --statistics Average \
	  --query 'sort_by(Datapoints,&Timestamp)[].[Timestamp,Average]' --output text

iot-errors: ## Recent IoT rule errors (e.g. Kafka action failures)
	aws logs tail $(call tf_out,iot_rule_error_log_group) --region $(REGION) --since 30m

down: check-nr-api ## Uninstall everything and terraform destroy (NR API key needed to unlink the AWS account)
	if [ -n "$(CLUSTER)" ]; then \
	  aws eks update-kubeconfig --region $(REGION) --name $(CLUSTER) --alias $(CLUSTER); \
	  helm uninstall $(RELEASE) -n $(NAMESPACE) --kube-context $(CLUSTER) --wait || true; \
	  kubectl --context $(CLUSTER) -n $(NAMESPACE) delete pvc --all --wait=true --timeout=300s || true; \
	  helm uninstall newrelic-bundle -n newrelic --kube-context $(CLUSTER) --wait || true; \
	  helm uninstall strimzi -n strimzi --kube-context $(CLUSTER) --wait || true; \
	else \
	  echo "No cluster in Terraform state; skipping helm uninstall"; \
	fi
	terraform -chdir=$(TF_DIR) destroy -auto-approve \
	  -var "new_relic_license_key=$${NEW_RELIC_LICENSE_KEY:-unused-during-destroy}" \
	  -var "new_relic_api_key=$$NEW_RELIC_API_KEY" \
	  -var "new_relic_account_id=$$NEW_RELIC_ACCOUNT_ID"
