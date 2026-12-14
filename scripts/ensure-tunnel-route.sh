#!/usr/bin/env bash
# Makes the Cloudflare tunnel route the API's public hostname, so nobody sets it up in the dashboard.
# Two things are made true, and nothing is written when they already are:
#   1. The tunnel's ingress is exactly: the public hostname -> https://<API internal FQDN> (Host header
#      set to that FQDN, TLS verification off because the Container Apps default certificate is not from a
#      public authority), then the catch-all http_status:404. This script owns the whole list: any other
#      rule on the tunnel is replaced, and a log line says so. The rest of the tunnel's configuration is
#      sent back as it was, because the API replaces the whole configuration on PUT.
#   2. A proxied CNAME for the public hostname points at <tunnel id>.cfargotunnel.com. A missing record is
#      created and a CNAME that points elsewhere or is not proxied is updated. A record of any other type on
#      that name blocks a CNAME, and is never deleted: the script stops and says so.
#
# The account, the tunnel (by exact name, not deleted) and the zone (the longest zone name the hostname
# ends with) are found through the API, so no ids are stored. Everything is read before anything is
# written, so a missing zone does not leave a half-applied change.
#
# Required environment:
#   CLOUDFLARE_API_TOKEN   secret; Account > Cloudflare Tunnel: Edit, Zone > Zone: Read and Zone > DNS: Edit on
#                          the one zone.
#                          Sent only in the Authorization header, from a private file, never in a URL or
#                          on a command line, and never printed.
#   API_PUBLIC_HOSTNAME    the name clients use, no scheme
#   API_INTERNAL_FQDN      the API's internal Container Apps FQDN, no scheme
#   TUNNEL_NAME            the tunnel's exact name
# Optional:
#   CLOUDFLARE_RETRY_DELAY seconds before the first retry, doubled each time (default 2)
#
# Every response must be HTTP 2xx with success == true and carry the fields used, otherwise it is an error.
# Only 429 and 5xx are retried (4 attempts in all).
#
# usage: ensure-tunnel-route.sh
# Exit:  0 already right, or changed; 1 failed; 64 bad usage
set -euo pipefail
# A caller that traces its shell (bash -x, or set -x in the step) would otherwise print the token.
set +x

