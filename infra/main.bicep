targetScope = 'subscription'

// ---------------------------------------------------------------------------------------------
// Identity of the deployment
// ---------------------------------------------------------------------------------------------

@description('Lowercase letters and digits. Becomes part of every resource name.')
@minLength(2)
@maxLength(8)
param environmentName string

@description('Region for every resource. Defaults to the region the deployment was started in (az deployment sub create --location).')
param location string = deployment().location

@description('Keeps globally unique names (storage, SQL, Key Vault) distinct per subscription and environment.')
@minLength(3)
@maxLength(6)
param uniqueSuffix string = take(uniqueString(subscription().subscriptionId, environmentName), 5)

@description('Tags applied to every resource, on top of the environment tag.')
param tags object = {}

// ---------------------------------------------------------------------------------------------
// Network
// ---------------------------------------------------------------------------------------------

@description('Address space of the VNet; at least a /25 so the apps subnet and the three endpoint subnets fit.')
param vnetAddressPrefix string = '10.42.0.0/24'

@description('Resource group holding the region\'s Network Watcher. Azure creates it as NetworkWatcherRG.')
param networkWatcherResourceGroup string = 'NetworkWatcherRG'

@description('Name of the region\'s Network Watcher.')
param networkWatcherName string = 'NetworkWatcher_${location}'

@description('Days to keep VNet flow log data; 0 keeps it until deleted.')
@minValue(0)
param flowLogRetentionDays int = 30

// ---------------------------------------------------------------------------------------------
// Workloads
// ---------------------------------------------------------------------------------------------

@description('GitHub owner of the ghcr.io images.')
param imageOwner string

@description('Digest of the drive-api image, in the form sha256:<64 hex characters>. Images are pinned by digest so a tag can never change what runs.')
@minLength(71)
@maxLength(71)
param apiImageDigest string

@description('Digest of the drive-migrator image, used by the grant, migrate and sweep jobs. The deploy pipeline passes the digest the sweep job already runs and moves it forward itself once the migration has succeeded.')
@minLength(71)
@maxLength(71)
param migratorImageDigest string

@description('Digest of the cloudflare/cloudflared image, in the form sha256:<64 hex characters>.')
param cloudflaredImageDigest string

@description('Cron expression, in UTC, for the nightly sweep.')
param sweepCron string = '0 17 * * *'

// The API believes CF-Connecting-IP only when the rightmost X-Forwarded-For entry is inside one of these
// ranges. Container Apps sets that entry itself, so a caller can not forge it
// (https://learn.microsoft.com/en-us/azure/container-apps/ingress-overview), and for traffic from the
// tunnel it is the cloudflared replica, which lives in the apps subnet. The subnet is always trusted;
// Microsoft does not document the TCP peer address an app sees, so that is not what the API relies on.
@description('Extra ranges trusted as the sender of the request, besides the apps subnet. Normally empty; widen it only after reading what the API logs on the first deployment.')
param additionalTrustedProxyCidrs array = []

// ---------------------------------------------------------------------------------------------
// Data
// ---------------------------------------------------------------------------------------------

@description('DTU tier of the database. S1 is enough for steady use; S2 helps for a large first import.')
@allowed(['Basic', 'S0', 'S1', 'S2', 'S3', 'S4', 'S6', 'S7', 'S9', 'S12'])
param sqlDatabaseSku string = 'S1'

@description('Turns on Defender for Storage on the data account. It bills per account plus per scan.')
param enableDefenderForStorage bool = false

// ---------------------------------------------------------------------------------------------
// Alerts
// ---------------------------------------------------------------------------------------------

@description('Email that receives alerts. Empty creates the alerts without an action group.')
param alertEmail string = ''

// ---------------------------------------------------------------------------------------------
// Secrets, written to Key Vault
// ---------------------------------------------------------------------------------------------

@secure()
@description('Token of the Cloudflare tunnel. Empty leaves the stored secret as it is.')
param cloudflareTunnelToken string = ''

@secure()
@description('Key the API signs new JWTs with. Empty leaves the stored secret as it is.')
param jwtSigningKeyCurrent string = ''

@secure()
@description('Key the API still accepts. On the first deployment use the same value as the current key. Empty leaves the stored secret as it is.')
param jwtSigningKeyPrevious string = ''

@secure()
@description('Key the API derives refresh tokens from. Empty leaves the stored secret as it is.')
param refreshDerivationKeyCurrent string = ''

@secure()
@description('The derivation key before the last change. On the first deployment use the same value as the current key. Empty leaves the stored secret as it is.')
param refreshDerivationKeyPrevious string = ''

@secure()
@description('Email of the first admin the migrator creates when the database has no users. Empty leaves the stored secret as it is.')
param bootstrapAdminEmail string = ''

@secure()
@description('Password of the first admin. Empty leaves the stored secret as it is.')
param bootstrapAdminPassword string = ''

