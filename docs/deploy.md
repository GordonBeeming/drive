# Deploying drive to Azure

Everything is private: no resource has a public endpoint, and the only way in is the Cloudflare tunnel. These steps run once per environment, starting with `dev`. Run the whole list for `dev`, check it, and only then start again for the next environment (`uat`, `prod`, or whatever you name it).

Nothing here runs from CI yet. The deploy workflow automates steps 7 to 9 later; steps 1 to 6 stay manual.

## 1. Prerequisites

- Azure CLI 2.60 or newer with Bicep (`az bicep install`).
- An Azure subscription where you can create a resource group and role assignments.
- A Cloudflare account with Zero Trust enabled and a domain on Cloudflare for the public hostname.
- An Entra user or group to be the SQL server administrator, and its object id (`az ad signed-in-user show --query id -o tsv` for yourself).
- A way to run T-SQL against the database, such as SSMS or `sqlcmd` with Entra sign-in.
- The images `ghcr.io/<owner>/drive-api:<tag>` and `ghcr.io/<owner>/drive-migrator:<tag>` published and public. The apps pull them without credentials.
- The region's Network Watcher. Azure creates it the first time a VNet is made in a region; if the subscription has never had one there, create it first:

  ```sh
  az network watcher configure --resource-group NetworkWatcherRG --locations <region> --enabled true
  ```

## 2. GitHub OIDC credential for the deploy workflow

The workflow signs in with OpenID Connect, so no client secret exists. Make one app registration per environment, with a federated credential that only accepts that environment.

```sh
ENV=dev
OWNER=<github-owner>
SUB=<subscription-id>

APP_ID=$(az ad app create --display-name "drive-deploy-$ENV" --query appId -o tsv)
az ad sp create --id "$APP_ID"

az ad app federated-credential create --id "$APP_ID" --parameters '{
  "name": "github-'"$ENV"'",
  "issuer": "https://token.actions.githubusercontent.com",
  "subject": "repo:'"$OWNER"'/drive:environment:'"$ENV"'",
  "audiences": ["api://AzureADTokenExchange"]
}'
```

Role assignments, at subscription scope because the template creates the resource group:

```sh
az role assignment create --assignee "$APP_ID" --role "Contributor" --scope "/subscriptions/$SUB"
az role assignment create --assignee "$APP_ID" --role "User Access Administrator" --scope "/subscriptions/$SUB"
```

`Contributor` creates the resources and starts the jobs. `User Access Administrator` is needed because the template assigns Key Vault and Storage roles to the managed identities. After the first deployment you can narrow both to the `rg-drive-<env>` resource group, keeping `Contributor` on `NetworkWatcherRG` for the flow log.

Store `APP_ID`, the tenant id and the subscription id as variables on the matching GitHub environment. They are identifiers, not secrets.

## 3. Cloudflare tunnel

1. In the Cloudflare dashboard open Zero Trust, then Networks, then Tunnels, and create a tunnel of type Cloudflared. Name it `drive-<env>`.
2. On the install screen, copy the token. It is the long string after `--token` in the displayed command. Do not run the command; the container does that.
3. Keep the token in your password manager. Step 5 puts it in Key Vault.

The public hostname route comes after the deployment, in step 9, because it needs the API's internal address.

## 4. Parameter file

Copy `infra/main.bicepparam` to `infra/main.<env>.bicepparam` and replace each `<...>` placeholder:

| Parameter | Value |
| --- | --- |
| `environmentName` | `dev`, `uat`, `prod`. Lowercase letters and digits, 8 at most. |
| `location` | The Azure region. |
| `imageOwner`, `apiImageDigest`, `migratorImageDigest` | The ghcr.io owner and the image digests (`sha256:...`) to run. |
| `cloudflaredImageDigest` | Digest of the cloudflared image, `docker buildx imagetools inspect cloudflare/cloudflared:<version>`. The deployment refuses `latest`. |
| `sqlAdminObjectId`, `sqlAdminLogin`, `sqlAdminPrincipalType` | The Entra admin of the SQL server. |
| `sqlDatabaseSku` | `S1` by default. `S2` for a large first import; change it back afterwards with another deployment. |
| `vnetAddressPrefix` | Optional. Default `10.42.0.0/24`; use another range if it overlaps a network you peer with later. |
| `enableDefenderForStorage` | `false` by default. |
| `alertEmail` | Optional. Without it the alerts exist but notify nobody. |

The five secrets are read from environment variables, so they never sit in a file. A variable that is unset or empty means "leave the stored secret alone".

