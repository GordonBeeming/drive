#!/usr/bin/env bash
# shellcheck source=lib.sh
# shellcheck source-path=SCRIPTDIR
set -uo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$here/lib.sh"
script="$here/../write-deploy-params.sh"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
digest="sha256:$(printf 'c%.0s' {1..64})"

# Every variable the script reads is cleared first, so nothing leaks in from the shell running the tests.
params() { # env assignments...; sets $out, $code and $file
  file="$work/params.json"
  rm -f "$file"
  out="$(env -u ENVIRONMENT_NAME -u SQL_ADMIN_OBJECT_ID -u SQL_ADMIN_LOGIN -u CLOUDFLARED_IMAGE_DIGEST \
    -u SQL_ADMIN_PRINCIPAL_TYPE -u SQL_DATABASE_SKU -u ENABLE_DEFENDER_FOR_STORAGE \
    -u ADDITIONAL_TRUSTED_PROXY_CIDRS -u ALERT_EMAIL "$@" bash "$script" "$file" 2>&1)"
  code=$?
}
required=(ENVIRONMENT_NAME=dev SQL_ADMIN_OBJECT_ID=obj-1 SQL_ADMIN_LOGIN=admin@example.test "CLOUDFLARED_IMAGE_DIGEST=$digest")
value_of() { jq -c ".parameters.$1.value" "$file"; }
keys() { jq -r '.parameters | keys | join(",")' "$file"; }

params "${required[@]}"
assert_eq "required only: exit 0" 0 "$code"
assert_eq "required only: just the four parameters" "cloudflaredImageDigest,environmentName,sqlAdminLogin,sqlAdminObjectId" "$(keys)"
assert_eq "required only: environmentName" '"dev"' "$(value_of environmentName)"
assert_eq "required only: sqlAdminObjectId" '"obj-1"' "$(value_of sqlAdminObjectId)"
assert_eq "required only: sqlAdminLogin" '"admin@example.test"' "$(value_of sqlAdminLogin)"
assert_eq "required only: cloudflaredImageDigest" "\"$digest\"" "$(value_of cloudflaredImageDigest)"
assert_eq "required only: the schema is the deployment parameters schema" "https://schema.management.azure.com/schemas/2015-01-01/deploymentParameters.json#" "$(jq -r '."$schema"' "$file")"
assert_eq "required only: file mode is private" "600" "$(stat -c %a "$file" 2> /dev/null || stat -f %Lp "$file")"

# Set but empty is the same as unset: GitHub hands an unset variable to the step as an empty string.
params "${required[@]}" SQL_ADMIN_PRINCIPAL_TYPE= SQL_DATABASE_SKU= ENABLE_DEFENDER_FOR_STORAGE= ADDITIONAL_TRUSTED_PROXY_CIDRS= ALERT_EMAIL=
assert_eq "empty optionals: left out" "cloudflaredImageDigest,environmentName,sqlAdminLogin,sqlAdminObjectId" "$(keys)"

params "${required[@]}" SQL_ADMIN_PRINCIPAL_TYPE=Group
assert_eq "principal type Group: exit 0" 0 "$code"
assert_eq "principal type Group: written" '"Group"' "$(value_of sqlAdminPrincipalType)"
params "${required[@]}" SQL_ADMIN_PRINCIPAL_TYPE=User
assert_eq "principal type User: written" '"User"' "$(value_of sqlAdminPrincipalType)"
for bad in Application user Admin 'User '; do
  params "${required[@]}" "SQL_ADMIN_PRINCIPAL_TYPE=$bad"
  assert_eq "principal type '$bad': refused" 1 "$code"
  assert_eq "principal type '$bad': no file written" "no" "$([[ -e "$file" ]] && echo yes || echo no)"
done

for sku in Basic S0 S1 S2 S12; do
  params "${required[@]}" "SQL_DATABASE_SKU=$sku"
  assert_eq "sku $sku: written" "\"$sku\"" "$(value_of sqlDatabaseSku)"
done
for bad in S5 premium P1 s1 'S1;x'; do
  params "${required[@]}" "SQL_DATABASE_SKU=$bad"
  assert_eq "sku '$bad': refused" 1 "$code"
done

params "${required[@]}" ENABLE_DEFENDER_FOR_STORAGE=true
assert_eq "defender true: a JSON boolean" "true" "$(value_of enableDefenderForStorage)"
params "${required[@]}" ENABLE_DEFENDER_FOR_STORAGE=false
assert_eq "defender false: a JSON boolean" "false" "$(value_of enableDefenderForStorage)"
for bad in True 1 yes '"true"'; do
  params "${required[@]}" "ENABLE_DEFENDER_FOR_STORAGE=$bad"
  assert_eq "defender '$bad': refused" 1 "$code"
