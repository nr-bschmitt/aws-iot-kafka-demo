output "region" {
  value = var.region
}

output "cluster_name" {
  value = module.eks.cluster_name
}

output "namespace" {
  value = var.k8s_namespace
}

output "ecr_registry" {
  description = "Registry host for docker login / image prefixes."
  value       = "${data.aws_caller_identity.current.account_id}.dkr.ecr.${var.region}.amazonaws.com"
}

output "ecr_repository_prefix" {
  description = "Image name prefix: <registry>/<prefix>/<image>."
  value       = "${data.aws_caller_identity.current.account_id}.dkr.ecr.${var.region}.amazonaws.com/${var.name}"
}

output "msk_bootstrap_brokers_sasl_scram" {
  value = aws_msk_cluster.this.bootstrap_brokers_sasl_scram
}

output "msk_username" {
  value = var.msk_username
}

output "iot_endpoint" {
  value = data.aws_iot_endpoint.ats.endpoint_address
}

output "iot_rule_error_log_group" {
  value = aws_cloudwatch_log_group.iot_rule_errors.name
}

output "configure_kubectl" {
  value = "aws eks update-kubeconfig --region ${var.region} --name ${module.eks.cluster_name}"
}

output "metric_stream_name" {
  value = aws_cloudwatch_metric_stream.newrelic.name
}

output "metric_stream_firehose_name" {
  value = aws_kinesis_firehose_delivery_stream.metric_stream.name
}

output "newrelic_aws_link_id" {
  value = newrelic_cloud_aws_link_account.this.id
}
