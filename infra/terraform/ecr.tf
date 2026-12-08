locals {
  images = ["device-simulator", "ingest-consumer", "cdc-consumer", "opensearch-indexer", "kafka-connect"]
}

resource "aws_ecr_repository" "this" {
  for_each = toset(local.images)

  name                 = "${var.name}/${each.key}"
  image_tag_mutability = "MUTABLE"
  force_delete         = true # demo: allow `terraform destroy` with images present

  image_scanning_configuration {
    scan_on_push = true
  }
}
