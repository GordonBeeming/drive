targetScope = 'resourceGroup'

param environmentName string
param location string
param tags object
param workspaceId string

@description('Resource id of the action group; empty creates alerts that only show in the portal.')
param actionGroupId string

param migrateJobName string
param cutoverJobName string
param sweepJobName string

// The queries match job names and these log lines because Container Apps does not expose job
// results as metrics. The marker is the start of the line Drive.Api.Migrator's SweepCommand logs when
// a run finishes; change one only together with the other.
@description('Console text the sweep prints when a run finishes.')
param sweepSuccessMarker string = 'Sweep done'

@description('Reasons the platform records when a job execution fails or times out.')
param failureReasons array = ['BackoffLimitExceeded', 'DeadlineExceeded', 'Failed']

// Both tables have a JobName column (checked against the Azure Monitor table reference), so these
// filters are valid. isfuzzy keeps the rule valid in a workspace that has not received a row for a table
// yet, but it also drops a leg whose column is wrong without saying so: if a column is ever renamed,
// the alert goes quiet, so confirm the queries return rows after the first run.
//
// A new environment has no successful sweep until the first nightly run, which would raise this alert
// straight after the first deployment. The query therefore reports a success until the job is older
// than the alert window, which gives the schedule at least one full run before silence counts.
@description('When the sweep job was created, as an ISO 8601 time. Taken from the job itself, so it does not move on later deployments.')
param sweepJobCreatedAt string

var sweepQuery = join([
  'union isfuzzy=true'
  '  (ContainerAppConsoleLogs | where Log has \'${sweepSuccessMarker}\' and JobName == \'${sweepJobName}\'),'
  '  (datatable(TimeGenerated: datetime, Log: string)[])'
  '| where TimeGenerated > ago(48h)'
  '| summarize Successes = countif(Log has \'${sweepSuccessMarker}\')'
  '| project SuccessCount = iff(now() < datetime(${sweepJobCreatedAt}) + 2d, 1, Successes)'
], '\n')

var quotedReasons = join(map(failureReasons, r => '\'${r}\''), ', ')

var migrateQuery = join([
  'union isfuzzy=true'
  '  (ContainerAppSystemLogs | where Reason in (${quotedReasons}) and JobName in (\'${migrateJobName}\', \'${cutoverJobName}\')),'
  '  (datatable(TimeGenerated: datetime, Reason: string)[])'
  '| where TimeGenerated > ago(15m)'
  '| summarize FailureCount = countif(isnotempty(Reason))'
], '\n')

var sweepFailedQuery = join([
  'union isfuzzy=true'
  '  (ContainerAppSystemLogs | where Reason in (${quotedReasons}) and JobName == \'${sweepJobName}\'),'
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

// The stale alert only fires after 48 hours without a success; this one names a failing run within minutes.
resource sweepFailed 'Microsoft.Insights/scheduledQueryRules@2023-03-15-preview' = {
  name: 'alert-drive-sweep-failed-${environmentName}'
  location: location
  tags: tags
  properties: {
    displayName: 'drive sweep job failed (${environmentName})'
    severity: 2
    enabled: true
    scopes: [workspaceId]
    evaluationFrequency: 'PT5M'
    windowSize: 'PT15M'
    skipQueryValidation: true
    criteria: {
      allOf: [
        {
          query: sweepFailedQuery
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
