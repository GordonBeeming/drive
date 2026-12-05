// Deployed into the Network Watcher's resource group: the watcher is a per-subscription,
// per-region singleton that Azure creates on its own, normally in NetworkWatcherRG.
// see https://learn.microsoft.com/en-us/azure/network-watcher/vnet-flow-logs-overview
targetScope = 'resourceGroup'

param networkWatcherName string
param name string
param location string
param tags object
param vnetId string
param storageAccountId string
param workspaceResourceId string
param workspaceCustomerId string
param retentionDays int

resource networkWatcher 'Microsoft.Network/networkWatchers@2024-05-01' existing = {
  name: networkWatcherName
}

resource flowLog 'Microsoft.Network/networkWatchers/flowLogs@2024-05-01' = {
  parent: networkWatcher
  name: name
  location: location
  tags: tags
  properties: {
    targetResourceId: vnetId
    storageId: storageAccountId
    enabled: true
    format: {
      type: 'JSON'
      version: 2
    }
    retentionPolicy: {
      days: retentionDays
      enabled: retentionDays > 0
    }
    flowAnalyticsConfiguration: {
      networkWatcherFlowAnalyticsConfiguration: {
        enabled: true
        workspaceId: workspaceCustomerId
        workspaceRegion: location
        workspaceResourceId: workspaceResourceId
        trafficAnalyticsInterval: 60
      }
    }
  }
}
