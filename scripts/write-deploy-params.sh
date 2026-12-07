#!/usr/bin/env bash
# Writes the non-secret Bicep parameters of a deployment as an ARM parameters file, from environment
# variables, so no parameters file with identifying values has to be committed.
#
# Required: ENVIRONMENT_NAME, SQL_ADMIN_OBJECT_ID, SQL_ADMIN_LOGIN, CLOUDFLARED_IMAGE_DIGEST
# Optional, each written only when set, so an environment that leaves one unset keeps the Bicep default:
#   SQL_ADMIN_PRINCIPAL_TYPE         User or Group
#   SQL_DATABASE_SKU                 one of the tiers main.bicep allows
#   ENABLE_DEFENDER_FOR_STORAGE      true or false, written as a JSON boolean
#   ADDITIONAL_TRUSTED_PROXY_CIDRS   a JSON array of CIDR strings
#   ALERT_EMAIL                      an address; a secret in the workflow so it stays out of public logs
#
# Every value is checked before the file is written, and an error names the variable, never its value,
# because some of them are masked secrets. The file is created private (umask 077).
#
# usage: write-deploy-params.sh <output path>
# Exit:  0 written, 1 a value is missing or invalid, 64 bad usage
set -euo pipefail

if [[ $# -ne 1 ]]; then
  echo "usage: $0 <output path>" >&2
  exit 64
fi
output="$1"

problems=0
bad() {
  echo "write-deploy-params: $1" >&2
  problems=1
}

for name in ENVIRONMENT_NAME SQL_ADMIN_OBJECT_ID SQL_ADMIN_LOGIN CLOUDFLARED_IMAGE_DIGEST; do
  [[ -n "${!name:-}" ]] || bad "${name} is required"
done
environment_name="${ENVIRONMENT_NAME:-}"
if [[ -n "$environment_name" && ! "$environment_name" =~ ^[a-z0-9]{2,8}$ ]]; then
  bad "ENVIRONMENT_NAME must be 2 to 8 lowercase letters or digits"
fi
digest="${CLOUDFLARED_IMAGE_DIGEST:-}"
if [[ -n "$digest" && ! "$digest" =~ ^sha256:[0-9a-f]{64}$ ]]; then
  bad "CLOUDFLARED_IMAGE_DIGEST must look like sha256:<64 hex characters>"
fi

principal_type="${SQL_ADMIN_PRINCIPAL_TYPE:-}"
if [[ -n "$principal_type" && "$principal_type" != User && "$principal_type" != Group ]]; then
  bad "SQL_ADMIN_PRINCIPAL_TYPE must be User or Group"
fi

sku="${SQL_DATABASE_SKU:-}"
case "$sku" in
  "" | Basic | S0 | S1 | S2 | S3 | S4 | S6 | S7 | S9 | S12) ;;
  *) bad "SQL_DATABASE_SKU must be one of Basic, S0, S1, S2, S3, S4, S6, S7, S9, S12" ;;
esac

defender="${ENABLE_DEFENDER_FOR_STORAGE:-}"
if [[ -n "$defender" && "$defender" != true && "$defender" != false ]]; then
  bad "ENABLE_DEFENDER_FOR_STORAGE must be true or false"
fi

cidrs="${ADDITIONAL_TRUSTED_PROXY_CIDRS:-}"
if [[ -n "$cidrs" ]]; then
  if ! jq -e 'type == "array" and all(.[]; type == "string" and test("^[0-9A-Fa-f:.]+/[0-9]{1,3}$"))' <<< "$cidrs" > /dev/null 2>&1; then
    bad "ADDITIONAL_TRUSTED_PROXY_CIDRS must be a JSON array of CIDR strings like [\"10.0.0.0/24\"]"
    cidrs=""
  fi
fi

email="${ALERT_EMAIL:-}"
if [[ -n "$email" && ! "$email" =~ ^[^[:space:]@]+@[^[:space:]@]+\.[^[:space:]@]+$ ]]; then
  bad "ALERT_EMAIL must be an email address"
fi

[[ "$problems" -eq 0 ]] || exit 1

umask 077
# Optional values are passed as strings and typed in jq, so a value never reaches the program text.
jq -n \
  --arg environment_name "$environment_name" \
  --arg sql_admin_object_id "$SQL_ADMIN_OBJECT_ID" \
  --arg sql_admin_login "$SQL_ADMIN_LOGIN" \
  --arg cloudflared_image_digest "$digest" \
  --arg principal_type "$principal_type" \
  --arg sku "$sku" \
  --arg defender "$defender" \
  --arg cidrs "$cidrs" \
  --arg email "$email" \
  '{"$schema":"https://schema.management.azure.com/schemas/2015-01-01/deploymentParameters.json#",
    contentVersion:"1.0.0.0",
    parameters:(
      {
        environmentName:{value:$environment_name},
        sqlAdminObjectId:{value:$sql_admin_object_id},
        sqlAdminLogin:{value:$sql_admin_login},
        cloudflaredImageDigest:{value:$cloudflared_image_digest}
      }
      + (if $principal_type != "" then {sqlAdminPrincipalType:{value:$principal_type}} else {} end)
      + (if $sku != "" then {sqlDatabaseSku:{value:$sku}} else {} end)
      + (if $defender != "" then {enableDefenderForStorage:{value:($defender == "true")}} else {} end)
      + (if $cidrs != "" then {additionalTrustedProxyCidrs:{value:($cidrs | fromjson)}} else {} end)
      + (if $email != "" then {alertEmail:{value:$email}} else {} end)
    )}' > "$output"
