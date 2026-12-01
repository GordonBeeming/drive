targetScope = 'resourceGroup'

param environmentName string
param location string
param tags object
param containerAppsEnvironmentId string
param identityId string
param keyVaultUri string

@description('Image digest such as sha256:..., so the tunnel client only changes when this value does.')
@minLength(71)
@maxLength(71)
param imageDigest string

resource tunnel 'Microsoft.App/containerApps@2025-01-01' = {
  name: 'ca-drive-cloudflared-${environmentName}'
  location: location
  tags: tags
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: { '${identityId}': {} }
  }
  properties: {
    environmentId: containerAppsEnvironmentId
    workloadProfileName: 'Consumption'
    configuration: {
      activeRevisionsMode: 'Single'
      secrets: [
        {
          name: 'tunnel-token'
          keyVaultUrl: '${keyVaultUri}secrets/cloudflare-tunnel-token'
          identity: identityId
        }
      ]
    }
    template: {
      containers: [
        {
          name: 'cloudflared'
          image: 'docker.io/cloudflare/cloudflared@${imageDigest}'
          command: ['cloudflared']
          args: ['tunnel', '--no-autoupdate', 'run']
          resources: {
            cpu: json('0.25')
            memory: '0.5Gi'
          }
          env: [
            { name: 'TUNNEL_TOKEN', secretRef: 'tunnel-token' }
          ]
        }
      ]
      // Two connectors on one token would split traffic across duplicate tunnels.
      scale: {
        minReplicas: 1
        maxReplicas: 1
      }
    }
  }
}

output name string = tunnel.name
