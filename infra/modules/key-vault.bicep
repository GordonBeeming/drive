targetScope = 'resourceGroup'

param name string
param environmentName string
param location string
param tags object
param workspaceId string
param peSubnetId string
param keyVaultDnsZoneId string

@description('Who may read which secrets: [{ principalId, secretNames }]. Each grant is limited to those names.')
param secretReaders array

// Each secret is written only when its value is given. A routine deployment passes none and leaves
// the stored versions alone; the apps reference the secrets by name, so they do not care who wrote them.
@secure()
param cloudflareTunnelToken string = ''
@secure()
param jwtSigningKeyCurrent string = ''
@secure()
param jwtSigningKeyPrevious string = ''
@secure()
param refreshDerivationKeyCurrent string = ''
@secure()
param refreshDerivationKeyPrevious string = ''
@secure()
param bootstrapAdminEmail string = ''
@secure()
param bootstrapAdminPassword string = ''

resource vault 'Microsoft.KeyVault/vaults@2024-11-01' = {
  name: name
  location: location
  tags: tags
  properties: {
    sku: {
      family: 'A'
      name: 'standard'
    }
    tenantId: subscription().tenantId
    enableRbacAuthorization: true
    enableSoftDelete: true
    softDeleteRetentionInDays: 90
    enablePurgeProtection: true
    publicNetworkAccess: 'Disabled'
    networkAcls: {
      defaultAction: 'Deny'
      bypass: 'None'
    }
  }
}

resource tunnelToken 'Microsoft.KeyVault/vaults/secrets@2024-11-01' = if (!empty(cloudflareTunnelToken)) {
  parent: vault
  name: 'cloudflare-tunnel-token'
  properties: { value: cloudflareTunnelToken }
}

resource jwtCurrent 'Microsoft.KeyVault/vaults/secrets@2024-11-01' = if (!empty(jwtSigningKeyCurrent)) {
  parent: vault
  name: 'jwt-signing-key-current'
  properties: { value: jwtSigningKeyCurrent }
}

resource jwtPrevious 'Microsoft.KeyVault/vaults/secrets@2024-11-01' = if (!empty(jwtSigningKeyPrevious)) {
  parent: vault
  name: 'jwt-signing-key-previous'
  properties: { value: jwtSigningKeyPrevious }
}

resource refreshCurrent 'Microsoft.KeyVault/vaults/secrets@2024-11-01' = if (!empty(refreshDerivationKeyCurrent)) {
  parent: vault
  name: 'refresh-derivation-key-current'
  properties: { value: refreshDerivationKeyCurrent }
}

resource refreshPrevious 'Microsoft.KeyVault/vaults/secrets@2024-11-01' = if (!empty(refreshDerivationKeyPrevious)) {
  parent: vault
  name: 'refresh-derivation-key-previous'
  properties: { value: refreshDerivationKeyPrevious }
}

resource adminEmail 'Microsoft.KeyVault/vaults/secrets@2024-11-01' = if (!empty(bootstrapAdminEmail)) {
  parent: vault
  name: 'bootstrap-admin-email'
  properties: { value: bootstrapAdminEmail }
}

resource adminPassword 'Microsoft.KeyVault/vaults/secrets@2024-11-01' = if (!empty(bootstrapAdminPassword)) {
  parent: vault
  name: 'bootstrap-admin-password'
  properties: { value: bootstrapAdminPassword }
}

// One Key Vault Secrets User assignment per secret and reader, scoped to that secret, so a compromised
// container reads only what it needs. Azure's name-based role conditions for Key Vault are still in
// preview, so these are plain per-secret assignments. A secret must exist to carry an assignment, so
// each is made on the deployment that writes the secret and kept by later ones; the first deployment
// therefore has to write every secret (set_secrets).
var secretWrites = [
  { name: 'cloudflare-tunnel-token', written: !empty(cloudflareTunnelToken) }
  { name: 'jwt-signing-key-current', written: !empty(jwtSigningKeyCurrent) }
  { name: 'jwt-signing-key-previous', written: !empty(jwtSigningKeyPrevious) }
  { name: 'refresh-derivation-key-current', written: !empty(refreshDerivationKeyCurrent) }
  { name: 'refresh-derivation-key-previous', written: !empty(refreshDerivationKeyPrevious) }
  { name: 'bootstrap-admin-email', written: !empty(bootstrapAdminEmail) }
  { name: 'bootstrap-admin-password', written: !empty(bootstrapAdminPassword) }
]

module secretGrants 'secret-grants.bicep' = [for (secret, i) in secretWrites: if (secret.written) {
  name: 'grants-${secret.name}'
  params: {
    vaultName: vault.name
    secretName: secret.name
    principalIds: map(filter(secretReaders, r => contains(r.secretNames, secret.name)), r => r.principalId)
  }
  dependsOn: [tunnelToken, jwtCurrent, jwtPrevious, refreshCurrent, refreshPrevious, adminEmail, adminPassword]
}]

module endpoint 'private-endpoint.bicep' = {
  name: 'pe-${name}'
  params: {
    name: 'pe-drive-kv-${environmentName}'
    location: location
    tags: tags
    subnetId: peSubnetId
    targetResourceId: vault.id
    groupId: 'vault'
    dnsZoneId: keyVaultDnsZoneId
  }
}

resource diagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = {
  name: 'to-workspace'
  scope: vault
  properties: {
    workspaceId: workspaceId
    logs: [
      { categoryGroup: 'allLogs', enabled: true }
    ]
    metrics: [
      { category: 'AllMetrics', enabled: true }
    ]
  }
}

output name string = vault.name
output uri string = vault.properties.vaultUri
