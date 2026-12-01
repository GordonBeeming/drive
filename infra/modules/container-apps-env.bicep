targetScope = 'resourceGroup'

param environmentName string
param location string
param tags object
param workspaceId string
param appsSubnetId string

resource env 'Microsoft.App/managedEnvironments@2025-01-01' = {
  name: 'cae-drive-${environmentName}'
  location: location
  tags: tags
  properties: {
    // Console and system logs reach the workspace through the diagnostic setting below, which
    // avoids handing the workspace shared key to the environment.
    appLogsConfiguration: {
      destination: 'azure-monitor'
    }
    zoneRedundant: false
    vnetConfiguration: {
      infrastructureSubnetId: appsSubnetId
      internal: true
    }
    workloadProfiles: [
      {
        name: 'Consumption'
        workloadProfileType: 'Consumption'
      }
    ]
  }
}

resource diagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = {
  name: 'to-workspace'
  scope: env
  properties: {
    workspaceId: workspaceId
    // Dedicated tables (ContainerAppConsoleLogs, ContainerAppSystemLogs) instead of AzureDiagnostics.
    logAnalyticsDestinationType: 'Dedicated'
    logs: [
      { categoryGroup: 'allLogs', enabled: true }
    ]
    metrics: [
      { category: 'AllMetrics', enabled: true }
    ]
  }
}

output id string = env.id
output name string = env.name
output defaultDomain string = env.properties.defaultDomain
output staticIp string = env.properties.staticIp
