targetScope = 'resourceGroup'

param name string
param environmentName string
param location string
param tags object
param workspaceId string
param peSubnetId string
param sqlDnsZoneId string

@description('Client id of the managed identity that administers the server. For an application or managed identity the administrator is identified by its application (client) id, not its object id; a user or group would be its object id.')
param adminClientId string

@description('Name of the admin managed identity.')
param adminLogin string

@description('DTU tier of the database.')
@allowed(['Basic', 'S0', 'S1', 'S2', 'S3', 'S4', 'S6', 'S7', 'S9', 'S12'])
param databaseSku string

@description('Name of the database.')
param databaseName string = 'drivedb'

resource server 'Microsoft.Sql/servers@2023-08-01' = {
  name: name
  location: location
  tags: tags
  properties: {
    minimalTlsVersion: '1.2'
    publicNetworkAccess: 'Disabled'
    restrictOutboundNetworkAccess: 'Enabled'
    administrators: {
      administratorType: 'ActiveDirectory'
      azureADOnlyAuthentication: true
      login: adminLogin
      principalType: 'Application'
      sid: adminClientId
      tenantId: subscription().tenantId
    }
  }
}

// The server's own administrators block only applies when the server is created or replaced. This child
// resource is what moves the admin on a server that already exists with someone else as admin.
resource admin 'Microsoft.Sql/servers/administrators@2023-08-01' = {
  parent: server
  name: 'ActiveDirectory'
  properties: {
    administratorType: 'ActiveDirectory'
    login: adminLogin
    sid: adminClientId
    tenantId: subscription().tenantId
  }
}

resource database 'Microsoft.Sql/servers/databases@2023-08-01' = {
  parent: server
  name: databaseName
  location: location
  tags: tags
  sku: {
    name: databaseSku
    tier: databaseSku == 'Basic' ? 'Basic' : 'Standard'
  }
  properties: {
    collation: 'SQL_Latin1_General_CP1_CI_AS'
    zoneRedundant: false
  }
}

resource audit 'Microsoft.Sql/servers/auditingSettings@2023-08-01' = {
  parent: server
  name: 'default'
  properties: {
    state: 'Enabled'
    isAzureMonitorTargetEnabled: true
  }
}

module endpoint 'private-endpoint.bicep' = {
  name: 'pe-${name}'
  params: {
    name: 'pe-drive-sql-${environmentName}'
    location: location
    tags: tags
    subnetId: peSubnetId
    targetResourceId: server.id
    groupId: 'sqlServer'
    dnsZoneId: sqlDnsZoneId
  }
}

resource databaseDiagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = {
  name: 'to-workspace'
  scope: database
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

// Server-level audit events are emitted by the master database, not by the user database.
resource master 'Microsoft.Sql/servers/databases@2023-08-01' existing = {
  parent: server
  name: 'master'
}

resource masterDiagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = {
  name: 'to-workspace'
  scope: master
  dependsOn: [audit]
  properties: {
    workspaceId: workspaceId
    logs: [
      { category: 'SQLSecurityAuditEvents', enabled: true }
    ]
  }
}

output name string = server.name
output fqdn string = server.properties.fullyQualifiedDomainName
output databaseName string = database.name