done

params "${required[@]}" 'ADDITIONAL_TRUSTED_PROXY_CIDRS=["10.0.0.0/24","fd00::/8"]'
assert_eq "cidrs: written as an array" '["10.0.0.0/24","fd00::/8"]' "$(value_of additionalTrustedProxyCidrs)"
params "${required[@]}" 'ADDITIONAL_TRUSTED_PROXY_CIDRS=[]'
assert_eq "cidrs: an empty array is a value, not unset" "[]" "$(value_of additionalTrustedProxyCidrs)"
for bad in '10.0.0.0/24' '"10.0.0.0/24"' '{"a":1}' '[1,2]' '["not a cidr"]' '["10.0.0.0"]' '[["10.0.0.0/24"]]' '[' 'null'; do
  params "${required[@]}" "ADDITIONAL_TRUSTED_PROXY_CIDRS=$bad"
  assert_eq "cidrs '$bad': refused" 1 "$code"
  assert_contains "cidrs '$bad': says which variable" "$out" "ADDITIONAL_TRUSTED_PROXY_CIDRS"
done

params "${required[@]}" ALERT_EMAIL=ops@example.test
assert_eq "alert email: written" '"ops@example.test"' "$(value_of alertEmail)"
for bad in plain 'a@b' '@example.test' 'two words@example.test' 'a@@example.test'; do
  params "${required[@]}" "ALERT_EMAIL=$bad"
  assert_eq "alert email '$bad': refused" 1 "$code"
  assert_not_contains "alert email '$bad': the value is not echoed" "$out" "$bad"
done

params "${required[@]}" SQL_ADMIN_PRINCIPAL_TYPE=Group SQL_DATABASE_SKU=S2 ENABLE_DEFENDER_FOR_STORAGE=true \
  'ADDITIONAL_TRUSTED_PROXY_CIDRS=["10.1.0.0/16"]' ALERT_EMAIL=ops@example.test
assert_eq "everything set: all nine parameters" "additionalTrustedProxyCidrs,alertEmail,cloudflaredImageDigest,enableDefenderForStorage,environmentName,sqlAdminLogin,sqlAdminObjectId,sqlAdminPrincipalType,sqlDatabaseSku" "$(keys)"

# Required values.
for name in ENVIRONMENT_NAME SQL_ADMIN_OBJECT_ID SQL_ADMIN_LOGIN CLOUDFLARED_IMAGE_DIGEST; do
  rest=()
  for pair in "${required[@]}"; do [[ "${pair%%=*}" == "$name" ]] || rest+=("$pair"); done
  params "${rest[@]}"
  assert_eq "missing $name: refused" 1 "$code"
  assert_contains "missing $name: named" "$out" "$name is required"
  params "${rest[@]}" "$name="
  assert_eq "empty $name: refused" 1 "$code"
done
params "${required[@]}" CLOUDFLARED_IMAGE_DIGEST=latest
assert_eq "tag instead of a digest: refused" 1 "$code"
params "${required[@]}" "CLOUDFLARED_IMAGE_DIGEST=sha256:abc"
assert_eq "short digest: refused" 1 "$code"
for bad in Dev DEV d dev-1 toolongname1 'dev x'; do
  params "${required[@]}" "ENVIRONMENT_NAME=$bad"
  assert_eq "environment name '$bad': refused" 1 "$code"
done

# Every problem is reported at once, and none of the values is printed.
params ENVIRONMENT_NAME=Bad SQL_ADMIN_OBJECT_ID=secret-object SQL_ADMIN_LOGIN=secret-login CLOUDFLARED_IMAGE_DIGEST=latest SQL_DATABASE_SKU=nope
assert_contains "several problems: the environment name is named" "$out" "ENVIRONMENT_NAME"
assert_contains "several problems: the digest is named" "$out" "CLOUDFLARED_IMAGE_DIGEST"
assert_contains "several problems: the sku is named" "$out" "SQL_DATABASE_SKU"
assert_not_contains "several problems: a secret value is not printed" "$out" "secret-object"
assert_not_contains "several problems: a secret login is not printed" "$out" "secret-login"

# A value is data: it can not change the shape of the file.
params "${required[@]}" 'SQL_ADMIN_LOGIN=a", "x": "y'
assert_eq "quote in a value: exit 0" 0 "$code"
assert_eq "quote in a value: kept as one string" '"a\", \"x\": \"y"' "$(value_of sqlAdminLogin)"
assert_eq "quote in a value: no extra parameter" "cloudflaredImageDigest,environmentName,sqlAdminLogin,sqlAdminObjectId" "$(keys)"

out="$(env bash "$script" 2>&1)"
assert_eq "no path: usage error" 64 "$?"

finish
