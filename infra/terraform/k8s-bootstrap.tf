# ---------------------------------------------------------------------------
# Kubernetes bootstrap: namespace, default gp3 StorageClass, and the secrets /
# config the workloads need. Terraform is the single source of truth for every
# generated credential; Helm only references these objects by name.
# ---------------------------------------------------------------------------

resource "kubernetes_namespace_v1" "demo" {
  metadata {
    name = var.k8s_namespace
  }

  depends_on = [module.eks]
}

# New EKS clusters have no default StorageClass; Postgres needs one.
resource "kubernetes_storage_class_v1" "gp3" {
  metadata {
    name = "gp3"
    annotations = {
      "storageclass.kubernetes.io/is-default-class" = "true"
    }
  }

  storage_provisioner    = "ebs.csi.aws.com"
  reclaim_policy         = "Delete"
  volume_binding_mode    = "WaitForFirstConsumer"
  allow_volume_expansion = true

  parameters = {
    type      = "gp3"
    encrypted = "true"
  }

  depends_on = [module.eks]
}

resource "random_password" "postgres" {
  length  = 24
  special = false
}

resource "kubernetes_secret_v1" "newrelic" {
  metadata {
    name      = "newrelic-license"
    namespace = kubernetes_namespace_v1.demo.metadata[0].name
  }
  data = {
    "license-key" = var.new_relic_license_key
  }
}

resource "kubernetes_secret_v1" "msk_scram" {
  metadata {
    name      = "msk-scram"
    namespace = kubernetes_namespace_v1.demo.metadata[0].name
  }
  data = {
    username = var.msk_username
    password = random_password.msk.result
  }
}

resource "kubernetes_secret_v1" "postgres" {
  metadata {
    name      = "postgres-credentials"
    namespace = kubernetes_namespace_v1.demo.metadata[0].name
  }
  data = {
    username = "demo"
    password = random_password.postgres.result
    database = "telemetry"
  }
}

resource "kubernetes_secret_v1" "iot_cert" {
  metadata {
    name      = "iot-device-cert"
    namespace = kubernetes_namespace_v1.demo.metadata[0].name
  }
  data = {
    "cert.pem"    = aws_iot_certificate.simulator.certificate_pem
    "private.key" = aws_iot_certificate.simulator.private_key
  }
}

resource "kubernetes_config_map_v1" "platform" {
  metadata {
    name      = "platform-config"
    namespace = kubernetes_namespace_v1.demo.metadata[0].name
  }
  data = {
    AWS_REGION              = var.region
    IOT_ENDPOINT            = data.aws_iot_endpoint.ats.endpoint_address
    KAFKA_BOOTSTRAP_SERVERS = aws_msk_cluster.this.bootstrap_brokers_sasl_scram
    RAW_TOPIC               = var.raw_topic
    CLUSTER_NAME            = module.eks.cluster_name
  }
}
