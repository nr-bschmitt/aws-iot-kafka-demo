# ---------------------------------------------------------------------------
# AWS IoT Core: device identity, policy, and a topic rule that forwards
# telemetry into MSK, carrying the New Relic / W3C trace context as Kafka headers.
# ---------------------------------------------------------------------------

data "aws_iot_endpoint" "ats" {
  endpoint_type = "iot:Data-ATS"
}

resource "aws_iot_thing" "simulator" {
  name = "${var.name}-simulator"
}

# AWS-generated key pair + certificate (no CSR). The private key is only
# available at creation time and goes straight into a Kubernetes Secret.
resource "aws_iot_certificate" "simulator" {
  active = true
}

resource "aws_iot_thing_principal_attachment" "simulator" {
  thing     = aws_iot_thing.simulator.name
  principal = aws_iot_certificate.simulator.arn
}

data "aws_iam_policy_document" "iot_device" {
  statement {
    actions   = ["iot:Connect"]
    resources = ["arn:aws:iot:${var.region}:${data.aws_caller_identity.current.account_id}:client/sim-*"]
  }

  statement {
    actions   = ["iot:Publish"]
    resources = ["arn:aws:iot:${var.region}:${data.aws_caller_identity.current.account_id}:topic/devices/*/telemetry"]
  }
}

resource "aws_iot_policy" "simulator" {
  name   = "${var.name}-simulator"
  policy = data.aws_iam_policy_document.iot_device.json
}

resource "aws_iot_policy_attachment" "simulator" {
  policy = aws_iot_policy.simulator.name
  target = aws_iot_certificate.simulator.arn
}

# --- Role assumed by the IoT rules engine -----------------------------------

data "aws_iam_policy_document" "iot_assume" {
  statement {
    actions = ["sts:AssumeRole"]
    principals {
      type        = "Service"
      identifiers = ["iot.amazonaws.com"]
    }
  }
}

resource "aws_iam_role" "iot_rule" {
  name_prefix        = "${var.name}-iot-rule-"
  assume_role_policy = data.aws_iam_policy_document.iot_assume.json
}

resource "aws_cloudwatch_log_group" "iot_rule_errors" {
  name              = "/aws/iot/${var.name}/rule-errors"
  retention_in_days = 7
}

data "aws_iam_policy_document" "iot_rule" {
  # VPC topic rule destination: IoT creates ENIs in our private subnets.
  statement {
    sid = "VpcDestinationEni"
    actions = [
      "ec2:CreateNetworkInterface",
      "ec2:DescribeNetworkInterfaces",
      "ec2:CreateNetworkInterfacePermission",
      "ec2:DeleteNetworkInterface",
      "ec2:DescribeSubnets",
      "ec2:DescribeVpcs",
      "ec2:DescribeVpcAttribute",
      "ec2:DescribeSecurityGroups",
    ]
    resources = ["*"]
  }

  # get_secret() in the Kafka action's client properties.
  statement {
    sid       = "ReadScramSecret"
    actions   = ["secretsmanager:GetSecretValue", "secretsmanager:DescribeSecret"]
    resources = [aws_secretsmanager_secret.msk_scram.arn]
  }

  statement {
    sid       = "DecryptScramSecret"
    actions   = ["kms:Decrypt"]
    resources = [aws_kms_key.msk_scram.arn]
  }

  statement {
    sid       = "ErrorActionLogs"
    actions   = ["logs:CreateLogStream", "logs:PutLogEvents", "logs:DescribeLogStreams"]
    resources = ["${aws_cloudwatch_log_group.iot_rule_errors.arn}:*"]
  }
}

resource "aws_iam_role_policy" "iot_rule" {
  role   = aws_iam_role.iot_rule.id
  policy = data.aws_iam_policy_document.iot_rule.json
}

# --- VPC destination (IoT -> private MSK brokers) ---------------------------

resource "aws_security_group" "iot_destination" {
  name_prefix = "${var.name}-iot-dest-"
  description = "ENIs created by the IoT Core VPC rule destination"
  vpc_id      = module.vpc.vpc_id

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

resource "aws_iot_topic_rule_destination" "msk" {
  vpc_configuration {
    role_arn        = aws_iam_role.iot_rule.arn
    security_groups = [aws_security_group.iot_destination.id]
    subnet_ids      = module.vpc.private_subnets
    vpc_id          = module.vpc.vpc_id
  }

  depends_on = [aws_iam_role_policy.iot_rule]
}

# --- The rule ----------------------------------------------------------------
#
# The device puts its New Relic trace context in TWO places:
#   1. MQTT 5 user properties (newrelic / traceparent / tracestate) - the
#      "protocol-native" carrier, visible in the IoT Core MQTT test client.
#   2. A `nrTrace` object in the JSON payload.
# The Kafka headers below are filled from (2) with substitution templates,
# which works the same way on every IoT SQL version. To use the user
# properties instead, swap the template for
#   $${get(get_user_property('traceparent'), 0)}
# (get_user_property returns an array).
#
# NOTE: `$${...}` is the Terraform escape for a literal `${...}` IoT template.

locals {
  scram_secret_name = aws_secretsmanager_secret.msk_scram.name
  get_secret_user   = "$${get_secret('${local.scram_secret_name}', 'SecretString', 'username', '${aws_iam_role.iot_rule.arn}')}"
  get_secret_pass   = "$${get_secret('${local.scram_secret_name}', 'SecretString', 'password', '${aws_iam_role.iot_rule.arn}')}"
}

resource "aws_iot_topic_rule" "telemetry_to_msk" {
  name        = replace("${var.name}_telemetry_to_msk", "-", "_")
  description = "Forward device telemetry to MSK, propagating New Relic distributed tracing headers"
  enabled     = true
  sql_version = "2016-03-23"
  sql         = "SELECT *, timestamp() AS iotReceivedTs, topic(2) AS mqttDeviceId FROM '${var.iot_topic_filter}'"

  kafka {
    destination_arn = aws_iot_topic_rule_destination.msk.arn
    topic           = var.raw_topic
    key             = "$${topic(2)}"

    client_properties = {
      "bootstrap.servers"   = aws_msk_cluster.this.bootstrap_brokers_sasl_scram
      "security.protocol"   = "SASL_SSL"
      "sasl.mechanism"      = "SCRAM-SHA-512"
      "sasl.scram.username" = local.get_secret_user
      "sasl.scram.password" = local.get_secret_pass
      "acks"                = "1"
    }

    header {
      key   = "traceparent"
      value = "$${nrTrace.traceparent}"
    }
    header {
      key   = "tracestate"
      value = "$${nrTrace.tracestate}"
    }
    header {
      key   = "newrelic"
      value = "$${nrTrace.newrelic}"
    }
    header {
      key   = "iot.rule"
      value = replace("${var.name}_telemetry_to_msk", "-", "_")
    }
  }

  error_action {
    cloudwatch_logs {
      log_group_name = aws_cloudwatch_log_group.iot_rule_errors.name
      role_arn       = aws_iam_role.iot_rule.arn
    }
  }

  depends_on = [aws_msk_scram_secret_association.this]
}
