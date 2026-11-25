# Kafka Connect image for Strimzi: Debezium Postgres connector + OpenTelemetry.
#
# Debezium's ActivateTracingSpan SMT uses the OpenTelemetry API. That API has to be
# on the connector plugin's classpath, and the OTel Java agent provides the SDK and
# the OTLP exporter to New Relic.
#
# Keep STRIMZI_IMAGE's Kafka version in line with kafkaConnect.version in the Helm values.
ARG STRIMZI_IMAGE=quay.io/strimzi/kafka:0.48.0-kafka-4.1.0

# ---- download stage (keeps the runtime image free of build tooling) ----
FROM alpine:3.22 AS download
ARG DEBEZIUM_VERSION=3.3.1.Final
ARG OTEL_AGENT_VERSION=2.21.0
ARG OTEL_API_VERSION=1.55.0
ARG OTEL_SEMCONV_VERSION=1.37.0
ARG OTEL_INSTRUMENTATION_VERSION=2.21.0
ARG MAVEN=https://repo1.maven.org/maven2

RUN apk add --no-cache curl tar
WORKDIR /out
RUN set -eux; \
    mkdir -p plugins/debezium-postgres otel; \
    curl -fsSL "${MAVEN}/io/debezium/debezium-connector-postgres/${DEBEZIUM_VERSION}/debezium-connector-postgres-${DEBEZIUM_VERSION}-plugin.tar.gz" \
      | tar -xz -C plugins/debezium-postgres --strip-components=1; \
    # These go next to debezium-core so the plugin class loader can find them.
    # At runtime the javaagent bridges them to its SDK.
    for jar in \
      "io/opentelemetry/opentelemetry-api/${OTEL_API_VERSION}/opentelemetry-api-${OTEL_API_VERSION}.jar" \
      "io/opentelemetry/opentelemetry-context/${OTEL_API_VERSION}/opentelemetry-context-${OTEL_API_VERSION}.jar" \
      "io/opentelemetry/opentelemetry-common/${OTEL_API_VERSION}/opentelemetry-common-${OTEL_API_VERSION}.jar" \
      "io/opentelemetry/semconv/opentelemetry-semconv/${OTEL_SEMCONV_VERSION}/opentelemetry-semconv-${OTEL_SEMCONV_VERSION}.jar" \
      "io/opentelemetry/instrumentation/opentelemetry-instrumentation-api/${OTEL_INSTRUMENTATION_VERSION}/opentelemetry-instrumentation-api-${OTEL_INSTRUMENTATION_VERSION}.jar" \
    ; do \
      curl -fsSL -o "plugins/debezium-postgres/$(basename "$jar")" "${MAVEN}/${jar}"; \
    done; \
    curl -fsSL -o otel/opentelemetry-javaagent.jar \
      "https://github.com/open-telemetry/opentelemetry-java-instrumentation/releases/download/v${OTEL_AGENT_VERSION}/opentelemetry-javaagent.jar"; \
    chmod -R a+rX /out

# ---- runtime ----
FROM ${STRIMZI_IMAGE}
USER root:root
COPY --from=download /out/plugins/ /opt/kafka/plugins/
COPY --from=download /out/otel/ /opt/otel/
USER 1001
