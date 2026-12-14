#!/usr/bin/env bash
# shellcheck source=lib.sh
# shellcheck source-path=SCRIPTDIR
set -uo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$here/lib.sh"
script="$here/../ensure-tunnel-route.sh"

# Every call goes to fake-curl, which answers from a table of fixtures and records what it was asked.
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
mkdir "$tmp/bin"
ln -s "$here/fake-curl" "$tmp/bin/curl"
fake_path="$tmp/bin:$PATH"

token="cftok_SECRETVALUE_0123456789"
host="drive.example.com"
fqdn="drive-api.internal.example.azurecontainerapps.io"
target="tun-1111.cfargotunnel.com"

desired_ingress="$(jq -Sc . <<< "[{\"hostname\":\"$host\",\"service\":\"https://$fqdn\",\"originRequest\":{\"httpHostHeader\":\"$fqdn\",\"noTLSVerify\":true}},{\"service\":\"http_status:404\"}]")"

envelope() { jq -nc --argjson result "$1" '{success: true, errors: [], messages: [], result: $result}'; }

# new_case: a fresh fixture directory with the reads that most cases share.
new_case() {
  case_dir="$tmp/case-$RANDOM-$RANDOM"
  mkdir -p "$case_dir"
  routes="$case_dir/routes.tsv"
  : > "$routes"
  log="$case_dir/calls.log"
  : > "$log"
  envelope '[{"id":"tun-1111","name":"drive-dev","deleted_at":null}]' > "$case_dir/tunnels.json"
  envelope '[{"id":"zone1","name":"example.com","account":{"id":"acct1","name":"Example"}}]' > "$case_dir/zones.json"
  envelope '[]' > "$case_dir/empty.json"
  envelope '{"id":"rec1"}' > "$case_dir/written.json"
  envelope '{"config":{"ingress":[]}}' > "$case_dir/put-result.json"
  printf '{"success":false,"errors":[{"code":1003,"message":"Invalid or missing zone id"}],"result":null}' > "$case_dir/failure.json"
  printf '{"success":false,"errors":[{"code":971,"message":"Please wait and consider throttling your request speed"}]}' > "$case_dir/throttled.json"
  printf '<html>bad gateway</html>' > "$case_dir/html.json"
}

# route METHOD MATCH STATUS FILE [TIMES]
route() { printf '%s\t%s\t%s\t%s\t%s\n' "$1" "$2" "$3" "$4" "${5:-}" >> "$routes"; }

# Reads shared by the cases, appended after a case's own routes so the case's rows win.
base_routes() {
  route GET /cfd_tunnel? 200 tunnels.json
  route GET /zones? 200 zones.json
  route PUT /configurations 200 put-result.json
  route POST /dns_records 200 written.json
  route PATCH /dns_records/ 200 written.json
}

config_is() { # ingress-json [extra config as json object]
  local extra="${2:-}"
  [[ -n "$extra" ]] || extra='{}'
  jq -nc --argjson ingress "$1" --argjson extra "$extra" \
    '{success: true, errors: [], result: {tunnel_id: "tun-1111", version: 3, config: ({ingress: $ingress} + $extra)}}' \
    > "$case_dir/config.json"
  route GET /configurations 200 config.json
}

dns_is() { # records-json
  envelope "$1" > "$case_dir/dns.json"
  route GET /dns_records?name= 200 dns.json
}

run_script() { # [env assignments...] -> stdout, stderr, status in $out, $err, $status
  out="$case_dir/stdout"
  err="$case_dir/stderr"
  env PATH="$fake_path" \
    FAKE_CURL_LOG="$log" FAKE_CURL_ROUTES="$routes" FAKE_CURL_AUTH="$case_dir/auth" \
    CLOUDFLARE_RETRY_DELAY=0 \
    CLOUDFLARE_API_TOKEN="$token" API_PUBLIC_HOSTNAME="$host" API_INTERNAL_FQDN="$fqdn" TUNNEL_NAME="drive-dev" \
    "$@" bash "$script" > "$out" 2> "$err"
  status=$?
}

writes() { grep -cE '^(PUT|POST|PATCH)' "$log" || true; }
calls() { grep -c . "$log" || true; }
sent_to() { grep -E "^$1"$'\t' "$log" | cut -f3; }

right_dns="[{\"id\":\"rec1\",\"type\":\"CNAME\",\"name\":\"$host\",\"content\":\"$target\",\"proxied\":true}]"

# --- Everything already right: no write at all ------------------------------------------------------------
new_case
config_is "$desired_ingress"
dns_is "$right_dns"
base_routes
run_script
assert_eq "right: exits 0" 0 "$status"
assert_eq "right: no write call" 0 "$(writes)"
assert_eq "right: /accounts is never called" 0 "$(grep -c '/accounts?' "$log")"
assert_contains "right: says the ingress is already right" "$(<"$out")" "ingress already right"
assert_contains "right: says the DNS record is already right" "$(<"$out")" "DNS record already right"
assert_contains "right: the token went out in the Authorization header" "$(<"$case_dir/auth")" "Authorization: Bearer $token"
summary="$case_dir/summary"
: > "$summary"
run_script GITHUB_STEP_SUMMARY="$summary"
assert_contains "right: the summary says nothing changed" "$(<"$summary")" "ingress unchanged, DNS unchanged"

# Key order from the API does not matter.
new_case
config_is "$(jq -c '[.[] | to_entries | reverse | from_entries]' <<< "$desired_ingress")"
dns_is "$right_dns"
base_routes
run_script
assert_eq "right, other key order: no write call" 0 "$(writes)"

# The DNS target is compared without regard to case.
new_case
config_is "$desired_ingress"
dns_is "[{\"id\":\"rec1\",\"type\":\"CNAME\",\"name\":\"$host\",\"content\":\"TUN-1111.CfArgoTunnel.com\",\"proxied\":true}]"
base_routes
run_script
assert_eq "right, target in other case: no write call" 0 "$(writes)"

# --- Ingress missing --------------------------------------------------------------------------------------
new_case
config_is "[]" '{"warp-routing":{"enabled":false},"originRequest":{"connectTimeout":10}}'
dns_is "$right_dns"
base_routes
run_script GITHUB_STEP_SUMMARY="$case_dir/summary"
assert_eq "ingress missing: exits 0" 0 "$status"
assert_eq "ingress missing: one write" 1 "$(writes)"
put="$(sent_to PUT)"
assert_eq "ingress missing: the ingress sent is the desired list" "$desired_ingress" "$(jq -c '.config.ingress' <<< "$put")"
assert_eq "ingress missing: the rest of the configuration is sent back" \
  '{"warp-routing":{"enabled":false},"originRequest":{"connectTimeout":10}}' \
  "$(jq -c '.config | del(.ingress)' <<< "$put")"
assert_contains "ingress missing: says it updated" "$(<"$out")" "ingress updated"
assert_contains "ingress missing: the summary says so" "$(<"$case_dir/summary")" "ingress updated"

# --- Ingress different: an extra rule goes, and the log says so -------------------------------------------
new_case
config_is "[{\"hostname\":\"old.example.com\",\"service\":\"http://localhost:8080\"},{\"hostname\":\"$host\",\"service\":\"https://elsewhere.example.net\"},{\"service\":\"http_status:404\"}]"
dns_is "$right_dns"
base_routes
run_script
assert_eq "ingress different: exits 0" 0 "$status"
assert_eq "ingress different: one write" 1 "$(writes)"
assert_eq "ingress different: only the two desired rules are sent" "$desired_ingress" "$(jq -c '.config.ingress' <<< "$(sent_to PUT)")"
assert_contains "ingress different: logs the removed rule" "$(<"$out")" "removing ingress rule old.example.com -> http://localhost:8080"

# --- DNS missing ------------------------------------------------------------------------------------------
new_case
config_is "$desired_ingress"
dns_is "[]"
base_routes
run_script GITHUB_STEP_SUMMARY="$case_dir/summary"
assert_eq "dns missing: exits 0" 0 "$status"
assert_eq "dns missing: one write" 1 "$(writes)"
assert_eq "dns missing: it is a POST of a proxied CNAME" \
  "{\"type\":\"CNAME\",\"name\":\"$host\",\"content\":\"$target\",\"proxied\":true,\"ttl\":1}" "$(sent_to POST)"
assert_contains "dns missing: says it created the record" "$(<"$out")" "DNS record created"
assert_contains "dns missing: the summary says so" "$(<"$case_dir/summary")" "DNS created"
assert_contains "dns missing: the zone found by name is used" "$(grep '^POST' "$log")" "/zones/zone1/dns_records"

# --- DNS pointing elsewhere, or not proxied ---------------------------------------------------------------
new_case
config_is "$desired_ingress"
dns_is "[{\"id\":\"rec9\",\"type\":\"CNAME\",\"name\":\"$host\",\"content\":\"old.example.net\",\"proxied\":true}]"
base_routes
run_script
assert_eq "dns elsewhere: exits 0" 0 "$status"
assert_eq "dns elsewhere: one write" 1 "$(writes)"
assert_contains "dns elsewhere: a PATCH of that record" "$(grep '^PATCH' "$log")" "/zones/zone1/dns_records/rec9"
assert_contains "dns elsewhere: now points at the tunnel" "$(sent_to PATCH)" "\"content\":\"$target\""
assert_contains "dns elsewhere: says it updated" "$(<"$out")" "DNS record updated"

new_case
config_is "$desired_ingress"
dns_is "[{\"id\":\"rec9\",\"type\":\"CNAME\",\"name\":\"$host\",\"content\":\"$target\",\"proxied\":false}]"
base_routes
run_script
assert_eq "dns unproxied: exits 0" 0 "$status"
assert_eq "dns unproxied: one write" 1 "$(writes)"
assert_contains "dns unproxied: now proxied" "$(sent_to PATCH)" '"proxied":true'

# --- A blocking A record: refused, nothing written (not even the ingress) ---------------------------------
for type in A AAAA TXT; do
  new_case
  config_is "[]"
  dns_is "[{\"id\":\"rec7\",\"type\":\"$type\",\"name\":\"$host\",\"content\":\"203.0.113.9\",\"proxied\":true}]"
  base_routes
  run_script
  assert_eq "blocking $type: exits 1" 1 "$status"
  assert_eq "blocking $type: nothing written" 0 "$(writes)"
  assert_contains "blocking $type: names the record type" "$(<"$err")" "$type record"
done

# --- The API says success: false --------------------------------------------------------------------------
new_case
route GET /zones? 403 failure.json
base_routes
run_script
assert_eq "success false: exits 1" 1 "$status"
assert_contains "success false: prints Cloudflare's message" "$(<"$err")" "Invalid or missing zone id"
assert_eq "success false: nothing written" 0 "$(writes)"

new_case
route GET /zones? 200 failure.json
base_routes
run_script
assert_eq "success false on a 200: exits 1" 1 "$status"

new_case
config_is "$desired_ingress"
dns_is "[]"
route POST /dns_records 400 failure.json
base_routes
run_script
assert_eq "a refused write: exits 1" 1 "$status"
assert_contains "a refused write: prints Cloudflare's message" "$(<"$err")" "Invalid or missing zone id"

new_case
route GET /zones? 502 html.json
base_routes
run_script FAKE_CURL_UNUSED=1
assert_eq "html error body: fails" 1 "$status"
assert_not_contains "html error body is not echoed" "$(<"$err")" "<html>"

# A 200 with success true but without the fields used is an error, never a guess.
new_case
printf '{"success":true,"errors":[],"result":{"oops":1}}' > "$case_dir/noresult.json"
route GET /zones? 200 noresult.json
base_routes
run_script
assert_eq "result without a list: exits 1" 1 "$status"

new_case
printf '{"success":true,"errors":[],"result":[{"name":"drive-dev","deleted_at":null}]}' > "$case_dir/noid.json"
route GET /cfd_tunnel? 200 noid.json
base_routes
run_script
assert_eq "tunnel without an id: exits 1" 1 "$status"
assert_eq "tunnel without an id: nothing written" 0 "$(writes)"

new_case
config_is "$desired_ingress"
dns_is "[]"
envelope '{}' > "$case_dir/noid-written.json"
route POST /dns_records 200 noid-written.json
base_routes
run_script
assert_eq "a create without a record id: exits 1" 1 "$status"

new_case
printf 'not json' > "$case_dir/garbage.json"
route GET /zones? 200 garbage.json
base_routes
run_script
assert_eq "a body that is not JSON: exits 1" 1 "$status"

new_case
base_routes
run_script FAKE_CURL_TRANSPORT_FAIL=1
assert_eq "connection failure: exits 1" 1 "$status"
assert_eq "connection failure: not retried" 1 "$(calls)"

# --- Retry: 5xx then success ------------------------------------------------------------------------------
new_case
config_is "$desired_ingress"
dns_is "$right_dns"
route GET /zones? 503 html.json 2
base_routes
run_script
assert_eq "5xx then success: exits 0" 0 "$status"
assert_eq "5xx then success: the first zone call was made three times" 3 "$(grep -c 'zones?name=drive.example.com' "$log")"
assert_contains "5xx then success: says it is retrying" "$(<"$err")" "retrying"

# 5xx every time: fails after the bound.
new_case
route GET /zones? 500 html.json
base_routes
run_script
assert_eq "5xx every time: exits 1" 1 "$status"
assert_eq "5xx every time: four attempts, no more" 4 "$(grep -c 'zones?name=drive.example.com' "$log")"
assert_contains "5xx every time: says how many attempts" "$(<"$err")" "after 4 attempts"

# 429 is retried, and a client error is not.
new_case
config_is "$desired_ingress"
dns_is "$right_dns"
route GET /cfd_tunnel? 429 throttled.json 1
base_routes
run_script
assert_eq "429 then success: exits 0" 0 "$status"
assert_eq "429 then success: the tunnel call was made twice" 2 "$(grep -c '/cfd_tunnel?' "$log")"

new_case
route GET /zones? 403 failure.json
base_routes
run_script
assert_eq "403: not retried" 1 "$(grep -c 'zones?name=drive.example.com' "$log")"

new_case
route GET /zones? 429 throttled.json
base_routes
run_script
assert_eq "429 every time: exits 1" 1 "$status"
assert_eq "429 every time: four attempts" 4 "$(grep -c 'zones?name=drive.example.com' "$log")"

# A retried write is a write the API never took: a 5xx on the PUT is retried too.
new_case
config_is "[]"
dns_is "$right_dns"
route PUT /configurations 502 html.json 1
base_routes
run_script
assert_eq "5xx on a write then success: exits 0" 0 "$status"
assert_eq "5xx on a write then success: the PUT was sent twice" 2 "$(grep -c '^PUT' "$log")"

# --- Lookups that find the wrong number of things ---------------------------------------------------------
new_case
envelope '[]' > "$case_dir/none.json"
route GET /cfd_tunnel? 200 none.json
base_routes
run_script
assert_eq "no tunnel: exits 1" 1 "$status"
assert_contains "no tunnel: names what was looked for" "$(<"$err")" "no tunnel named 'drive-dev'"
assert_eq "no tunnel: nothing written" 0 "$(writes)"

new_case
envelope '[{"id":"tun-1111","name":"drive-dev","deleted_at":null},{"id":"tun-2222","name":"drive-dev","deleted_at":null}]' > "$case_dir/two.json"
route GET /cfd_tunnel? 200 two.json
base_routes
run_script
assert_eq "two tunnels: exits 1" 1 "$status"
assert_contains "two tunnels: says how many" "$(<"$err")" "2 tunnels are named 'drive-dev'"
assert_eq "two tunnels: nothing written" 0 "$(writes)"

# A deleted tunnel and a tunnel with a different name do not count.
new_case
envelope '[{"id":"tun-0000","name":"drive-dev","deleted_at":"2026-01-01T00:00:00Z"},{"id":"tun-3333","name":"drive-dev-2","deleted_at":null},{"id":"tun-1111","name":"drive-dev","deleted_at":null}]' > "$case_dir/mixed.json"
route GET /cfd_tunnel? 200 mixed.json
config_is "$desired_ingress"
dns_is "$right_dns"
base_routes
run_script
assert_eq "deleted and similar tunnels are ignored: exits 0" 0 "$status"

new_case
envelope '[{"id":"zone1","name":"example.com"}]' > "$case_dir/zones-noacct.json"
route GET /zones? 200 zones-noacct.json
config_is "[]"
dns_is "[]"
base_routes
run_script
assert_eq "zone without account.id: exits 1" 1 "$status"
assert_contains "zone without account.id: says so" "$(<"$err")" "no usable account.id"
assert_eq "zone without account.id: nothing written" 0 "$(writes)"

new_case
route GET /zones? 200 empty.json
config_is "[]"
dns_is "[]"
base_routes
run_script
assert_eq "no zone: exits 1" 1 "$status"
assert_contains "no zone: names the hostname" "$(<"$err")" "no zone in the account matches $host"
assert_contains "no zone: points at the Zone: Read permission" "$(<"$err")" "Zone: Read"
assert_eq "no zone: nothing written, not even the ingress" 0 "$(writes)"

# The longest zone name the hostname ends with wins.
new_case
host2="api.eu.example.com"
envelope '[{"id":"zoneEU","name":"eu.example.com","account":{"id":"acct1"}}]' > "$case_dir/zones-eu.json"
route GET "/zones?name=api.eu.example.com" 200 empty.json
route GET "/zones?name=eu.example.com" 200 zones-eu.json
config_is "[]"
dns_is "[]"
base_routes
run_script API_PUBLIC_HOSTNAME="$host2"
assert_eq "longest zone: exits 0" 0 "$status"
assert_contains "longest zone: the record goes in eu.example.com" "$(grep '^POST' "$log")" "/zones/zoneEU/dns_records"
assert_eq "longest zone: example.com is never asked about" 0 "$(grep -c 'zones?name=example.com' "$log")"

# --- Inputs: each missing or malformed one, checked before the first call --------------------------------
for name in CLOUDFLARE_API_TOKEN API_PUBLIC_HOSTNAME API_INTERNAL_FQDN TUNNEL_NAME; do
  new_case
  config_is "$desired_ingress"
  dns_is "$right_dns"
  base_routes
  out="$case_dir/stdout"
  err="$case_dir/stderr"
  (
    export FAKE_CURL_LOG="$log" FAKE_CURL_ROUTES="$routes"
    export CLOUDFLARE_API_TOKEN="$token" API_PUBLIC_HOSTNAME="$host" API_INTERNAL_FQDN="$fqdn" TUNNEL_NAME="drive-dev"
    env -u "$name" PATH="$fake_path" bash "$script" > "$out" 2> "$err"
  )
  status=$?
  assert_eq "missing $name: exits 1" 1 "$status"
  assert_contains "missing $name: names the variable" "$(<"$err")" "$name is required"
  assert_eq "missing $name: no call made" 0 "$(calls)"
done

new_case
base_routes
run_script CLOUDFLARE_API_TOKEN=""
assert_eq "empty token: exits 1" 1 "$status"

malformed() { # description VAR value
  new_case
  config_is "$desired_ingress"
  dns_is "$right_dns"
  base_routes
  run_script "$2=$3"
  assert_eq "$1: exits 1" 1 "$status"
  assert_contains "$1: names the variable" "$(<"$err")" "$2 "
  assert_eq "$1: no call made" 0 "$(calls)"
}
malformed "hostname with a scheme" API_PUBLIC_HOSTNAME "https://drive.example.com"
malformed "hostname with a path" API_PUBLIC_HOSTNAME "drive.example.com/x"
malformed "hostname without a dot" API_PUBLIC_HOSTNAME "drive"
malformed "hostname with a space" API_PUBLIC_HOSTNAME "drive .example.com"
malformed "hostname with an empty label" API_PUBLIC_HOSTNAME "drive..example.com"
malformed "internal fqdn with a scheme" API_INTERNAL_FQDN "https://$fqdn"
malformed "internal fqdn with a port" API_INTERNAL_FQDN "$fqdn:443"
malformed "tunnel name with a slash" TUNNEL_NAME "drive/dev"
malformed "tunnel name with a query" TUNNEL_NAME "drive-dev&is_deleted=true"
malformed "tunnel name that is too long" TUNNEL_NAME "$(printf 'a%.0s' {1..65})"
malformed "token with a quote" CLOUDFLARE_API_TOKEN 'abc"def'
malformed "token with a space" CLOUDFLARE_API_TOKEN 'abc def'
malformed "retry delay that is not a number" CLOUDFLARE_RETRY_DELAY "soon"
assert_not_contains "malformed token: the value is not echoed" "$(cat "$err" "$out")" 'abc def'

new_case
base_routes
run_script
status_args="$(env PATH="$fake_path" FAKE_CURL_LOG="$log" FAKE_CURL_ROUTES="$routes" bash "$script" extra > /dev/null 2>&1; echo $?)"
assert_eq "an argument: exits 64" 64 "$status_args"

# --- A DNS create is not blindly resent after a 5xx -------------------------------------------------------
create_case() { # a case whose first read of the name finds nothing and whose POST answers 502 $1 times
  new_case
  config_is "$desired_ingress"
  envelope '[]' > "$case_dir/dns-before.json"
  route GET /dns_records?name= 200 dns-before.json 1
  route POST /dns_records 502 html.json "$1"
}

create_case 1
envelope "$right_dns" > "$case_dir/dns-after.json"
route GET /dns_records?name= 200 dns-after.json
base_routes
run_script
assert_eq "create 5xx, record present: exits 0" 0 "$status"
assert_eq "create 5xx, record present: one POST only" 1 "$(grep -c '^POST' "$log")"
assert_contains "create 5xx, record present: says it confirmed by reading back" "$(<"$out")" "confirmed by reading it back"

create_case 1
route GET /dns_records?name= 200 dns-before.json 1
base_routes
run_script
assert_eq "create 5xx, no record, then success: exits 0" 0 "$status"
assert_eq "create 5xx, no record, then success: the POST was sent twice" 2 "$(grep -c '^POST' "$log")"
assert_contains "create 5xx, no record, then success: says it created the record" "$(<"$out")" "DNS record created"

create_case 1
envelope "[{\"id\":\"rec5\",\"type\":\"CNAME\",\"name\":\"$host\",\"content\":\"old.example.net\",\"proxied\":true}]" > "$case_dir/dns-after.json"
route GET /dns_records?name= 200 dns-after.json
base_routes
run_script
assert_eq "create 5xx, different record: exits 1" 1 "$status"
assert_eq "create 5xx, different record: one POST and no other write" 1 "$(writes)"
assert_contains "create 5xx, different record: says nothing more was changed" "$(<"$err")" "nothing more was changed"

create_case 99
route GET /dns_records?name= 200 dns-before.json
base_routes
run_script
assert_eq "create 5xx every time: exits 1" 1 "$status"
assert_eq "create 5xx every time: four POSTs, no more" 4 "$(grep -c '^POST' "$log")"
assert_contains "create 5xx every time: says how many attempts" "$(<"$err")" "after 4 attempts"

create_case 1
route GET /dns_records?name= 500 html.json
base_routes
run_script
assert_eq "create 5xx then the re-read fails: exits 1" 1 "$status"
assert_eq "create 5xx then the re-read fails: one POST only" 1 "$(grep -c '^POST' "$log")"

# A 429 on the create was not processed, so it is resent.
new_case
config_is "$desired_ingress"
dns_is "[]"
route POST /dns_records 429 throttled.json 1
base_routes
run_script
assert_eq "create 429 then success: exits 0" 0 "$status"
assert_eq "create 429 then success: the POST was sent twice" 2 "$(grep -c '^POST' "$log")"

# --- Retry delay ------------------------------------------------------------------------------------------
for value in 0 10; do
  new_case
  config_is "$desired_ingress"
  dns_is "$right_dns"
  base_routes
  run_script CLOUDFLARE_RETRY_DELAY="$value"
  assert_eq "retry delay $value: accepted" 0 "$status"
done
malformed "retry delay with a leading zero" CLOUDFLARE_RETRY_DELAY "08"
malformed "retry delay 00" CLOUDFLARE_RETRY_DELAY "00"

# --- The token never leaks --------------------------------------------------------------------------------
# Every scenario above wrote its stdout, stderr and recorded calls under $tmp.
leaks="$(grep -rl --exclude=auth -e "$token" "$tmp" 2> /dev/null || true)"
assert_eq "the token is in no stdout, stderr or recorded call" "" "$leaks"

# Once more with tracing on and a failing call, since set -x prints every command.
new_case
route GET /zones? 403 failure.json
base_routes
out="$case_dir/stdout"
err="$case_dir/stderr"
env PATH="$fake_path" FAKE_CURL_LOG="$log" FAKE_CURL_ROUTES="$routes" CLOUDFLARE_RETRY_DELAY=0 \
  CLOUDFLARE_API_TOKEN="$token" API_PUBLIC_HOSTNAME="$host" API_INTERNAL_FQDN="$fqdn" TUNNEL_NAME="drive-dev" \
  bash -x "$script" > "$out" 2> "$err"
assert_eq "traced failing run: exits 1" 1 "$?"
assert_not_contains "traced run: the token is not in stderr" "$(<"$err")" "$token"
assert_not_contains "traced run: the token is not in the recorded calls" "$(<"$log")" "$token"

finish
