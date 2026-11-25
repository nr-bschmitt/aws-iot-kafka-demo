# ---------------------------------------------------------------------------
# CloudWatch Metric Streams -> Kinesis Data Firehose -> New Relic.
# Only the namespaces in var.metric_stream_namespaces (AWS/Kafka, AWS/IoT) are
# streamed; an include filter drops every other namespace at the source.
# The AWS account is linked to New Relic in PUSH (Metric Streams) mode so that
# New Relic builds MSK / IoT entities from the streamed metrics.
# ---------------------------------------------------------------------------

resource "random_id" "metric_stream_bucket" {
  byte_length = 4
}

# --- S3 bucket for records Firehose fails to deliver -----------------------

resource "aws_s3_bucket" "metric_stream_failed" {
  bucket        = "${var.name}-metric-stream-failed-${random_id.metric_stream_bucket.hex}"
  force_destroy = true # demo: `make down` deletes the bucket even if not empty
}

resource "aws_s3_bucket_public_access_block" "metric_stream_failed" {
  bucket                  = aws_s3_bucket.metric_stream_failed.id
  block_public_acls       = true
  block_public_policy     = true
  ignore_public_acls      = true
  restrict_public_buckets = true
}

resource "aws_s3_bucket_lifecycle_configuration" "metric_stream_failed" {
  bucket = aws_s3_bucket.metric_stream_failed.id

  rule {
    id     = "expire-failed-deliveries"
    status = "Enabled"

    filter {}

    expiration {
      days = 7
    }
  }
}

# --- Firehose ----------------------------------------------------------------

data "aws_iam_policy_document" "firehose_assume" {
  statement {
    actions = ["sts:AssumeRole"]
    principals {
      type        = "Service"
      identifiers = ["firehose.amazonaws.com"]
    }
  }
}

resource "aws_iam_role" "metric_stream_firehose" {
  name_prefix        = "${var.name}-ms-firehose-"
  assume_role_policy = data.aws_iam_policy_document.firehose_assume.json
}

data "aws_iam_policy_document" "metric_stream_firehose" {
  statement {
    actions = [
      "s3:AbortMultipartUpload",
      "s3:GetBucketLocation",
      "s3:GetObject",
      "s3:ListBucket",
      "s3:ListBucketMultipartUploads",
      "s3:PutObject",
    ]
    resources = [
      aws_s3_bucket.metric_stream_failed.arn,
      "${aws_s3_bucket.metric_stream_failed.arn}/*",
    ]
  }
}

resource "aws_iam_role_policy" "metric_stream_firehose" {
  name   = "s3-failed-delivery-backup"
  role   = aws_iam_role.metric_stream_firehose.id
  policy = data.aws_iam_policy_document.metric_stream_firehose.json
}

resource "aws_kinesis_firehose_delivery_stream" "metric_stream" {
  name        = "${var.name}-nr-metric-stream"
  destination = "http_endpoint"

  http_endpoint_configuration {
    name               = "New Relic"
    url                = var.new_relic_metric_stream_endpoint
    access_key         = var.new_relic_license_key
    role_arn           = aws_iam_role.metric_stream_firehose.arn
    buffering_size     = 1
    buffering_interval = 60
    retry_duration     = 60
    s3_backup_mode     = "FailedDataOnly"

    request_configuration {
      content_encoding = "GZIP"
    }

    s3_configuration {
      role_arn           = aws_iam_role.metric_stream_firehose.arn
      bucket_arn         = aws_s3_bucket.metric_stream_failed.arn
      compression_format = "GZIP"
    }
  }

  depends_on = [aws_iam_role_policy.metric_stream_firehose]
}

# --- Metric stream -----------------------------------------------------------

data "aws_iam_policy_document" "metric_stream_assume" {
  statement {
    actions = ["sts:AssumeRole"]
    principals {
      type        = "Service"
      identifiers = ["streams.metrics.cloudwatch.amazonaws.com"]
    }
  }
}

resource "aws_iam_role" "metric_stream" {
  name_prefix        = "${var.name}-metric-stream-"
  assume_role_policy = data.aws_iam_policy_document.metric_stream_assume.json
}

data "aws_iam_policy_document" "metric_stream" {
  statement {
    actions   = ["firehose:PutRecord", "firehose:PutRecordBatch"]
    resources = [aws_kinesis_firehose_delivery_stream.metric_stream.arn]
  }
}

resource "aws_iam_role_policy" "metric_stream" {
  name   = "firehose-put"
  role   = aws_iam_role.metric_stream.id
  policy = data.aws_iam_policy_document.metric_stream.json
}

resource "aws_cloudwatch_metric_stream" "newrelic" {
  name          = "${var.name}-nr"
  role_arn      = aws_iam_role.metric_stream.arn
  firehose_arn  = aws_kinesis_firehose_delivery_stream.metric_stream.arn
  output_format = "opentelemetry0.7"

  dynamic "include_filter" {
    for_each = toset(var.metric_stream_namespaces)
    content {
      namespace = include_filter.value
    }
  }

  depends_on = [aws_iam_role_policy.metric_stream]
}

# --- New Relic account link (PUSH / Metric Streams mode) ---------------------
# New Relic's AWS account (754728514883) assumes this read-only role to fetch
# resource metadata and tags; the external ID is the New Relic account ID.

data "aws_iam_policy_document" "newrelic_assume" {
  statement {
    actions = ["sts:AssumeRole"]
    principals {
      type        = "AWS"
      identifiers = ["arn:aws:iam::754728514883:root"]
    }
    condition {
      test     = "StringEquals"
      variable = "sts:ExternalId"
      values   = [tostring(var.new_relic_account_id)]
    }
  }
}

resource "aws_iam_role" "newrelic_integration" {
  name_prefix        = "${var.name}-nr-integ-"
  assume_role_policy = data.aws_iam_policy_document.newrelic_assume.json
}

resource "aws_iam_role_policy_attachment" "newrelic_integration" {
  role       = aws_iam_role.newrelic_integration.name
  policy_arn = "arn:aws:iam::aws:policy/ReadOnlyAccess"
}

# IAM is eventually consistent; New Relic validates the role on link.
resource "time_sleep" "newrelic_role_propagation" {
  create_duration = "20s"
  depends_on      = [aws_iam_role_policy_attachment.newrelic_integration]
}

resource "newrelic_cloud_aws_link_account" "this" {
  account_id             = var.new_relic_account_id
  arn                    = aws_iam_role.newrelic_integration.arn
  metric_collection_mode = "PUSH"
  name                   = var.name

  depends_on = [time_sleep.newrelic_role_propagation]
}
