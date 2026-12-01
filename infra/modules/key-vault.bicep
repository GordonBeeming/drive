targetScope = 'resourceGroup'

param name string
param environmentName string
param location string
param tags object
param workspaceId string
param peSubnetId string
param keyVaultDnsZoneId string

@description('Identities that read every secret (the API and the ops job).')
param secretsUserPrincipalIds array

@description('Identity that reads only the tunnel token.')
param cloudflaredPrincipalId string

// Each secret is written only when its value is given. A routine deployment passes none and leaves
// the stored versions alone; the apps reference the secrets by name, so they do not care who wrote them.
@secure()
param cloudflareTunnelToken string = ''
@secure()
param jwtSigningKeyCurrent string = ''
@secure()
param jwtSigningKeyPrevious string = ''
@secure()
param bootstrapAdminEmail string = ''
@secure()
param bootstrapAdminPassword string = ''

var keyVaultSecretsUserRoleId = '4633458b-17de-408a-b874-0445c86b69e6'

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

// Scoped to one secret so a compromised tunnel container can read nothing else in the vault. The
// secret must exist to carry the assignment, so it is created on the deployment that writes the token
// and kept by later ones.
resource cloudflaredReadsToken 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (!empty(cloudflareTunnelToken)) {
  name: guid(tunnelToken.id, cloudflaredPrincipalId, keyVaultSecretsUserRoleId)
  scope: tunnelToken
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', keyVaultSecretsUserRoleId)
    principalId: cloudflaredPrincipalId
    principalType: 'ServicePrincipal'
  }
}

resource secretsUsers 'Microsoft.Authorization/roleAssignments@2022-04-01' = [for principalId in secretsUserPrincipalIds: {
  name: guid(vault.id, principalId, keyVaultSecretsUserRoleId)
  scope: vault
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', keyVaultSecretsUserRoleId)
    principalId: principalId
    principalType: 'ServicePrincipal'
  }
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
