# Copy to terraform.tfvars (git-ignored) or export TF_VAR_* instead.
# new_relic_license_key = "<40-char INGEST - LICENSE key ending in NRAL>"
region = "us-east-1"
name   = "nr-iot-dt-demo"
# new_relic_account_id = 1234567 # or NEW_RELIC_ACCOUNT_ID env; account the AWS metric stream is linked to
# new_relic_api_key  = supply via TF_VAR_new_relic_api_key (USER key, NRAK-...)
# msk_enhanced_monitoring = "PER_TOPIC_PER_PARTITION" # DEFAULT | PER_BROKER | PER_TOPIC_PER_BROKER | PER_TOPIC_PER_PARTITION
