targetScope = 'resourceGroup'

param tags object
param vnetId string

// Zone names come from the cloud environment so a sovereign cloud gets its own suffixes.
var zones = {
  sql: 'privatelink${environment().suffixes.sqlServerHostname}'
  blob: 'privatelink.blob.${environment().suffixes.storage}'
  // Key Vault's private link zone is not derived from keyvaultDns.
  keyVault: 'privatelink.vaultcore.azure.net'
}

// One named resource per zone, so each output is tied to its zone by name. Looping over the object
// would index the zones in key order (blob, keyVault, sql), not the order written above.
resource sqlZone 'Microsoft.Network/privateDnsZones@2020-06-01' = {
  name: zones.sql
  location: 'global'
  tags: tags
}

resource blobZone 'Microsoft.Network/privateDnsZones@2020-06-01' = {
  name: zones.blob
  location: 'global'
  tags: tags
}

resource keyVaultZone 'Microsoft.Network/privateDnsZones@2020-06-01' = {
  name: zones.keyVault
  location: 'global'
  tags: tags
}

resource sqlLink 'Microsoft.Network/privateDnsZones/virtualNetworkLinks@2020-06-01' = {
  parent: sqlZone
  name: 'link-vnet'
  location: 'global'
  tags: tags
  properties: {
    registrationEnabled: false
    virtualNetwork: { id: vnetId }
  }
}

resource blobLink 'Microsoft.Network/privateDnsZones/virtualNetworkLinks@2020-06-01' = {
  parent: blobZone
  name: 'link-vnet'
  location: 'global'
  tags: tags
  properties: {
    registrationEnabled: false
    virtualNetwork: { id: vnetId }
  }
}

resource keyVaultLink 'Microsoft.Network/privateDnsZones/virtualNetworkLinks@2020-06-01' = {
  parent: keyVaultZone
  name: 'link-vnet'
  location: 'global'
  tags: tags
  properties: {
    registrationEnabled: false
    virtualNetwork: { id: vnetId }
  }
}

output sqlZoneId string = sqlZone.id
output blobZoneId string = blobZone.id
output keyVaultZoneId string = keyVaultZone.id
