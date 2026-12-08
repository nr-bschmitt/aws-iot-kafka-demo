# ---------------------------------------------------------------------------
# Amazon MSK (provisioned) with SASL/SCRAM-SHA-512.
# IoT Core's Kafka rule action does not support MSK IAM auth, so SCRAM is the
# one credential shared by IoT Core, the .NET consumers and Kafka Connect.
# ---------------------------------------------------------------------------

resource "aws_security_group" "msk" {
  name_prefix = "${var.name}-msk-"
  description = "MSK brokers: SASL/SCRAM TLS listener reachable from inside the VPC"
  vpc_id      = module.vpc.vpc_id

  ingress {
    description = "SASL_SSL (SCRAM) from VPC - EKS pods and IoT Core rule ENIs"
    from_port   = 9096
    to_port     = 9096
    protocol    = "tcp"
    cidr_blocks = [var.vpc_cidr]
  }

  egress {
    from_port   = 0
    to_port     = 0
    protocol    = "-1"
    cidr_blocks = ["0.0.0.0/0"]
  }

  lifecycle {
    create_before_destroy = true
  }
}

resource "aws_msk_configuration" "this" {
  name           = "${var.name}-config"
  kafka_versions = [var.kafka_version]

  # Topics are created explicitly by the Helm pre-install Job.
  server_properties = <<-PROPS
    auto.create.topics.enable=false
    default.replication.factor=2
    min.insync.replicas=1
    num.partitions=3
    allow.everyone.if.no.acl.found=true
  PROPS

  lifecycle {
    create_before_destroy = true
  }
}

resource "aws_msk_cluster" "this" {
  cluster_name           = var.name
  kafka_version          = var.kafka_version
  number_of_broker_nodes = length(local.azs)
  enhanced_monitoring    = var.msk_enhanced_monitoring

  broker_node_group_info {
    instance_type   = var.msk_instance_type
    client_subnets  = module.vpc.private_subnets
    security_groups = [aws_security_group.msk.id]

    storage_info {
      ebs_storage_info {
        volume_size = 20
      }
    }
  }

  configuration_info {
    arn      = aws_msk_configuration.this.arn
    revision = aws_msk_configuration.this.latest_revision
  }

  client_authentication {
    sasl {
      scram = true
    }
  }

  encryption_info {
    encryption_in_transit {
      client_broker = "TLS"
      in_cluster    = true
    }
  }
}

# --- SCRAM credentials -------------------------------------------------------
# MSK requires a customer-managed KMS key and a secret name starting with AmazonMSK_.

resource "aws_kms_key" "msk_scram" {
  description             = "${var.name} MSK SCRAM secret"
  deletion_window_in_days = 7
  enable_key_rotation     = true
}

resource "random_password" "msk" {
  length  = 32
  special = false
}

resource "aws_secretsmanager_secret" "msk_scram" {
  name                    = "AmazonMSK_${var.name}"
  kms_key_id              = aws_kms_key.msk_scram.key_id
  recovery_window_in_days = 0 # demo: allow immediate re-create after destroy
}

resource "aws_secretsmanager_secret_version" "msk_scram" {
  secret_id = aws_secretsmanager_secret.msk_scram.id
  secret_string = jsonencode({
    username = var.msk_username
    password = random_password.msk.result
  })
}

resource "aws_msk_scram_secret_association" "this" {
  cluster_arn     = aws_msk_cluster.this.arn
  secret_arn_list = [aws_secretsmanager_secret.msk_scram.arn]

  depends_on = [aws_secretsmanager_secret_version.msk_scram]
}

# MSK must be allowed to read the secret.
data "aws_iam_policy_document" "msk_scram_secret" {
  statement {
    sid       = "AWSKafkaResourcePolicy"
    effect    = "Allow"
    actions   = ["secretsmanager:getSecretValue"]
    resources = [aws_secretsmanager_secret.msk_scram.arn]

    principals {
      type        = "Service"
      identifiers = ["kafka.amazonaws.com"]
    }
  }
}

resource "aws_secretsmanager_secret_policy" "msk_scram" {
  secret_arn = aws_secretsmanager_secret.msk_scram.arn
  policy     = data.aws_iam_policy_document.msk_scram_secret.json
}