if [[ $# -ne 0 ]]; then
  echo "usage: $0 (configured through environment variables)" >&2
  exit 64
fi

api="https://api.cloudflare.com/client/v4"
max_attempts=4

die() {
  echo "ensure-tunnel-route: $1" >&2
  exit 1
}

# --- Inputs, all checked before the first call; errors name the variable, never its value -----------------
problems=0
bad() {
  echo "ensure-tunnel-route: $1" >&2
  problems=1
}

token="${CLOUDFLARE_API_TOKEN:-}"
public_host="${API_PUBLIC_HOSTNAME:-}"
internal_fqdn="${API_INTERNAL_FQDN:-}"
tunnel_name="${TUNNEL_NAME:-}"
retry_delay="${CLOUDFLARE_RETRY_DELAY:-2}"

host_pattern='^[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?)+$'
if [[ -z "$token" ]]; then
  bad "CLOUDFLARE_API_TOKEN is required"
elif [[ ! "$token" =~ ^[A-Za-z0-9_-]+$ ]]; then
  bad "CLOUDFLARE_API_TOKEN has characters an API token never has"
fi
if [[ -z "$public_host" ]]; then
  bad "API_PUBLIC_HOSTNAME is required"
elif [[ ! "$public_host" =~ $host_pattern ]]; then
  bad "API_PUBLIC_HOSTNAME must be a bare hostname with at least one dot"
fi
if [[ -z "$internal_fqdn" ]]; then
  bad "API_INTERNAL_FQDN is required"
elif [[ ! "$internal_fqdn" =~ $host_pattern ]]; then
  bad "API_INTERNAL_FQDN must be a bare hostname with at least one dot"
fi
if [[ -z "$tunnel_name" ]]; then
  bad "TUNNEL_NAME is required"
elif [[ ! "$tunnel_name" =~ ^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$ ]]; then
  bad "TUNNEL_NAME must be 1 to 64 letters, digits, dots, underscores or hyphens"
fi
# No leading zero: bash would read 08 as an invalid octal number in the doubling.
if [[ ! "$retry_delay" =~ ^(0|[1-9][0-9]*)$ ]]; then
  bad "CLOUDFLARE_RETRY_DELAY must be a whole number of seconds without a leading zero"
fi
[[ $problems -eq 0 ]] || exit 1

# DNS names compare case-insensitively.
public_host="$(tr '[:upper:]' '[:lower:]' <<< "$public_host")"
internal_fqdn="$(tr '[:upper:]' '[:lower:]' <<< "$internal_fqdn")"

command -v curl > /dev/null || die "curl is required"
command -v jq > /dev/null || die "jq is required"

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
# The token lives in a private curl config file, so it is on no command line and in no URL.
(
  umask 077
  printf 'header = "Authorization: Bearer %s"\n' "$token" > "$work/auth.curl"
)
unset token

# cf METHOD PATH [JSON BODY]: prints the response body once it is a 2xx with success == true.
# 429 and 5xx are retried, which is safe for reads and for the ingress PUT and DNS PATCH because repeating
# them changes nothing. A DNS create is not safe to repeat blindly: one that committed but answered 5xx
# would be rejected as a duplicate the second time. With cf_stop_on_5xx set, a 5xx returns 75 instead so the
# caller can read the record back and decide; 429 is still retried, since that request was not processed.
cf() {
  local method="$1" path="$2" body="${3-}"
  local attempt=1 delay="$retry_delay" status
  local args=(--silent --show-error --connect-timeout 10 --max-time 30
    --config "$work/auth.curl" --request "$method"
    --header "Accept: application/json" --output "$work/response" --write-out '%{http_code}')
  if [[ -n "$body" ]]; then
    args+=(--header "Content-Type: application/json" --data-binary "$body")
  fi
  while :; do
    : > "$work/response"
    if ! status="$(curl "${args[@]}" "${api}${path}" 2> "$work/curl-error")"; then
      die "${method} ${path%%\?*} did not complete: $(tr -d '\r' < "$work/curl-error" | head -n 1)"
    fi
    if [[ -n "${cf_stop_on_5xx:-}" && "$status" =~ ^5[0-9][0-9]$ ]]; then
      echo "Cloudflare answered ${status} to ${method} ${path%%\?*}; the request may have been applied" >&2
      return 75
    fi
    if [[ "$status" == 429 || "$status" =~ ^5[0-9][0-9]$ ]]; then
      if [[ $attempt -lt $max_attempts ]]; then
        echo "Cloudflare answered ${status} to ${method} ${path%%\?*}; retrying in ${delay}s (attempt ${attempt} of ${max_attempts})" >&2
        sleep "$delay"
        delay=$((delay * 2))
        attempt=$((attempt + 1))
        continue
      fi
      die "${method} ${path%%\?*} still answered ${status} after ${max_attempts} attempts"
    fi
    break
  done
  if [[ ! "$status" =~ ^2[0-9][0-9]$ ]] || ! jq -e '.success == true' "$work/response" > /dev/null 2>&1; then
    local messages=""
    messages="$(jq -r '[.errors[]? | (.message // empty)] | join("; ")' "$work/response" 2> /dev/null || true)"
    die "${method} ${path%%\?*} failed with HTTP ${status}${messages:+: ${messages}}"
  fi
  cat "$work/response"
}

# --- Read everything first --------------------------------------------------------------------------------
accounts="$(cf GET "/accounts?per_page=50")"
account_count="$(jq -e '.result | if type == "array" then length else error("no result list") end' <<< "$accounts")" \
  || die "the account list had no result list"
[[ "$account_count" -eq 1 ]] \
  || die "expected the token to see exactly one account, found ${account_count}; limit the token to the account that owns the tunnel"
account_id="$(jq -er '.result[0].id | strings | select(test("^[A-Za-z0-9]+$"))' <<< "$accounts")" \
  || die "the account had no usable id"

tunnels="$(cf GET "/accounts/${account_id}/cfd_tunnel?name=${tunnel_name}&is_deleted=false&per_page=50")"
matching="$(jq -ec --arg name "$tunnel_name" \
  '.result | if type == "array" then [.[] | select(.name == $name and (.deleted_at == null))] else error("no result list") end' \
  <<< "$tunnels")" || die "the tunnel list had no result list"
tunnel_count="$(jq 'length' <<< "$matching")"
[[ "$tunnel_count" -ne 0 ]] || die "no tunnel named '${tunnel_name}' (not deleted) in the account"
[[ "$tunnel_count" -eq 1 ]] || die "${tunnel_count} tunnels are named '${tunnel_name}'; the name must match exactly one"
tunnel_id="$(jq -er '.[0].id | strings | select(test("^[A-Za-z0-9-]+$"))' <<< "$matching")" \
  || die "the tunnel had no usable id"

current="$(cf GET "/accounts/${account_id}/cfd_tunnel/${tunnel_id}/configurations")"
jq -e '.result | type == "object"' <<< "$current" > /dev/null || die "the tunnel configuration had no result"
# A tunnel nobody has configured yet has a null config.
config="$(jq -c '.result.config // {}' <<< "$current")"
jq -e 'type == "object"' <<< "$config" > /dev/null || die "the tunnel configuration was not an object"

# The zone is the longest suffix of the hostname that is a zone in the account.
zone_id=""
zone_name=""
candidate="$public_host"
while [[ "$candidate" == *.* ]]; do
  zones="$(cf GET "/zones?name=${candidate}&per_page=50")"
  zone_id="$(jq -r --arg name "$candidate" \
    '.result | if type == "array" then ([.[] | select(.name == $name) | .id] | first // "") else error("no result list") end' \
    <<< "$zones")" || die "the zone list had no result list"
  if [[ -n "$zone_id" ]]; then
    zone_name="$candidate"
    break
  fi
  candidate="${candidate#*.}"
done
[[ -n "$zone_id" ]] || die "no zone in the account matches ${public_host} (looked for it and each parent name down to two labels); a token without Zone: Read on the zone sees no zones"
[[ "$zone_id" =~ ^[A-Za-z0-9]+$ ]] || die "the zone had no usable id"

records="$(cf GET "/zones/${zone_id}/dns_records?name=${public_host}&per_page=100")"
jq -e '.result | type == "array"' <<< "$records" > /dev/null || die "the DNS record list had no result list"

# A record of any type other than CNAME blocks a CNAME on the same name. Checked before the first write.
blocking="$(jq -r '[.result[] | select(.type != "CNAME") | .type] | join(", ")' <<< "$records")"
[[ -z "$blocking" ]] \
  || die "${public_host} already has ${blocking} record(s), which block a CNAME; nothing was changed. Remove them in Cloudflare if they are not needed"
cname_count="$(jq '.result | length' <<< "$records")"
[[ "$cname_count" -le 1 ]] || die "${public_host} has ${cname_count} CNAME records; expected at most one"

target="$(tr '[:upper:]' '[:lower:]' <<< "$tunnel_id").cfargotunnel.com"

# --- Ingress ----------------------------------------------------------------------------------------------
desired_ingress="$(jq -nSc --arg host "$public_host" --arg fqdn "$internal_fqdn" '
  [{hostname: $host, service: ("https://" + $fqdn),
    originRequest: {httpHostHeader: $fqdn, noTLSVerify: true}},
   {service: "http_status:404"}]')"
# Keys are sorted on both sides so the comparison does not depend on the order the API returns them in.
current_ingress="$(jq -Sc '.ingress // []' <<< "$config")"

ingress_state="unchanged"
if [[ "$current_ingress" == "$desired_ingress" ]]; then
  echo "Tunnel ${tunnel_name}: ingress already right for ${public_host}"
else
  while IFS= read -r line; do
    echo "Tunnel ${tunnel_name}: removing ingress rule ${line}"
  done < <(jq -r --arg host "$public_host" '
    .[] | select((.hostname // "") != $host and .service != "http_status:404")
    | "\(.hostname // "(no hostname)") -> \(.service)"' <<< "$current_ingress")
  put_body="$(jq -nc --argjson config "$config" --argjson ingress "$desired_ingress" \
    '{config: ($config + {ingress: $ingress})}')"
  result="$(cf PUT "/accounts/${account_id}/cfd_tunnel/${tunnel_id}/configurations" "$put_body")"
  jq -e '.result.config.ingress | type == "array"' <<< "$result" > /dev/null \
    || die "the configuration update did not return the ingress list"
  ingress_state="updated"
  echo "Tunnel ${tunnel_name}: ingress updated, ${public_host} -> https://${internal_fqdn}"
fi

# --- DNS --------------------------------------------------------------------------------------------------
dns_body="$(jq -nc --arg name "$public_host" --arg target "$target" \
  '{type: "CNAME", name: $name, content: $target, proxied: true, ttl: 1}')"
dns_state="unchanged"
if [[ "$cname_count" -eq 0 ]]; then
  create_attempt=1
  create_delay="$retry_delay"
  while :; do
    create_status=0
    result="$(cf_stop_on_5xx=1 cf POST "/zones/${zone_id}/dns_records" "$dns_body")" || create_status=$?
    if [[ $create_status -eq 0 ]]; then
      jq -e '.result.id | strings' <<< "$result" > /dev/null || die "the DNS create did not return a record id"
      break
    fi
    [[ $create_status -eq 75 ]] || exit "$create_status"
    # The create may have committed before the 5xx. Read the name again instead of sending it twice.
    after="$(cf GET "/zones/${zone_id}/dns_records?name=${public_host}&per_page=100")"
    jq -e '.result | type == "array"' <<< "$after" > /dev/null || die "the DNS record list had no result list"
    found="$(jq -r --arg target "$target" '
      .result | if length == 0 then "none"
      elif length == 1 and .[0].type == "CNAME" and ((.[0].content // "") | ascii_downcase) == $target and .[0].proxied == true then "wanted"
      else "other" end' <<< "$after")"
    case "$found" in
      wanted) echo "DNS create answered with an error but the record is there; confirmed by reading it back"; break ;;
      other) die "the DNS create answered with an error and ${public_host} now has a record that is not the wanted CNAME; nothing more was changed" ;;
    esac
    if [[ $create_attempt -ge $max_attempts ]]; then
      die "the DNS create still failed after ${max_attempts} attempts and no record exists"
    fi
    echo "The DNS create did not happen; retrying in ${create_delay}s (attempt ${create_attempt} of ${max_attempts})" >&2
    sleep "$create_delay"
    create_delay=$((create_delay * 2))
    create_attempt=$((create_attempt + 1))
  done
  dns_state="created"
  echo "DNS record created: ${public_host} CNAME ${target} (proxied) in zone ${zone_name}"
else
  record_id="$(jq -er '.result[0].id | strings | select(test("^[A-Za-z0-9]+$"))' <<< "$records")" \
    || die "the existing DNS record had no usable id"
  if jq -e --arg target "$target" \
    '.result[0] | ((.content // "") | ascii_downcase) == $target and .proxied == true' \
    <<< "$records" > /dev/null; then
    echo "DNS record already right: ${public_host} CNAME ${target} (proxied)"
  else
    result="$(cf PATCH "/zones/${zone_id}/dns_records/${record_id}" "$dns_body")"
    jq -e '.result.id | strings' <<< "$result" > /dev/null || die "the DNS update did not return a record id"
    dns_state="updated"
    echo "DNS record updated: ${public_host} CNAME ${target} (proxied) in zone ${zone_name}"
  fi
fi

if [[ -n "${GITHUB_STEP_SUMMARY:-}" ]]; then
  echo "Tunnel route for ${public_host}: ingress ${ingress_state}, DNS ${dns_state}." >> "$GITHUB_STEP_SUMMARY"
fi
