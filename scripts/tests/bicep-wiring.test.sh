#!/usr/bin/env bash
# shellcheck source=lib.sh
# shellcheck source-path=SCRIPTDIR
set -uo pipefail

# Compiles main.bicep and checks two pieces of wiring that compile fine when they are wrong: every private
# endpoint receives the private DNS zone of its own service, and every subnet gets the network security
# group written for it.
#
# Private DNS: A position-based output (the zones looped over an object come back sorted by key) once handed
# SQL the Blob zone, Blob the Key Vault zone and Key Vault the SQL zone, and nothing failed to compile.
# The caller holds the heavy-run lock; this runs one az bicep build.

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$here/lib.sh"

if ! command -v az > /dev/null || ! command -v jq > /dev/null; then
  echo "skip: az and jq are required to compile the template"
  exit 0
fi

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
template="${MAIN_TEMPLATE:-$here/../../infra/main.bicep}"
if ! az bicep build --file "$template" --outfile "$work/main.json" > "$work/build.log" 2>&1; then
  cat "$work/build.log" >&2
  fail "main.bicep compiles"
  finish
  exit
fi
pass "main.bicep compiles"

dns_outputs() { jq -r --arg o "$1" '.resources[] | select(.name == "private-dns") | .properties.template.outputs[$o].value' "$work/main.json"; }
zone_name() { jq -r --arg k "$1" '.resources[] | select(.name == "private-dns") | .properties.template.variables.zones[$k]' "$work/main.json"; }
consumer_param() { # module, parameter
  jq -r --arg m "$1" --arg p "$2" '.resources[] | select(.name == $m) | .properties.parameters[$p].value' "$work/main.json"
}

check() { # key, output, consumer module, consumer parameter, expected zone-name fragment
  local key="$1" output="$2" module="$3" param="$4" fragment="$5" expr name wired
  expr="$(dns_outputs "$output")"
  # The output must name its zone by key, never by position.
  if [[ "$expr" == *"variables('zones').${key}"* || "$expr" == *"variables('zones')['${key}']"* ]]; then
    pass "$output is the zone named '$key'"
  else
    fail "$output is not tied to the zone named '$key' ($expr)"
  fi
  name="$(zone_name "$key")"
  assert_contains "the '$key' zone is the $fragment zone" "$name" "$fragment"
  wired="$(consumer_param "$module" "$param")"
  assert_contains "$module gets $output" "$wired" "outputs.${output}.value"
}

check sql sqlZoneId sql sqlDnsZoneId "sqlServerHostname"
check blob blobZoneId storage-data blobDnsZoneId "privatelink.blob."
check keyVault keyVaultZoneId key-vault keyVaultDnsZoneId "privatelink.vaultcore.azure.net"

# Network security groups: each subnet names its group, and that group's rules are the ones written for it.
nsg_vars() { jq -c '.resources[] | select(.name == "network") | .properties.template.variables' "$work/main.json"; }
subnet_nsg() { # subnet name -> the id expression of its group
  jq -r --arg s "$1" '.resources[] | select(.name == "network") | .properties.template.resources[]
    | select(.type == "Microsoft.Network/virtualNetworks") | .properties.subnets[] | select(.name == $s)
    | .properties.networkSecurityGroup.id' "$work/main.json"
}

check_nsg() { # subnet, nsgNames key, name fragment, rules fragment
  local subnet="$1" key="$2" fragment="$3" rules="$4" expr name entry
  expr="$(subnet_nsg "$subnet")"
  if [[ "$expr" == *"variables('nsgNames').${key})"* ]]; then
    pass "$subnet uses the group named '$key'"
  else
    fail "$subnet is not tied to the group named '$key' ($expr)"
  fi
  name="$(nsg_vars | jq -r --arg k "$key" '.nsgNames[$k]')"
  assert_contains "the '$key' group is named $fragment" "$name" "$fragment"
  entry="$(nsg_vars | jq -r --arg k "[variables('nsgNames').${key}]" '.nsgs[] | select(.name == $k) | .rules')"
  assert_contains "the '$key' group carries the $rules rules" "$entry" "$rules"
}

check_nsg snet-apps apps nsg-drive-apps- appsInboundRules
check_nsg snet-pe-sql peSql nsg-drive-pe-sql- "'1433', 'sql'"
check_nsg snet-pe-blob peBlob nsg-drive-pe-blob- "'443', 'blob'"
check_nsg snet-pe-kv peKv nsg-drive-pe-kv- "'443', 'kv'"

finish
