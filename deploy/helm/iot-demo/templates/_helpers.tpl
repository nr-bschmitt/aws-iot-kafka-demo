{{- define "iot-demo.labels" -}}
app.kubernetes.io/part-of: iot-demo
app.kubernetes.io/managed-by: {{ .Release.Service }}
helm.sh/chart: {{ .Chart.Name }}-{{ .Chart.Version }}
{{- end -}}

{{- define "iot-demo.image" -}}
{{ .root.Values.image.repositoryPrefix }}/{{ .name }}:{{ .root.Values.image.tag }}
{{- end -}}

{{/* New Relic .NET agent settings shared by every .NET service. Call with (dict "root" $ "appName" "...") */}}
{{- define "iot-demo.newrelicEnv" -}}
- name: NEW_RELIC_LICENSE_KEY
  valueFrom:
    secretKeyRef:
      name: {{ .root.Values.platform.newRelicSecret }}
      key: license-key
- name: NEW_RELIC_APP_NAME
  value: {{ .appName | quote }}
- name: NEW_RELIC_DISTRIBUTED_TRACING_ENABLED
  value: "true"
- name: NEW_RELIC_SPAN_EVENTS_ENABLED
  value: "true"
- name: NEW_RELIC_LABELS
  value: {{ .root.Values.newRelic.labels | quote }}
- name: NEW_RELIC_LOG_LEVEL
  value: {{ .root.Values.newRelic.logLevel | quote }}
# Logs in context: the app's console formatter (src/Shared/Logging) appends the NR-LINKING
# token and nri-bundle's Fluent Bit ships stdout. Agent forwarding stays off (it would
# duplicate logs). Agent decoration stays off because for Microsoft.Extensions.Logging it
# only adds a scope that the formatter doesn't use. Logging stays on for log metrics.
- name: NEW_RELIC_APPLICATION_LOGGING_ENABLED
  value: "true"
- name: NEW_RELIC_APPLICATION_LOGGING_FORWARDING_ENABLED
  value: "false"
- name: NEW_RELIC_APPLICATION_LOGGING_LOCAL_DECORATING_ENABLED
  value: "false"
# App log levels (see values.yaml `logging`).
- name: Logging__LogLevel__Default
  value: {{ .root.Values.logging.level | quote }}
- name: LOG_PER_MESSAGE_LEVEL
  value: {{ .root.Values.logging.perMessageLevel | quote }}
{{- end -}}

{{/* MSK connection env shared by the consumers, the topic Job and the toolbox. Call with $ */}}
{{- define "iot-demo.kafkaEnv" -}}
- name: KAFKA_BOOTSTRAP_SERVERS
  valueFrom:
    configMapKeyRef:
      name: {{ .Values.platform.configMap }}
      key: KAFKA_BOOTSTRAP_SERVERS
- name: KAFKA_USERNAME
  valueFrom:
    secretKeyRef:
      name: {{ .Values.platform.mskSecret }}
      key: username
- name: KAFKA_PASSWORD
  valueFrom:
    secretKeyRef:
      name: {{ .Values.platform.mskSecret }}
      key: password
{{- end -}}

{{/* Shell snippet: writes /tmp/client.properties for the Kafka CLI tools (SASL/SCRAM over TLS). */}}
{{- define "iot-demo.kafkaCliSetup" -}}
printf '%s\n' \
  'security.protocol=SASL_SSL' \
  'sasl.mechanism=SCRAM-SHA-512' \
  "sasl.jaas.config=org.apache.kafka.common.security.scram.ScramLoginModule required username=\"${KAFKA_USERNAME}\" password=\"${KAFKA_PASSWORD}\";" \
  > /tmp/client.properties
{{- end -}}
