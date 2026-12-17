# Deploying drive to Azure

Everything is private: no resource has a public endpoint, and the only way in is the Cloudflare tunnel. These steps run once per environment, starting with `dev`. Run the whole list for `dev`, check it, and only then start again for the next environment (`prod`).

Once an environment exists, the deploy workflow takes over routine deployments. Every push to `main` that passes CI deploys to `dev`, and a release started from `main` deploys to `prod` after its cask is published (a release started by pushing a tag is deployed by running Deploy from `main`; see `docs/release.md`). Prod only takes a release and dev only takes a build of `main`. The workflow does steps 6 to 9 for you, including the database users (step 6) and the public hostname route, which needs the `CLOUDFLARE_API_TOKEN` secret (step 9). The first deployment of an environment is still started by hand, because it needs the Key Vault secrets (the workflow's `set_secrets` option, on a manual run only). Steps 1 to 5 stay manual.

## 1. Prerequisites

- Azure CLI 2.60 or newer with Bicep (`az bicep install`).
- An Azure subscription where you can create a resource group and role assignments.
- A Cloudflare account with Zero Trust enabled and a domain on Cloudflare for the public hostname.
- The images `ghcr.io/<owner>/drive-api:<tag>` and `ghcr.io/<owner>/drive-migrator:<tag>` published and public. The apps pull them without credentials.
- The region's Network Watcher. Azure creates it the first time a VNet is made in a region; if the subscription has never had one there, create it first:

  ```sh
  az network watcher configure --resource-group NetworkWatcherRG --locations <region> --enabled true
  ```

## 2. GitHub OIDC credential for the deploy workflow

The workflow signs in with OpenID Connect, so no client secret exists. Make one app registration per environment, with a federated credential that only accepts that environment. This step needs the GitHub CLI signed in (`gh auth status`) as well as `az`, because the subject is read from GitHub. If the `echo` below prints an error instead of a subject, stop and fix the lookup before running the rest.

```sh
ENV=dev
OWNER=<github-owner>
SUB=<subscription-id>
# GitHub puts the owner's and the repository's numeric ids in the subject, so a renamed or recreated
# repository can't reuse it: repo:<owner>@<owner id>/drive@<repository id>:environment:<environment>
REPO_SUBJECT="$(gh api "repos/$OWNER/drive" --jq '"repo:\(.owner.login)@\(.owner.id)/\(.name)@\(.id)"')"
# Empty when the lookup failed, so the credential below refuses to be created with a subject that can't match.
SUBJECT="${REPO_SUBJECT:+$REPO_SUBJECT:environment:$ENV}"
echo "${SUBJECT:?the repository lookup failed; check gh auth status and OWNER, then start this step again}"

APP_ID=$(az ad app create --display-name "drive-deploy-$ENV" --query appId -o tsv)
az ad sp create --id "$APP_ID"

az ad app federated-credential create --id "$APP_ID" --parameters '{
  "name": "github-'"$ENV"'",
  "issuer": "https://token.actions.githubusercontent.com",
  "subject": "'"${SUBJECT:?no subject, run the lookup above first}"'",
  "audiences": ["api://AzureADTokenExchange"]
}'
```

If the sign-in step fails with `AADSTS700213`, the error prints the subject GitHub presented. The credential's subject must equal it exactly.

Role assignments, at subscription scope because the template creates the resource group:

```sh
az role assignment create --assignee "$APP_ID" --role "Contributor" --scope "/subscriptions/$SUB"
az role assignment create --assignee "$APP_ID" --role "User Access Administrator" --scope "/subscriptions/$SUB"
```

`Contributor` creates the resources and starts the jobs. `User Access Administrator` is needed because the template assigns Key Vault and Storage roles to the managed identities. After the first deployment you can narrow both to the `rg-drive-<env>` resource group, keeping `Contributor` on `NetworkWatcherRG` for the flow log.

Store `APP_ID`, the tenant id and the subscription id as the secrets `AZURE_CLIENT_ID`, `AZURE_TENANT_ID` and `AZURE_SUBSCRIPTION_ID` on the matching GitHub environment. This is a public repository, so keeping identifiers as secrets masks them in the logs. The cloudflared digest from step 4 goes in as the variable `CLOUDFLARED_IMAGE_DIGEST`. `docs/release.md` lists every name an environment needs.

## 3. Cloudflare tunnel

1. In the Cloudflare dashboard open Zero Trust, then Networks, then Tunnels, and create a tunnel of type Cloudflared. Name it `drive-<env>`.
2. On the install screen, copy the token. It is the long string after `--token` in the displayed command. Do not run the command; the container does that.
3. Keep the token in your password manager. Step 5 puts it in Key Vault.

The public hostname route is set by the deploy workflow after the deployment, in step 9, because it needs the API's internal address.

## 4. Parameter file

Copy `infra/main.bicepparam` to `infra/main.<env>.bicepparam` and replace each `<...>` placeholder:

| Parameter | Value |
| --- | --- |
| `environmentName` | `dev` or `prod`. Lowercase letters and digits, 8 at most. The workflow uses the GitHub environment's name. |
| `location` | The Azure region. |
| `imageOwner`, `apiImageDigest`, `migratorImageDigest` | The ghcr.io owner and the image digests (`sha256:...`) to run. |
| `cloudflaredImageDigest` | Digest of the cloudflared image, `docker buildx imagetools inspect cloudflare/cloudflared:<version>`. The deployment refuses `latest`. |
| `sqlDatabaseSku` | `S1` by default. `S2` for a large first import; change it back afterwards with another deployment. |
| `vnetAddressPrefix` | Optional. Default `10.42.0.0/24`; use another range if it overlaps a network you peer with later. |
| `enableDefenderForStorage` | `false` by default. |
| `alertEmail` | Optional. Without it the alerts exist but notify nobody. |
| `additionalTrustedProxyCidrs` | Optional, empty by default. Ranges the API trusts as the sender of a request besides the apps subnet. Change it only after step 10b. |

The seven secrets are read from environment variables, so they never sit in a file. A variable that is unset or empty means "leave the stored secret alone".

| Deployment | Variables to set |
| --- | --- |
| First deployment of an environment | All seven |
| Routine deployment (new image tags, SKU change) | None |
| Rotation | Only the one being rotated; see "Rotating secrets" |

For the first deployment:

```sh
export DRIVE_CLOUDFLARE_TUNNEL_TOKEN='<token from step 3>'
export DRIVE_JWT_SIGNING_KEY_CURRENT="$(openssl rand -base64 48)"
export DRIVE_JWT_SIGNING_KEY_PREVIOUS="$DRIVE_JWT_SIGNING_KEY_CURRENT"   # same value on the first deployment
export DRIVE_REFRESH_DERIVATION_KEY_CURRENT="$(openssl rand -base64 48)"
export DRIVE_REFRESH_DERIVATION_KEY_PREVIOUS="$DRIVE_REFRESH_DERIVATION_KEY_CURRENT"   # same value on the first deployment
export DRIVE_BOOTSTRAP_ADMIN_EMAIL='<your email>'
export DRIVE_BOOTSTRAP_ADMIN_PASSWORD="$(openssl rand -base64 24)"
```

Write down the bootstrap password; it is what you sign in with after the first migration. Check each variable with `printenv` before deploying. Key Vault has no public endpoint, so a deployment is the only way to write these values.

A first deployment with any of the seven missing creates no secret for it, and whatever uses that secret can not start. How to tell:

- API: the `api` app shows a failed revision, and the system logs say the secret reference could not be resolved (`jwt-signing-key-current`, `jwt-signing-key-previous`, `refresh-derivation-key-current` or `refresh-derivation-key-previous`).
- Tunnel: the `cloudflared` app fails the same way (`cloudflare-tunnel-token`), and the tunnel stays Down in the Cloudflare dashboard.
- Jobs: the `migrate` and `sweep` jobs fail to start (`bootstrap-admin-email` or `bootstrap-admin-password`).
- The vault's contents can not be listed from outside the VNet. A what-if against the environment shows any secret that was never written as a create.

The fix is to deploy again with the missing variable set. Redeploying with the others unset leaves them alone.

## 5. What-if, then deploy

```sh
az login
az account set --subscription <subscription-id>

az deployment sub what-if \
  --location <region> --name drive-<env> \
  --template-file infra/main.bicep --parameters infra/main.<env>.bicepparam

az deployment sub create \
  --location <region> --name drive-<env> \
  --template-file infra/main.bicep --parameters infra/main.<env>.bicepparam \
  --query properties.outputs
```

Read the what-if first. On a first deployment everything is a create; on a routine deployment no Key Vault secret should appear; on a later one, look for anything marked delete or modify that you did not change.

The outputs name everything the next steps use: `resourceGroupName`, `apiAppName`, `apiInternalFqdn`, `grantJobName`, `migrateJobName`, `sweepJobName`, `sqlServerFqdn`, `sqlDatabaseName`, and the two identities' names and client ids. Fetch them again at any time:

```sh
az deployment sub show --name drive-<env> --query properties.outputs
```

A good result: provisioning state `Succeeded`, and in the portal both container apps show a running replica. The API will report unhealthy until steps 6 and 7 are done, because its identity has no database user yet.

## 6. Create the database users

The deployment does this itself, so there is nothing to run by hand and the SQL server stays closed to everyone outside the VNet.

Bicep creates a managed identity, `id-drive-sqladmin-<env>`, and makes it the SQL server's Entra administrator (through the `administrators` resource, so it also replaces whoever was administrator on a server that already exists). Entra-only authentication stays on, so there is still no SQL login or password. Only the `grant` job runs as this identity, and only the deploy workflow starts that job. The API, the migration, the cutover and the nightly sweep keep their own narrower identities.

The `grant` job runs the migrator image with the `grant` verb inside the VNet. It connects to the `drivedb` database as the admin identity and makes these true, changing nothing that already is:

- A user for the API identity, in `db_datareader` and `db_datawriter`.
- A user for the ops identity, in `db_ddladmin`, `db_datareader` and `db_datawriter`.

Each user is created from the identity's client id as its SID (`CREATE USER ... WITH SID = ..., TYPE = E`), so the server needs no Microsoft Graph permission to look the identity up. If a user with that name already exists with a different SID, the job fails and says so rather than grant roles to someone else's principal. In that case drop the user from a session of your own, or fix the identity, and deploy again.

The workflow starts the job before the migration, with the same wait and timeout as the migration, and prints its logs if it fails. A failed grant stops the run before the migration and leaves the running API alone (exit 5, or 6 on a timeout).

The job's trigger is manual, so nothing starts it after a deployment you ran yourself in step 5. In that case start it here, and wait for `Succeeded` before step 7, because the migration signs in as a user this job creates:

```sh
az containerapp job start -g <resourceGroupName> -n <grantJobName>
az containerapp job execution list -g <resourceGroupName> -n <grantJobName> -o table
```

A good result: the newest execution ends `Succeeded`, and its console log lists each user as created or already there and each role as added or already in place. Running it again is safe.

Your own account is no longer the server's administrator. To look at the data yourself, ask for a read-only user to be added to the job; do not change the administrator by hand, because the next deployment sets it back.

## 7. Run the migration

The migration has two stages, because the API that is running while the schema changes must keep working. `migrate` is safe while the old API runs (expand and backfill). `cutover` runs only once the new API revision serves and the old one has stopped. The deploy workflow does all of this in order; by hand:

```sh
az containerapp job start -g <resourceGroupName> -n <migrateJobName>
az containerapp job execution list -g <resourceGroupName> -n <migrateJobName> -o table
```

Repeat the `list` until the newest execution leaves `Running`. A good result is `Succeeded`. The first run also creates the bootstrap admin from the Key Vault secrets.

If it fails, the job does not retry on its own. Read its output in the workspace (`ContainerAppConsoleLogs`, filtered on the job name), fix the cause, and start it again.

Roll the API once the migration has succeeded so it starts against the new schema, and wait until only the new revision is active:

```sh
az containerapp revision restart -g <resourceGroupName> -n <apiAppName> \
  --revision "$(az containerapp revision list -g <resourceGroupName> -n <apiAppName> --query '[0].name' -o tsv)"
az containerapp revision list -g <resourceGroupName> -n <apiAppName> --query "[?properties.active].name" -o tsv
```

Then run the cutover and read it the same way:

```sh
az containerapp job start -g <resourceGroupName> -n <cutoverJobName>
az containerapp job execution list -g <resourceGroupName> -n <cutoverJobName> -o table
```

A failed cutover leaves a working system: the new API serves against the expanded schema. It also refuses, and changes nothing, while a node without a name key was created in the last minute, which means an old revision is still writing; run it again once that revision has stopped. Read the job's output, fix the cause and start the job again.

## 8. Check the tunnel container

```sh
az containerapp logs show -g <resourceGroupName> -n <cloudflaredAppName> --tail 50
```

A good result: lines that say a connection to Cloudflare was registered. In the Cloudflare dashboard the tunnel shows as Healthy.

## 9. Public hostname route

There are two ways to set this up. Give the workflow a Cloudflare API token and it manages the route on every deploy, or add the route once in the Cloudflare dashboard and leave the token unset (see the end of this step). With a token, after the infrastructure deployment, the step "Route the public hostname through the tunnel" runs `scripts/ensure-tunnel-route.sh`, which finds the account, the tunnel and the zone through the Cloudflare API and makes two things true:

- The tunnel's ingress is one rule that sends `API_PUBLIC_HOSTNAME` to `https://<apiInternalFqdn>`, with the same FQDN as the HTTP Host header (the Container Apps edge proxy routes on it) and No TLS Verify on, followed by a catch-all that answers 404. The environment's default certificate is not issued by a public authority, so cloudflared can not verify it. The hop from the tunnel container to the API stays inside the VNet. To verify it instead, give the environment a custom domain with a certificate your tunnel trusts and set Origin Server Name to that domain, which means changing the script.
- A proxied CNAME for `API_PUBLIC_HOSTNAME` points at `<tunnel id>.cfargotunnel.com`.

It writes nothing when both are already right. A CNAME that points elsewhere or is not proxied is corrected. If the name already has an A, AAAA or other record, the step stops without deleting it; remove that record yourself and deploy again.

This tunnel's ingress belongs to the deployment. Any other rule on it, including one added by hand in the dashboard, is removed on the next deploy, and the step's log says which. Use a separate tunnel for anything else.

The tunnel is found by its exact name, `drive-<environment>`. If yours is named differently, set the `CLOUDFLARE_TUNNEL_NAME` variable on the environment. The name must match one tunnel that is not deleted.

To give the workflow access, create an API token in the Cloudflare dashboard (My Profile, API Tokens, Create Token, custom token) with these permissions:

- Account, Cloudflare Tunnel: Edit, limited to the account that owns the tunnel.
- Zone, Zone: Read, limited to the one zone that holds `API_PUBLIC_HOSTNAME`. The step looks the zone up by name, and a token without this sees no zones.
- Zone, DNS: Edit, limited to the same zone.

Save it in your password manager and set it as the `CLOUDFLARE_API_TOKEN` secret on each GitHub environment (`dev` and `prod`). The tunnel must be in the account that owns the zone, because the step takes the account from the zone.

Without the secret the step changes nothing in Cloudflare and says so in the job summary. Add the route yourself instead: in the Cloudflare dashboard open the tunnel, add a published application for `API_PUBLIC_HOSTNAME` with the service `https://<apiInternalFqdn>`, set the HTTP Host header to the same FQDN and turn on No TLS Verify. The dashboard creates the DNS record. The workflow's smoke check only proves that `/health` answers through the hostname, so it catches a missing route but not one that points at another service. Compare the route's service and Host header with the deployment's `apiInternalFqdn` output yourself. If the environment is ever recreated its internal FQDN changes, and the route has to be edited to match.

## 10. Smoke test

```sh
curl -i https://drive.example.com/health
```

A good result: `200` with `Healthy`. Then check that the API refuses an unauthenticated call and that sign-in works:

```sh
curl -i https://drive.example.com/v1/mounts          # 401
drive login --api https://drive.example.com          # the bootstrap admin email and password
drive whoami
```

Then start `sweep` once by hand and read its execution the same way as step 7:

```sh
az containerapp job start -g <resourceGroupName> -n <sweepJobName>
```

The nightly schedule is `sweepCron`, in UTC.

## 10b. First-deployment checklist: the trusted sender range

The API believes the `CF-Connecting-IP` header only when the rightmost `X-Forwarded-For` entry is inside `Drive:RateLimit:TrustedProxies` (the apps subnet, plus `additionalTrustedProxyCidrs`). Check it on the first deployment of each environment, before anything depends on per-client rate limits.

1. Send a request through the tunnel (step 10), then read what the API logged about the sender on its first request after start-up. In Log Analytics, with `<apiAppName>` from the outputs:

   ```kusto
   ContainerAppConsoleLogs
   | where ContainerAppName == '<apiAppName>' and Log has 'Rate limit address check'
   | project TimeGenerated, Log
   | order by TimeGenerated desc
   | take 20
   ```

2. The line reads `Rate limit address check: peer <ip>, rightmost forwarded entry <ip or none>, within the trusted range <True|False>, tunnel header present <True|False>`; the header's value is never logged. The entry should be cloudflared's address, inside the apps subnet. If it matched nothing, set `additionalTrustedProxyCidrs` to the smallest range that contains it, deploy again, and read the log after the next start-up.
3. An IPv4 address may be logged as `::ffff:a.b.c.d` (IPv4-mapped IPv6); the CIDR is the IPv4 one.

## 11. The next environment

Repeat steps 2 to 10 with `prod`, its own app registration, tunnel, parameter file and secrets, and the GitHub environment `prod` set up as described in `docs/release.md`. Do not start one until the previous environment passed step 10.

## Rotating secrets

A secret in Key Vault can not be edited from a laptop, because the vault has no public endpoint. Rotation is a redeployment that sets only the variable being rotated, which writes a new secret version through the Azure management plane and leaves the others alone. Unset the rest first, or use a fresh shell.

**JWT signing key.** The API signs with the current key and still accepts tokens signed with the previous one.

1. Current moves to previous and a new key becomes current. Both variables are set in the same deployment, and nothing else is:

   ```sh
   export DRIVE_JWT_SIGNING_KEY_PREVIOUS="<the key that is current now>"
   export DRIVE_JWT_SIGNING_KEY_CURRENT="$(openssl rand -base64 48)"
   ```

   Keep the current key in your password manager; Key Vault can not be read from outside the VNet to recover it.

2. Run the deployment from step 5 and restart the API revision as in step 7. Container Apps reads Key Vault references when a revision starts.
3. After one access token lifetime (15 minutes) plus a margin, deploy again with only `DRIVE_JWT_SIGNING_KEY_PREVIOUS` set to the new current key, so the old key stops being accepted. Restart the API revision again.

**Refresh derivation key.** The API derives refresh tokens from this key, so an attacker with the JWT signing key and row ids cannot compute them. The previous key matters only while a reuse grace window (60 seconds by default) may still be open.

1. Current moves to previous and a new key becomes current, both in the same deployment and nothing else:

   ```sh
   export DRIVE_REFRESH_DERIVATION_KEY_PREVIOUS="<the key that is current now>"
   export DRIVE_REFRESH_DERIVATION_KEY_CURRENT="$(openssl rand -base64 48)"
   ```

2. Run the deployment from step 5 and restart the API revision as in step 7.
3. After a few minutes, deploy again with only `DRIVE_REFRESH_DERIVATION_KEY_PREVIOUS` set to the new current key, and restart the API revision.

**Tunnel token.**

1. In the Cloudflare dashboard open the tunnel and refresh its token, which invalidates the old one.
2. Export the new value as `DRIVE_CLOUDFLARE_TUNNEL_TOKEN` alone, run the deployment from step 5, then restart the `cloudflared` app's revision. The tunnel is down from the refresh until the restart completes.

**Bootstrap admin.** It only matters until the first admin exists. Changing it afterwards changes nothing. Use `drive admin user add` and password changes through the API.

## What costs money

Prices change by region and date, so none are written here. Before the first deployment, put the list below into the [Azure pricing calculator](https://azure.microsoft.com/pricing/calculator/) in your region and currency, and keep the estimate with the environment's notes.

| Resource | SKU or unit |
| --- | --- |
| Azure SQL database | DTU model, Standard S1 (`sqlDatabaseSku`), single database, locally redundant |
| Storage account, data | StorageV2, Standard LRS, hot tier: capacity, operations, and the blob private endpoint |
| Storage account, flow logs | StorageV2, Standard LRS: capacity and operations |
| Container Apps | Workload profiles environment, Consumption profile: API at 0.5 vCPU and 1 GiB, 1 to 3 replicas; cloudflared at 0.25 vCPU and 0.5 GiB, always 1 replica; jobs per execution |
| Private endpoints | Three (SQL, blob, Key Vault): per hour plus data processed |
| Private DNS zones | Four zones (three private link zones and the environment's default domain) plus queries |
| Key Vault | Standard: secret operations |
| Log Analytics | Pay-as-you-go ingestion (PerGB2018), 30-day retention; includes NSG, VNet, SQL audit, storage and Key Vault logs |
| VNet flow logs and traffic analytics | Network logs collected, plus traffic analytics processing |
| Alerts | Scheduled query rules (two) and, if `alertEmail` is set, the action group's email notifications |
| Defender for Storage | Only when `enableDefenderForStorage` is true: per account plus per-scan malware charges |
| Bandwidth | Outbound data transfer from Azure |

Free: the VNet, subnets and NSGs, the managed identities, role assignments, and the resource group.

## Things this deployment could not prove

These need a real deployment to confirm, so check them on the `dev` run.

- **Deny-all NSGs on the apps subnet.** The rules follow [Microsoft's list for workload profiles environments](https://learn.microsoft.com/en-us/azure/container-apps/firewall-integration). Microsoft warns that deny rules can interrupt the platform. If the environment fails to provision or the apps do not start, read the environment's system logs and the NSG rule counters in the workspace to find what was blocked, then add the missing rule by name.
- **VNet flow logs and Container Apps.** The [VNet flow logs overview](https://learn.microsoft.com/en-us/azure/network-watcher/vnet-flow-logs-overview) lists Azure Container Apps as an incompatible service. The flow log is deployed as asked, but it may record nothing for traffic that starts in the apps subnet. NSG diagnostic logs and the endpoint subnets' flow records still apply.
- **Job alerts.** The queries read Container Apps console logs, because jobs expose no result metrics. The [Azure Monitor table reference](https://learn.microsoft.com/en-us/azure/azure-monitor/reference/tables/containerappconsolelogs) lists `JobName`, `ContainerGroupName` and `Log` for `ContainerAppConsoleLogs` (it has no `ReplicaName`); `ContainerAppSystemLogs` has `JobName`, `ReplicaName` and `Reason`, but [Microsoft documents no `Reason` values](https://learn.microsoft.com/en-us/azure/azure-monitor/reference/tables/containerappsystemlogs). The failure alerts therefore match the line `Job failed` that the migrator prints when a verb exits with an error (`failureMarker` in `infra/modules/alerts.bicep`), and the sweep alert looks for `Sweep done`. Because `isfuzzy=true` silently drops a leg whose column is wrong, run each alert's query by hand in the workspace after the first failed and first successful run and confirm it returns rows. The sweep alert does not fire during the first two days of a new environment, so it is not flagged before its first nightly run; the age is the Log Analytics workspace's creation date, because a deployment cannot read a job's own creation time.
- **Flow log storage with shared key disabled.** The flow log account allows trusted Microsoft services only. If Network Watcher can not write to it, set `allowSharedKeyAccess` to `true` on that one account.

## Client address behind the tunnel

The API rate-limits by client address and believes the `CF-Connecting-IP` header only from addresses listed in `Drive:RateLimit:TrustedProxies`. In Azure the request reaches the API through the Container Apps environment's ingress proxy, with cloudflared in front of it.

What the documentation says, and what it leaves out. The [ingress page](https://learn.microsoft.com/en-us/azure/container-apps/ingress-overview) says "Only the rightmost IP is provided by Azure Container Apps. Any other values must be validated by the user to prevent IP spoofing." for `X-Forwarded-For`. No Microsoft networking page states the TCP source address an app sees from the ingress proxy in a workload profiles environment with a custom VNet; the [custom virtual network page](https://learn.microsoft.com/en-us/azure/container-apps/custom-virtual-networks) only says such an environment reserves `100.100.0.0/17`, `100.100.128.0/19`, `100.100.160.0/19` and `100.100.192.0/19`. So the API does not rely on the TCP peer. It believes `CF-Connecting-IP` only when the rightmost `X-Forwarded-For` entry, which Container Apps sets, is the address of whatever connected to the ingress, and for tunnel traffic that is the cloudflared replica in the apps subnet. `main.bicep` trusts the apps subnet plus `additionalTrustedProxyCidrs`. Step 10b reads the logged addresses and corrects the list.

Trusting the apps subnet lets any workload in this environment set the header, because its requests also reach the API through the same ingress. Only `drive` workloads run in the environment: cloudflared, the API, and the grant, migrate, cutover and sweep jobs, and the jobs never call the API. That is the limit of the guarantee, so do not deploy anything else into this environment. Cloudflare overwrites `CF-Connecting-IP` at its edge, so a client cannot supply the header through the tunnel. The setting names are `Drive__RateLimit__TrustedProxies__0`, `__1` and so on, one per CIDR; the apps subnet is first.

## Upgrading an environment deployed earlier

- The API now references two more Key Vault secrets, `refresh-derivation-key-current` and `refresh-derivation-key-previous`. An environment deployed before this must run one deployment with `set_secrets` and both new variables set (previous equal to current) before, or together with, the API revision that references them; a routine deployment without them gives a revision that can not resolve its secrets.
- Key Vault reads used to be granted on the vault. A deployment never deletes role assignments, so an environment deployed from an older template still has vault-wide `Key Vault Secrets User` assignments for the API, ops and cloudflared identities. List them with `az role assignment list --scope <vault resource id> --role "Key Vault Secrets User" --query "[?scope=='<vault resource id>']"` and delete the ones whose scope is the vault itself; the per-secret assignments are the ones whose scope ends in `/secrets/<name>`.
- A per-secret grant exists because the deployment that wrote the secret created it. Never delete and recreate a secret outside a deployment: the new secret has no grant, and the identity fails at the next revision start. Recreate it with a deployment that sets that secret.
