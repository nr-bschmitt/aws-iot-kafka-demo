# Kafka / consumer-lag dashboard. The same JSON can also be imported by hand
# (Dashboards -> Import); Terraform just swaps the hardcoded account ID for yours.
resource "newrelic_one_dashboard_json" "kafka" {
  json = replace(
    file("${path.module}/../../deploy/newrelic/kafka-dashboard.json"),
    "1234567",
    tostring(var.new_relic_account_id),
  )
}

output "kafka_dashboard_url" {
  description = "Permalink to the MSK Kafka - IoT demo dashboard in New Relic."
  value       = newrelic_one_dashboard_json.kafka.permalink
}