| Deployment | Variables to set |
| --- | --- |
| First deployment of an environment | All five |
| Routine deployment (new image tags, SKU change) | None |
| Rotation | Only the one being rotated; see "Rotating secrets" |

For the first deployment:

```sh
export DRIVE_CLOUDFLARE_TUNNEL_TOKEN='<token from step 3>'
export DRIVE_JWT_SIGNING_KEY_CURRENT="$(openssl rand -base64 48)"
export DRIVE_JWT_SIGNING_KEY_PREVIOUS="$DRIVE_JWT_SIGNING_KEY_CURRENT"   # same value on the first deployment
export DRIVE_BOOTSTRAP_ADMIN_EMAIL='<your email>'
export DRIVE_BOOTSTRAP_ADMIN_PASSWORD="$(openssl rand -base64 24)"
```

Write down the bootstrap password; it is what you sign in with after the first migration. Check each variable with `printenv` before deploying. Key Vault has no public endpoint, so a deployment is the only way to write these values.

A first deployment with any of the five missing creates no secret for it, and whatever uses that secret can not start. How to tell:

- API: the `api` app shows a failed revision, and the system logs say the secret reference could not be resolved (`jwt-signing-key-current` or `jwt-signing-key-previous`).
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

The outputs name everything the next steps use: `resourceGroupName`, `apiAppName`, `apiInternalFqdn`, `migrateJobName`, `sweepJobName`, `sqlServerFqdn`, `sqlDatabaseName`, and the two identities' names and client ids. Fetch them again at any time:

```sh
az deployment sub show --name drive-<env> --query properties.outputs
```

A good result: provisioning state `Succeeded`, and in the portal both container apps show a running replica. The API will report unhealthy until step 6 and 7 are done, because its identity has no database user yet.

## 6. Grant the identities in SQL

The SQL server accepts no public traffic, so a tool on your laptop can not reach it as it stands. Pick one way to run the file:

- From a machine inside the VNet or peered to it, if you have one.
- Or open the server briefly. Run the commands in order, and finish with the last one even if the script fails:

  ```sh
  RG=<resourceGroupName>; SERVER=<sql server name from sqlServerFqdn, the part before the first dot>
  MYIP=$(curl -s https://api.ipify.org)
  az sql server update -g $RG -n $SERVER --enable-public-network true
  az sql server firewall-rule create -g $RG -s $SERVER -n operator-temp --start-ip-address $MYIP --end-ip-address $MYIP
  # ... run the script below ...
  az sql server update -g $RG -n $SERVER --enable-public-network false
  ```

  Disabling public access again makes the next deployment's what-if show no change on the SQL server. Delete the firewall rule if public access stays on longer than this step.

Open `infra/sql/grant-identities.sql` in your SQL tool, connected to the `drivedb` database (not `master`) as the Entra admin from step 4. Replace the four placeholders with `apiIdentityName`, `apiIdentityClientId`, `opsIdentityName` and `opsIdentityClientId` from the outputs, and run it.

A good result: no error, and the closing `SELECT` returns five rows. The API identity is in `db_datareader` and `db_datawriter`. The ops identity is in `db_ddladmin`, `db_datareader` and `db_datawriter`. The script can be run again safely.

## 7. Run the migration

```sh
az containerapp job start -g <resourceGroupName> -n <migrateJobName>
az containerapp job execution list -g <resourceGroupName> -n <migrateJobName> -o table
```

Repeat the `list` until the newest execution leaves `Running`. A good result is `Succeeded`. The first run also creates the bootstrap admin from the Key Vault secrets.

If it fails, the job does not retry on its own. Read its output in the workspace (`ContainerAppConsoleLogs`, filtered on the job name), fix the cause, and start it again.

Roll the API once the migration has succeeded so it starts against the new schema:

```sh
az containerapp revision restart -g <resourceGroupName> -n <apiAppName> \
  --revision "$(az containerapp revision list -g <resourceGroupName> -n <apiAppName> --query '[0].name' -o tsv)"
```

Then run the cutover, which makes the name key unique and drops the old index. It is a separate step so the API revision that was serving while the first one ran never meets a schema it cannot write to. It refuses (and changes nothing) while a node without a key was created in the last minute, which means an old revision is still serving; run it again once that revision has stopped.

```sh
az containerapp job start -g <resourceGroupName> -n <migrateJobName> --args cutover
```

## 8. Check the tunnel container

```sh
az containerapp logs show -g <resourceGroupName> -n <cloudflaredAppName> --tail 50
```

A good result: lines that say a connection to Cloudflare was registered. In the Cloudflare dashboard the tunnel shows as Healthy.

