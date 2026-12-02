targetScope = 'resourceGroup'

param environmentName string
param location string
param tags object
param containerAppsEnvironmentId string

param identityId string
param identityClientId string
param keyVaultUri string

param image string
param sqlServerFqdn string
param sqlDatabaseName string
param blobEndpoint string

// All settings the API reads live in these two lists, so a new key is one line here.
var secretSettings = [
  { setting: 'Drive__Auth__SigningKey', secret: 'jwt-signing-key-current' }
  { setting: 'Drive__Auth__PreviousSigningKey', secret: 'jwt-signing-key-previous' }
]

var plainSettings = [
  { name: 'ASPNETCORE_ENVIRONMENT', value: 'Production' }
  { name: 'ASPNETCORE_HTTP_PORTS', value: '8080' }
  // Picks the user-assigned identity for DefaultAzureCredential.
  { name: 'AZURE_CLIENT_ID', value: identityClientId }
  {
    name: 'ConnectionStrings__drivedb'
    value: 'Server=tcp:${sqlServerFqdn},1433;Database=${sqlDatabaseName};Authentication=Active Directory Default;User Id=${identityClientId};Encrypt=True;TrustServerCertificate=False'
  }
  { name: 'ConnectionStrings__blobs', value: blobEndpoint }
  // Trusted-proxy settings for the client address behind cloudflared go here once the API names them.
]

var secretEnv = [for s in secretSettings: {
  name: s.setting
  secretRef: s.secret
}]

resource api 'Microsoft.App/containerApps@2025-01-01' = {
  name: 'ca-drive-api-${environmentName}'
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
      ingress: {
        external: false
        targetPort: 8080
        transport: 'auto'
        allowInsecure: false
      }
      secrets: [for s in secretSettings: {
        name: s.secret
        keyVaultUrl: '${keyVaultUri}secrets/${s.secret}'
        identity: identityId
      }]
    }
    template: {
      containers: [
        {
          name: 'api'
          image: image
          resources: {
            cpu: json('0.5')
            memory: '1Gi'
          }
          env: concat(plainSettings, secretEnv)
          probes: [
            {
              type: 'Liveness'
              httpGet: { path: '/alive', port: 8080 }
              periodSeconds: 30
            }
            {
              type: 'Readiness'
              httpGet: { path: '/health', port: 8080 }
              periodSeconds: 10
            }
            {
              type: 'Startup'
              httpGet: { path: '/health', port: 8080 }
              initialDelaySeconds: 5
              periodSeconds: 5
              failureThreshold: 12
            }
          ]
        }
      ]
      scale: {
        minReplicas: 1
        maxReplicas: 3
        rules: [
          {
            name: 'http'
            http: { metadata: { concurrentRequests: '50' } }
          }
        ]
      }
    }
  }
}

output name string = api.name
output fqdn string = api.properties.configuration.ingress.fqdn