var allTags = union(tags, { environment: environmentName, workload: 'drive' })

resource rg 'Microsoft.Resources/resourceGroups@2024-03-01' = {
  name: 'rg-drive-${environmentName}'
  location: location
  tags: allTags
}

module monitoring 'modules/monitoring.bicep' = {
  scope: rg
  name: 'monitoring'
  params: {
    environmentName: environmentName
    location: location
    tags: allTags
    alertEmail: alertEmail
  }
}

module identities 'modules/identities.bicep' = {
  scope: rg
  name: 'identities'
  params: {
    environmentName: environmentName
    location: location
    tags: allTags
  }
}

module network 'modules/network.bicep' = {
  scope: rg
  name: 'network'
  params: {
    environmentName: environmentName
    location: location
    tags: allTags
    vnetAddressPrefix: vnetAddressPrefix
    workspaceId: monitoring.outputs.workspaceId
  }
}

module privateDns 'modules/private-dns.bicep' = {
  scope: rg
  name: 'private-dns'
  params: {
    tags: allTags
    vnetId: network.outputs.vnetId
  }
}

module sql 'modules/sql.bicep' = {
  scope: rg
  name: 'sql'
  params: {
    name: 'sql-drive-${environmentName}-${uniqueSuffix}'
    environmentName: environmentName
    location: location
    tags: allTags
    workspaceId: monitoring.outputs.workspaceId
    peSubnetId: network.outputs.peSqlSubnetId
    sqlDnsZoneId: privateDns.outputs.sqlZoneId
    adminClientId: identities.outputs.sqlAdmin.clientId
    adminLogin: identities.outputs.sqlAdmin.name
    databaseSku: sqlDatabaseSku
  }
}

module storage 'modules/storage-data.bicep' = {
  scope: rg
  name: 'storage-data'
  params: {
    name: 'stdrive${environmentName}${uniqueSuffix}'
    environmentName: environmentName
    location: location
    tags: allTags
    workspaceId: monitoring.outputs.workspaceId
    peSubnetId: network.outputs.peBlobSubnetId
    blobDnsZoneId: privateDns.outputs.blobZoneId
    enableDefenderForStorage: enableDefenderForStorage
    blobContributorPrincipalIds: [
      identities.outputs.api.principalId
      identities.outputs.ops.principalId
    ]
  }
}

module keyVault 'modules/key-vault.bicep' = {
  scope: rg
  name: 'key-vault'
  params: {
    name: 'kv-drive-${environmentName}-${uniqueSuffix}'
    environmentName: environmentName
    location: location
    tags: allTags
    workspaceId: monitoring.outputs.workspaceId
    peSubnetId: network.outputs.peKvSubnetId
    keyVaultDnsZoneId: privateDns.outputs.keyVaultZoneId
    // Each identity reads only the secrets its workload references.
    secretReaders: [
      { principalId: identities.outputs.api.principalId, secretNames: ['jwt-signing-key-current', 'jwt-signing-key-previous', 'refresh-derivation-key-current', 'refresh-derivation-key-previous'] }
      { principalId: identities.outputs.ops.principalId, secretNames: ['bootstrap-admin-email', 'bootstrap-admin-password'] }
      { principalId: identities.outputs.cloudflared.principalId, secretNames: ['cloudflare-tunnel-token'] }
    ]
    cloudflareTunnelToken: cloudflareTunnelToken
    jwtSigningKeyCurrent: jwtSigningKeyCurrent
    jwtSigningKeyPrevious: jwtSigningKeyPrevious
    refreshDerivationKeyCurrent: refreshDerivationKeyCurrent
    refreshDerivationKeyPrevious: refreshDerivationKeyPrevious
    bootstrapAdminEmail: bootstrapAdminEmail
    bootstrapAdminPassword: bootstrapAdminPassword
  }
}

module flowLogStorage 'modules/storage-flowlogs.bicep' = {
  scope: rg
  name: 'storage-flowlogs'
  params: {
    name: 'stdrivefl${environmentName}${uniqueSuffix}'
    location: location
    tags: allTags
    workspaceId: monitoring.outputs.workspaceId
  }
}

module flowLog 'modules/flow-log.bicep' = {
  scope: resourceGroup(networkWatcherResourceGroup)
  name: 'flow-log'
  params: {
    networkWatcherName: networkWatcherName
    name: 'fl-drive-${environmentName}'
    location: location
    tags: allTags
    vnetId: network.outputs.vnetId
    storageAccountId: flowLogStorage.outputs.id
    workspaceResourceId: monitoring.outputs.workspaceId
    workspaceCustomerId: monitoring.outputs.workspaceCustomerId
    retentionDays: flowLogRetentionDays
  }
}

