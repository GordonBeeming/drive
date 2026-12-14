targetScope = 'resourceGroup'

param environmentName string
param location string
param tags object

// Separate identities so each workload holds only the rights it needs: the API can not change the
// schema, cloudflared can read exactly one secret, and only the grant job holds the SQL server's admin rights.
resource api 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: 'id-drive-api-${environmentName}'
  location: location
  tags: tags
}

resource ops 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: 'id-drive-ops-${environmentName}'
  location: location
  tags: tags
}

resource cloudflared 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: 'id-drive-cloudflared-${environmentName}'
  location: location
  tags: tags
}

resource sqlAdmin 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: 'id-drive-sqladmin-${environmentName}'
  location: location
  tags: tags
}

output api object = {
  id: api.id
  name: api.name
  principalId: api.properties.principalId
  clientId: api.properties.clientId
}
output ops object = {
  id: ops.id
  name: ops.name
  principalId: ops.properties.principalId
  clientId: ops.properties.clientId
}
output cloudflared object = {
  id: cloudflared.id
  name: cloudflared.name
  principalId: cloudflared.properties.principalId
  clientId: cloudflared.properties.clientId
}
output sqlAdmin object = {
  id: sqlAdmin.id
  name: sqlAdmin.name
  principalId: sqlAdmin.properties.principalId
  clientId: sqlAdmin.properties.clientId
}
