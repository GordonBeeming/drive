// NSG rules for the Container Apps subnet follow Microsoft's list for workload profiles environments
// in a custom VNet:
// see https://learn.microsoft.com/en-us/azure/container-apps/firewall-integration
// Every NSG ends in an explicit deny in both directions, so the default AllowVnet and AllowInternet
// rules (priority 65000+) never apply.

targetScope = 'resourceGroup'

@description('Short environment name used in resource names.')
param environmentName string

param location string
param tags object

@description('Address space of the VNet. Subnets are carved from it: /26 for apps, /28 for each private endpoint subnet.')
param vnetAddressPrefix string

@description('Log Analytics workspace that receives NSG and VNet diagnostics.')
param workspaceId string

// The apps subnet sits at the start of the range; the three /28 private endpoint subnets follow it.
var appsPrefix = cidrSubnet(vnetAddressPrefix, 26, 0)
var peSqlPrefix = cidrSubnet(vnetAddressPrefix, 28, 4)
var peBlobPrefix = cidrSubnet(vnetAddressPrefix, 28, 5)
var peKvPrefix = cidrSubnet(vnetAddressPrefix, 28, 6)

var azureDnsAddress = '168.63.129.16'

// Container Apps allocates its ingress port from this range when an app is created, so the load
// balancer probe rule needs the whole range.
var lbProbePorts = '30000-32767'

var appsInboundRules = [
  {
    name: 'allow-vnet-http-https-in'
    priority: 100
    direction: 'Inbound'
    protocol: 'Tcp'
    sourceAddressPrefix: 'VirtualNetwork'
    destinationAddressPrefix: appsPrefix
    destinationPortRanges: ['80', '443', '31080', '31443']
  }
  {
    name: 'allow-lb-probe-in'
    priority: 110
    direction: 'Inbound'
    protocol: 'Tcp'
    sourceAddressPrefix: 'AzureLoadBalancer'
    destinationAddressPrefix: appsPrefix
    destinationPortRanges: [lbProbePorts]
  }
  {
    // The environment's own components talk to each other inside the subnet.
    name: 'allow-apps-subnet-in'
    priority: 120
    direction: 'Inbound'
    protocol: '*'
    sourceAddressPrefix: appsPrefix
    destinationAddressPrefix: appsPrefix
    destinationPortRanges: ['*']
  }
  {
    name: 'deny-all-in'
    access: 'Deny'
    priority: 4096
    direction: 'Inbound'
    protocol: '*'
    sourceAddressPrefix: '*'
    destinationAddressPrefix: '*'
    destinationPortRanges: ['*']
  }
]

