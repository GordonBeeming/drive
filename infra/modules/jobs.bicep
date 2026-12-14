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

@description('Resource id of the identity that administers the SQL server. Only the grant job runs as it.')
param sqlAdminIdentityId string

@description('Client id of the SQL admin identity; the grant job signs in to the database as it.')
param sqlAdminIdentityClientId string

param apiIdentityName string
param apiIdentityClientId string
param opsIdentityName string
param opsIdentityClientId string

@description('Cron expression (UTC) for the nightly sweep.')
param sweepCron string

@description('Arguments of the stage that is safe while the previous API revision still runs (expand and backfill).')
param migrateArgs array = ['migrate']

@description('Arguments of the stage that must run only once no previous API revision is left (cutover).')
param cutoverArgs array = ['cutover']

var secretSettings = [
  { setting: 'DRIVE_BOOTSTRAP_ADMIN_EMAIL', secret: 'bootstrap-admin-email' }
  { setting: 'DRIVE_BOOTSTRAP_ADMIN_PASSWORD', secret: 'bootstrap-admin-password' }
]

var plainSettings = [
  { name: 'AZURE_CLIENT_ID', value: identityClientId }
  {
    name: 'ConnectionStrings__drivedb'
    value: 'Server=tcp:${sqlServerFqdn},1433;Database=${sqlDatabaseName};Authentication=Active Directory Default;User Id=${identityClientId};Encrypt=True;TrustServerCertificate=False'
  }
  { name: 'ConnectionStrings__blobs', value: blobEndpoint }
]

var secrets = [for s in secretSettings: {
  name: s.secret
  keyVaultUrl: '${keyVaultUri}secrets/${s.secret}'
  identity: identityId
}]

var secretEnv = [for s in secretSettings: {
  name: s.setting
  secretRef: s.secret
}]

var envVars = concat(plainSettings, secretEnv)

// The grant job needs no Key Vault secrets and no storage: it only creates the two database users.
var grantEnvVars = [
  { name: 'AZURE_CLIENT_ID', value: sqlAdminIdentityClientId }
  {
    name: 'ConnectionStrings__drivedb'
    value: 'Server=tcp:${sqlServerFqdn},1433;Database=${sqlDatabaseName};Authentication=Active Directory Default;User Id=${sqlAdminIdentityClientId};Encrypt=True;TrustServerCertificate=False'
  }
  { name: 'Drive__Grant__ApiIdentityName', value: apiIdentityName }
  { name: 'Drive__Grant__ApiIdentityClientId', value: apiIdentityClientId }
  { name: 'Drive__Grant__OpsIdentityName', value: opsIdentityName }
  { name: 'Drive__Grant__OpsIdentityClientId', value: opsIdentityClientId }
]

resource grant 'Microsoft.App/jobs@2025-01-01' = {
  name: 'job-drive-grant-${environmentName}'
  location: location
  tags: tags
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: { '${sqlAdminIdentityId}': {} }
  }
  properties: {
    environmentId: containerAppsEnvironmentId
    workloadProfileName: 'Consumption'
    configuration: {
      triggerType: 'Manual'
      replicaTimeout: 900
      // Every statement is a no-op when already done, but a person looks at why it failed before it runs again.
      replicaRetryLimit: 0
      manualTriggerConfig: {
        parallelism: 1
        replicaCompletionCount: 1
      }
    }
    template: {
      containers: [
        {
          name: 'grant'
          image: image
          args: ['grant']
          resources: {
            cpu: json('0.5')
            memory: '1Gi'
          }
          env: grantEnvVars
        }
      ]
    }
  }
}

resource migrate 'Microsoft.App/jobs@2025-01-01' = {
  name: 'job-drive-migrate-${environmentName}'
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
      triggerType: 'Manual'
      replicaTimeout: 900
      // A failed migration may have applied part of its work; a person decides whether to run it again.
      replicaRetryLimit: 0
      manualTriggerConfig: {
        parallelism: 1
        replicaCompletionCount: 1
      }
      secrets: secrets
    }
    template: {
      containers: [
        {
          name: 'migrate'
          image: image
          args: migrateArgs
          resources: {
            cpu: json('0.5')
            memory: '1Gi'
          }
          env: envVars
        }
      ]
    }
  }
}

resource cutover 'Microsoft.App/jobs@2025-01-01' = {
  name: 'job-drive-cutover-${environmentName}'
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
      triggerType: 'Manual'
      replicaTimeout: 900
      // The cutover is resumable, but a person looks at why it failed before it runs again.
      replicaRetryLimit: 0
      manualTriggerConfig: {
        parallelism: 1
        replicaCompletionCount: 1
      }
      secrets: secrets
    }
    template: {
      containers: [
        {
          name: 'cutover'
          image: image
          args: cutoverArgs
          resources: {
            cpu: json('0.5')
            memory: '1Gi'
          }
          env: envVars
        }
      ]
    }
  }
}

resource sweep 'Microsoft.App/jobs@2025-01-01' = {
  name: 'job-drive-sweep-${environmentName}'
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
      triggerType: 'Schedule'
      replicaTimeout: 3600
      // The next night's run repeats the work; the alert covers a run that keeps failing.
      replicaRetryLimit: 1
      scheduleTriggerConfig: {
        cronExpression: sweepCron
        parallelism: 1
        replicaCompletionCount: 1
      }
      secrets: secrets
    }
    template: {
      containers: [
        {
          name: 'sweep'
          image: image
          args: ['sweep']
          resources: {
            cpu: json('0.5')
            memory: '1Gi'
          }
          env: envVars
        }
      ]
    }
  }
}

output grantName string = grant.name
output migrateName string = migrate.name
output cutoverName string = cutover.name
output sweepName string = sweep.name