## 9. Public hostname route

In the tunnel's Public Hostname tab add a route:

- Subdomain and domain: the name clients will use, for example `drive.example.com`.
- Service type: `HTTPS`.
- URL: the value of `apiInternalFqdn`, with no scheme.
- Additional application settings, HTTP Settings, HTTP Host Header: the same FQDN. The Container Apps edge proxy routes on the host header.
- Additional application settings, TLS: turn on No TLS Verify. The environment's default certificate is not issued by a public authority, so cloudflared can not verify it. The hop from the tunnel container to the API stays inside the VNet. To verify it instead, give the environment a custom domain with a certificate your tunnel trusts and set Origin Server Name to that domain.

## 10. Smoke test

```sh
curl -i https://drive.example.com/health
```

A good result: `200` with `Healthy`. Then check that the API refuses an unauthenticated call and that sign-in works:

```sh
curl -i https://drive.example.com/v1/mounts          # 401
drive login --api-url https://drive.example.com      # the bootstrap admin email and password
drive whoami
```

Then start `sweep` once by hand and read its execution the same way as step 7:

```sh
az containerapp job start -g <resourceGroupName> -n <sweepJobName>
```

The nightly schedule is `sweepCron`, in UTC.

## 11. The next environment

Repeat steps 2 to 10 with the next `environmentName`, its own app registration, tunnel, parameter file and secrets. Do not start one until the previous environment passed step 10.

## Rotating secrets

A secret in Key Vault can not be edited from a laptop, because the vault has no public endpoint. Rotation is a redeployment that sets only the variable being rotated, which writes a new secret version through the Azure management plane and leaves the other four alone. Unset the rest first, or use a fresh shell.

**JWT signing key.** The API signs with the current key and still accepts tokens signed with the previous one.

1. Current moves to previous and a new key becomes current. Both variables are set in the same deployment, and nothing else is:

   ```sh
   export DRIVE_JWT_SIGNING_KEY_PREVIOUS="<the key that is current now>"
   export DRIVE_JWT_SIGNING_KEY_CURRENT="$(openssl rand -base64 48)"
   ```

   Keep the current key in your password manager; Key Vault can not be read from outside the VNet to recover it.

2. Run the deployment from step 5 and restart the API revision as in step 7. Container Apps reads Key Vault references when a revision starts.
3. After one access token lifetime (15 minutes) plus a margin, deploy again with only `DRIVE_JWT_SIGNING_KEY_PREVIOUS` set to the new current key, so the old key stops being accepted. Restart the API revision again.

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
- **Job alerts.** The queries read Container Apps console and system logs, because jobs expose no result metrics. The sweep alert looks for the line `Sweep done` (the start of what `SweepCommand` logs when a run finishes) in the console output. The queries match the `JobName` column of both tables; confirm the other column names (`Reason`) against the workspace after the first runs and adjust `infra/modules/alerts.bicep`.
- **Flow log storage with shared key disabled.** The flow log account allows trusted Microsoft services only. If Network Watcher can not write to it, set `allowSharedKeyAccess` to `true` on that one account.

## Client address behind the tunnel

The API rate-limits by client address and believes the `CF-Connecting-IP` header only from addresses listed in `Drive:RateLimit:TrustedProxies`. In Azure the request reaches the API through the Container Apps environment's internal ingress, which sits in the apps subnet, with cloudflared in front of it. `main.bicep` therefore trusts the apps subnet range and nothing else.

The alternatives were worse. A shared-secret header would need the tunnel route to add it, which the dashboard route configuration cannot do. Trusting individual addresses breaks whenever the ingress addresses change. The subnet is the only range that contains the peer the API sees, and only workloads of this environment (cloudflared, the API and the jobs) can send from it. Cloudflare overwrites `CF-Connecting-IP` at its edge, so a client cannot supply the header through the tunnel. The one assumption to confirm after the first deployment is that the API's peer address really is inside the apps subnet: log `RemoteIpAddress` once and compare.

Trusting the whole subnet does let any workload in this environment set the header, because its requests also reach the API through the same ingress. Only `drive` workloads run in the environment: cloudflared, the API, and the migrate and sweep jobs, and the jobs never call the API. That is the limit of the guarantee, so do not deploy anything else into this environment; if that ever changes, narrow the list to the ingress addresses instead. The API's peer is the ingress proxy, not cloudflared, which is why the range is the subnet and not cloudflared's own address. The setting names are `Drive__RateLimit__TrustedProxies__0`, `__1` and so on, one per CIDR.