var appsOutboundRules = [
  {
    name: 'allow-apps-subnet-out'
    priority: 100
    direction: 'Outbound'
    protocol: '*'
    sourceAddressPrefix: appsPrefix
    destinationAddressPrefix: appsPrefix
    destinationPortRanges: ['*']
  }
  {
    name: 'allow-pe-sql-out'
    priority: 110
    direction: 'Outbound'
    protocol: 'Tcp'
    sourceAddressPrefix: appsPrefix
    destinationAddressPrefix: peSqlPrefix
    destinationPortRanges: ['1433']
  }
  {
    name: 'allow-pe-blob-out'
    priority: 120
    direction: 'Outbound'
    protocol: 'Tcp'
    sourceAddressPrefix: appsPrefix
    destinationAddressPrefix: peBlobPrefix
    destinationPortRanges: ['443']
  }
  {
    name: 'allow-pe-kv-out'
    priority: 130
    direction: 'Outbound'
    protocol: 'Tcp'
    sourceAddressPrefix: appsPrefix
    destinationAddressPrefix: peKvPrefix
    destinationPortRanges: ['443']
  }
  {
    name: 'allow-entra-id-out'
    priority: 200
    direction: 'Outbound'
    protocol: 'Tcp'
    sourceAddressPrefix: appsPrefix
    destinationAddressPrefix: 'AzureActiveDirectory'
    destinationPortRanges: ['443']
  }
  {
    name: 'allow-azure-monitor-out'
    priority: 210
    direction: 'Outbound'
    protocol: 'Tcp'
    sourceAddressPrefix: appsPrefix
    destinationAddressPrefix: 'AzureMonitor'
    destinationPortRanges: ['443']
  }
  {
    name: 'allow-mcr-out'
    priority: 220
    direction: 'Outbound'
    protocol: 'Tcp'
    sourceAddressPrefix: appsPrefix
    destinationAddressPrefix: 'MicrosoftContainerRegistry'
    destinationPortRanges: ['443']
  }
  {
    // Dependency of the MicrosoftContainerRegistry tag.
    name: 'allow-front-door-first-party-out'
    priority: 230
    direction: 'Outbound'
    protocol: 'Tcp'
    sourceAddressPrefix: appsPrefix
    destinationAddressPrefix: 'AzureFrontDoor.FirstParty'
    destinationPortRanges: ['443']
  }
  {
    // ghcr.io and the cloudflared image registry have no service tag.
    name: 'allow-internet-https-out'
    priority: 300
    direction: 'Outbound'
    protocol: 'Tcp'
    sourceAddressPrefix: appsPrefix
    destinationAddressPrefix: 'Internet'
    destinationPortRanges: ['443']
  }
  {
    // cloudflared dials Cloudflare on 7844 over QUIC (UDP) and falls back to HTTP/2 (TCP).
    // Cloudflare publishes no service tag, so the destination is the Internet.
    name: 'allow-cloudflared-7844-out'
    priority: 310
    direction: 'Outbound'
    protocol: '*'
    sourceAddressPrefix: appsPrefix
    destinationAddressPrefix: 'Internet'
    destinationPortRanges: ['7844']
  }
  {
    // Denying this address breaks the environment.
    name: 'allow-azure-dns-out'
    priority: 320
    direction: 'Outbound'
    protocol: '*'
    sourceAddressPrefix: appsPrefix
    destinationAddressPrefix: azureDnsAddress
    destinationPortRanges: ['53']
  }
  {
    name: 'deny-all-out'
    access: 'Deny'
    priority: 4096
    direction: 'Outbound'
    protocol: '*'
    sourceAddressPrefix: '*'
    destinationAddressPrefix: '*'
    destinationPortRanges: ['*']
  }
]

// A private endpoint subnet only ever answers the apps subnet on the target service's port.
func peRules(appsPrefix string, port string, peName string) array => [
  {
    name: 'allow-apps-${peName}-in'
    priority: 100
    direction: 'Inbound'
    protocol: 'Tcp'
    sourceAddressPrefix: appsPrefix
    destinationAddressPrefix: '*'
    destinationPortRanges: [port]
  }
  {
    name: 'deny-all-in'
    access: 'Deny'
    priority: 4096
    direction: 'Inbound'
    protocol: '*'
    sourceAddressPrefix: '*'
    destinationAddressPrefix: '*'
    destinationPortRanges: ['*']
  }
  {
    name: 'deny-all-out'
    access: 'Deny'
    priority: 4096
    direction: 'Outbound'
    protocol: '*'
    sourceAddressPrefix: '*'
    destinationAddressPrefix: '*'
    destinationPortRanges: ['*']
  }
]

// Subnets look their group up by these names, not by position in nsgs, so reordering the list below can
// not attach one subnet's rules to another.
var nsgNames = {
  apps: 'nsg-drive-apps-${environmentName}'
  peSql: 'nsg-drive-pe-sql-${environmentName}'
  peBlob: 'nsg-drive-pe-blob-${environmentName}'
  peKv: 'nsg-drive-pe-kv-${environmentName}'
}

