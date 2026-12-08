variable "name" {
  description = "Name prefix for every resource (EKS cluster, MSK cluster, IoT thing, ...)."
  type        = string
  default     = "nr-iot-dt-demo"
}

variable "region" {
  description = "AWS region."
  type        = string
  default     = "us-east-1"
}

variable "new_relic_license_key" {
  description = "New Relic INGEST - LICENSE key (US datacenter). Supply via TF_VAR_new_relic_license_key."
  type        = string
  sensitive   = true
}

variable "vpc_cidr" {
  type    = string
  default = "10.42.0.0/16"
}

variable "eks_version" {
  type    = string
  default = "1.34"
}

variable "node_instance_type" {
  type    = string
  default = "t3.large"
}

variable "node_count" {
  type    = number
  default = 3
}

variable "kafka_version" {
  description = "MSK Kafka version."
  type        = string
  default     = "3.9.x"
}

variable "msk_instance_type" {
  type    = string
  default = "kafka.t3.small"
}

variable "msk_username" {
  description = "SASL/SCRAM username shared by IoT Core, the .NET consumers and Kafka Connect."
  type        = string
  default     = "iotdemo"
}

variable "k8s_namespace" {
  type    = string
  default = "iot-demo"
}

variable "raw_topic" {
  description = "Kafka topic that the IoT Core rule writes device telemetry to."
  type        = string
  default     = "iot.telemetry.raw"
}

variable "iot_topic_filter" {
  description = "MQTT topic filter the IoT rule selects from."
  type        = string
  default     = "devices/+/telemetry"
}

variable "msk_enhanced_monitoring" {
  description = "MSK CloudWatch metric level: DEFAULT, PER_BROKER, PER_TOPIC_PER_BROKER or PER_TOPIC_PER_PARTITION. Higher levels add per-topic and per-partition AWS/Kafka metrics, which the metric stream forwards to New Relic."
  type        = string
  default     = "PER_TOPIC_PER_PARTITION"

  validation {
    condition     = contains(["DEFAULT", "PER_BROKER", "PER_TOPIC_PER_BROKER", "PER_TOPIC_PER_PARTITION"], var.msk_enhanced_monitoring)
    error_message = "msk_enhanced_monitoring must be DEFAULT, PER_BROKER, PER_TOPIC_PER_BROKER or PER_TOPIC_PER_PARTITION."
  }
}

# --- AWS Metric Streams -> New Relic (metric-streams.tf) ----------------------

variable "new_relic_account_id" {
  description = "New Relic account ID the AWS account is linked to and metrics are sent to."
  type        = number
}

variable "new_relic_api_key" {
  description = "New Relic USER API key (NRAK-...), used to link the AWS account. Supply via TF_VAR_new_relic_api_key."
  type        = string
  sensitive   = true
}

variable "metric_stream_namespaces" {
  description = "CloudWatch namespaces streamed to New Relic. Everything else is excluded."
  type        = list(string)
  default     = ["AWS/Kafka", "AWS/IoT"]
}

variable "new_relic_metric_stream_endpoint" {
  description = "New Relic Firehose endpoint. US: https://aws-api.newrelic.com/cloudwatch-metrics/v1, EU: https://aws-api.eu01.nr-data.net/cloudwatch-metrics/v1."
  type        = string
  default     = "https://aws-api.newrelic.com/cloudwatch-metrics/v1"
}
