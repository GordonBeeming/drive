targetScope = 'resourceGroup'

param environmentName string
param location string
param tags object

@description('Where alerts are emailed. Leave empty to create no action group.')
param alertEmail string

resource workspace 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: 'log-drive-${environmentName}'
  location: location
  tags: tags
  properties: {
    sku: { name: 'PerGB2018' }
    retentionInDays: 30
  }
}

// Action groups are global resources; the location is always 'global'.
resource actionGroup 'Microsoft.Insights/actionGroups@2023-01-01' = if (!empty(alertEmail)) {
  name: 'ag-drive-${environmentName}'
  location: 'global'
  tags: tags
  properties: {
    groupShortName: 'drive'
    enabled: true
    emailReceivers: [
      {
        name: 'operator'
        emailAddress: alertEmail
        useCommonAlertSchema: true
      }
    ]
  }
}

output workspaceId string = workspace.id
output workspaceName string = workspace.name
output workspaceCustomerId string = workspace.properties.customerId
output workspaceCreatedAt string = workspace.properties.createdDate
output actionGroupId string = !empty(alertEmail) ? actionGroup.id : ''
