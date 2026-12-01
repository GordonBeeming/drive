targetScope = 'resourceGroup'

param environmentName string
param location string
param tags object
param workspaceId string

@description('Resource id of the action group; empty creates alerts that only show in the portal.')
param actionGroupId string

param migrateJobName string
param sweepJobName string

// The queries match job names and these log lines because Container Apps does not expose job
// results as metrics. The migrator image must print the success line when the sweep finishes.
@description('Console line the sweep prints when a run finishes.')
param sweepSuccessMarker string = 'sweep completed'

@description('Reasons the platform records when a job execution fails or times out.')
param failureReasons array = ['BackoffLimitExceeded', 'DeadlineExceeded', 'Failed']

// isfuzzy keeps the rule valid in a workspace that has not received a row for these tables yet.
var sweepQuery = join([
  'union isfuzzy=true'
  '  (ContainerAppConsoleLogs | where Log has \'${sweepSuccessMarker}\' and (ContainerJobName has \'${sweepJobName}\' or ContainerAppName has \'${sweepJobName}\')),'
  '  (datatable(TimeGenerated: datetime, Log: string)[])'
  '| where TimeGenerated > ago(48h)'
  '| summarize SuccessCount = countif(Log has \'${sweepSuccessMarker}\')'
], '\n')

var quotedReasons = join(map(failureReasons, r => '\'${r}\''), ', ')

var migrateQuery = join([
  'union isfuzzy=true'
  '  (ContainerAppSystemLogs | where Reason in (${quotedReasons}) and (ContainerJobName has \'${migrateJobName}\' or ContainerAppName has \'${migrateJobName}\')),'
  '  (datatable(TimeGenerated: datetime, Reason: string)[])'
  '| where TimeGenerated > ago(15m)'
  '| summarize FailureCount = countif(isnotempty(Reason))'
], '\n')

var actions = empty(actionGroupId) ? [] : [actionGroupId]

resource sweepStale 'Microsoft.Insights/scheduledQueryRules@2023-03-15-preview' = {
  name: 'alert-drive-sweep-stale-${environmentName}'
  location: location
  tags: tags
  properties: {
    displayName: 'drive sweep has not succeeded in 48 hours (${environmentName})'
    severity: 2
    enabled: true
    scopes: [workspaceId]
    evaluationFrequency: 'PT1H'
    windowSize: 'P2D'
    // The tables are created lazily, so the first save can not validate against them.
    skipQueryValidation: true
    criteria: {
      allOf: [
        {
          query: sweepQuery
          timeAggregation: 'Total'
          metricMeasureColumn: 'SuccessCount'
          operator: 'LessThanOrEqual'
          threshold: 0
          failingPeriods: {
            numberOfEvaluationPeriods: 1
            minFailingPeriodsToAlert: 1
          }
        }
      ]
    }
    actions: {
      actionGroups: actions
    }
  }
}

resource migrateFailed 'Microsoft.Insights/scheduledQueryRules@2023-03-15-preview' = {
  name: 'alert-drive-migrate-failed-${environmentName}'
  location: location
  tags: tags
  properties: {
    displayName: 'drive migrate job failed (${environmentName})'
    severity: 1
    enabled: true
    scopes: [workspaceId]
    evaluationFrequency: 'PT5M'
    windowSize: 'PT15M'
    skipQueryValidation: true
    criteria: {
      allOf: [
        {
          query: migrateQuery
          timeAggregation: 'Total'
          metricMeasureColumn: 'FailureCount'
          operator: 'GreaterThan'
          threshold: 0
          failingPeriods: {
            numberOfEvaluationPeriods: 1
            minFailingPeriodsToAlert: 1
          }
        }
      ]
    }
    actions: {
      actionGroups: actions
    }
  }
}