module environment 'modules/container-apps-env.bicep' = {
  scope: rg
  name: 'container-apps-env'
  params: {
    environmentName: environmentName
    location: location
    tags: allTags
    workspaceId: monitoring.outputs.workspaceId
    appsSubnetId: network.outputs.appsSubnetId
  }
}

module environmentDns 'modules/container-apps-dns.bicep' = {
  scope: rg
  name: 'container-apps-dns'
  params: {
    tags: allTags
    vnetId: network.outputs.vnetId
    defaultDomain: environment.outputs.defaultDomain
    staticIp: environment.outputs.staticIp
  }
}

module api 'modules/api-app.bicep' = {
  scope: rg
  name: 'api-app'
  // Nothing else reads the DNS module's outputs, but the app resolves Key Vault and SQL through it.
  dependsOn: [environmentDns]
  params: {
    environmentName: environmentName
    location: location
    tags: allTags
    containerAppsEnvironmentId: environment.outputs.id
    identityId: identities.outputs.api.id
    identityClientId: identities.outputs.api.clientId
    keyVaultUri: keyVault.outputs.uri
    image: 'ghcr.io/${imageOwner}/drive-api@${apiImageDigest}'
    sqlServerFqdn: sql.outputs.fqdn
    sqlDatabaseName: sql.outputs.databaseName
    blobEndpoint: storage.outputs.blobEndpoint
    // Only workloads of this environment can send from these ranges, and Cloudflare overwrites
    // CF-Connecting-IP at its edge, so a client cannot supply the header through the tunnel.
    trustedProxyCidrs: concat([network.outputs.appsSubnetPrefix], additionalTrustedProxyCidrs)
  }
}

module cloudflared 'modules/cloudflared.bicep' = {
  scope: rg
  name: 'cloudflared'
  dependsOn: [environmentDns]
  params: {
    environmentName: environmentName
    location: location
    tags: allTags
    containerAppsEnvironmentId: environment.outputs.id
    identityId: identities.outputs.cloudflared.id
    keyVaultUri: keyVault.outputs.uri
    imageDigest: cloudflaredImageDigest
  }
}

module jobs 'modules/jobs.bicep' = {
  scope: rg
  name: 'jobs'
  dependsOn: [environmentDns]
  params: {
    environmentName: environmentName
    location: location
    tags: allTags
    containerAppsEnvironmentId: environment.outputs.id
    identityId: identities.outputs.ops.id
    identityClientId: identities.outputs.ops.clientId
    keyVaultUri: keyVault.outputs.uri
    image: 'ghcr.io/${imageOwner}/drive-migrator@${migratorImageDigest}'
    sqlServerFqdn: sql.outputs.fqdn
    sqlDatabaseName: sql.outputs.databaseName
    blobEndpoint: storage.outputs.blobEndpoint
    sweepCron: sweepCron
    sqlAdminIdentityId: identities.outputs.sqlAdmin.id
    sqlAdminIdentityClientId: identities.outputs.sqlAdmin.clientId
    apiIdentityName: identities.outputs.api.name
    apiIdentityClientId: identities.outputs.api.clientId
    opsIdentityName: identities.outputs.ops.name
    opsIdentityClientId: identities.outputs.ops.clientId
  }
}

module alerts 'modules/alerts.bicep' = {
  scope: rg
  name: 'alerts'
  params: {
    environmentName: environmentName
    location: location
    tags: allTags
    workspaceId: monitoring.outputs.workspaceId
    actionGroupId: monitoring.outputs.actionGroupId
    migrateJobName: jobs.outputs.migrateName
    cutoverJobName: jobs.outputs.cutoverName
    sweepJobName: jobs.outputs.sweepName
    environmentCreatedAt: monitoring.outputs.workspaceCreatedAt
  }
}

output resourceGroupName string = rg.name
output apiAppName string = api.outputs.name
output apiInternalFqdn string = api.outputs.fqdn
output cloudflaredAppName string = cloudflared.outputs.name
output migrateJobName string = jobs.outputs.migrateName
output cutoverJobName string = jobs.outputs.cutoverName
output grantJobName string = jobs.outputs.grantName
output sweepJobName string = jobs.outputs.sweepName
output containerAppsEnvironmentName string = environment.outputs.name
output keyVaultName string = keyVault.outputs.name
output sqlServerName string = sql.outputs.name
output sqlServerFqdn string = sql.outputs.fqdn
output sqlDatabaseName string = sql.outputs.databaseName
output logAnalyticsWorkspaceName string = monitoring.outputs.workspaceName
output logAnalyticsWorkspaceCustomerId string = monitoring.outputs.workspaceCustomerId
output apiIdentityName string = identities.outputs.api.name
output apiIdentityClientId string = identities.outputs.api.clientId
output opsIdentityName string = identities.outputs.ops.name
output opsIdentityClientId string = identities.outputs.ops.clientId
