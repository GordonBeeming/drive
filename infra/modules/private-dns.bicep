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

resource zoneResources 'Microsoft.Network/privateDnsZones@2020-06-01' = [for zone in items(zones): {
  name: zone.value
  location: 'global'
  tags: tags
}]

resource links 'Microsoft.Network/privateDnsZones/virtualNetworkLinks@2020-06-01' = [for (zone, i) in items(zones): {
  parent: zoneResources[i]
  name: 'link-vnet'
  location: 'global'
  tags: tags
  properties: {
    registrationEnabled: false
    virtualNetwork: { id: vnetId }
  }
}]

output sqlZoneId string = zoneResources[0].id
output blobZoneId string = zoneResources[1].id
output keyVaultZoneId string = zoneResources[2].id
