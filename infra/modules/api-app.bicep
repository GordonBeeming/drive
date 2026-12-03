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

@description('Address ranges whose CF-Connecting-IP header the API believes when it works out the client address for rate limiting.')
param trustedProxyCidrs array

// All settings the API reads live in these two lists, so a new key is one line here.
var secretSettings = [
  { setting: 'Drive__Auth__SigningKey', secret: 'jwt-signing-key-current' }
  { setting: 'Drive__Auth__PreviousSigningKey', secret: 'jwt-signing-key-previous' }
  { setting: 'Drive__Auth__RefreshDerivationKey', secret: 'refresh-derivation-key-current' }
  { setting: 'Drive__Auth__PreviousRefreshDerivationKey', secret: 'refresh-derivation-key-previous' }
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
]

// Names bind to DriveOptions (the Drive section) in Drive.Api; a wrong key fails at startup or is ignored,
// so a test in the API project compares this list with the options.
var trustedProxyEnv = [for (cidr, i) in trustedProxyCidrs: {
  name: 'Drive__RateLimit__TrustedProxies__${i}'
  value: cidr
}]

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
          env: concat(plainSettings, trustedProxyEnv, secretEnv)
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