var nsgs = [
  {
    key: 'apps'
    name: nsgNames.apps
    rules: concat(appsInboundRules, appsOutboundRules)
  }
  {
    key: 'pe-sql'
    name: nsgNames.peSql
    rules: peRules(appsPrefix, '1433', 'sql')
  }
  {
    key: 'pe-blob'
    name: nsgNames.peBlob
    rules: peRules(appsPrefix, '443', 'blob')
  }
  {
    key: 'pe-kv'
    name: nsgNames.peKv
    rules: peRules(appsPrefix, '443', 'kv')
  }
]

resource nsgResources 'Microsoft.Network/networkSecurityGroups@2024-05-01' = [for nsg in nsgs: {
  name: nsg.name
  location: location
  tags: tags
  properties: {
    securityRules: [for rule in nsg.rules: {
      name: rule.name
      properties: {
        access: rule.?access ?? 'Allow'
        priority: rule.priority
        direction: rule.direction
        protocol: rule.protocol
        sourcePortRange: '*'
        sourceAddressPrefix: rule.sourceAddressPrefix
        destinationAddressPrefix: rule.destinationAddressPrefix
        // Azure accepts "any port" only as the single range '*'; the list form refuses it.
        destinationPortRange: rule.destinationPortRanges == ['*'] ? '*' : null
        destinationPortRanges: rule.destinationPortRanges == ['*'] ? [] : rule.destinationPortRanges
      }
    }]
  }
}]

resource vnet 'Microsoft.Network/virtualNetworks@2024-05-01' = {
  name: 'vnet-drive-${environmentName}'
  // resourceId() below names the groups without referencing them, so the dependency is stated.
  dependsOn: [nsgResources]
  location: location
  tags: tags
  properties: {
    addressSpace: {
      addressPrefixes: [vnetAddressPrefix]
    }
    subnets: [
      {
        name: 'snet-apps'
        properties: {
          addressPrefix: appsPrefix
          networkSecurityGroup: { id: resourceId('Microsoft.Network/networkSecurityGroups', nsgNames.apps) }
          delegations: [
            {
              name: 'Microsoft.App.environments'
              properties: { serviceName: 'Microsoft.App/environments' }
            }
          ]
        }
      }
      {
        name: 'snet-pe-sql'
        properties: {
          addressPrefix: peSqlPrefix
          networkSecurityGroup: { id: resourceId('Microsoft.Network/networkSecurityGroups', nsgNames.peSql) }
          // Enabled so the NSG applies to private endpoint traffic.
          privateEndpointNetworkPolicies: 'Enabled'
        }
      }
      {
        name: 'snet-pe-blob'
        properties: {
          addressPrefix: peBlobPrefix
          networkSecurityGroup: { id: resourceId('Microsoft.Network/networkSecurityGroups', nsgNames.peBlob) }
          privateEndpointNetworkPolicies: 'Enabled'
        }
      }
      {
        name: 'snet-pe-kv'
        properties: {
          addressPrefix: peKvPrefix
          networkSecurityGroup: { id: resourceId('Microsoft.Network/networkSecurityGroups', nsgNames.peKv) }
          privateEndpointNetworkPolicies: 'Enabled'
        }
      }
    ]
  }
}

resource nsgDiagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = [for (nsg, i) in nsgs: {
  name: 'to-workspace'
  scope: nsgResources[i]
  properties: {
    workspaceId: workspaceId
    logs: [
      { categoryGroup: 'allLogs', enabled: true }
    ]
  }
}]

resource vnetDiagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = {
  name: 'to-workspace'
  scope: vnet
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

output vnetId string = vnet.id
output vnetName string = vnet.name
output appsSubnetPrefix string = appsPrefix
output appsSubnetId string = '${vnet.id}/subnets/snet-apps'
output peSqlSubnetId string = '${vnet.id}/subnets/snet-pe-sql'
output peBlobSubnetId string = '${vnet.id}/subnets/snet-pe-blob'
output peKvSubnetId string = '${vnet.id}/subnets/snet-pe-kv'
