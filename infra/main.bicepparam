using './main.bicep'

param environmentName = 'dev'
param location = 'australiaeast'

// Optional: keep the generated suffix, or pin one so a redeploy into a new subscription keeps names.
// param uniqueSuffix = 'abc12'

param imageOwner = '<GITHUB_OWNER>'
param apiImageTag = '<API_IMAGE_TAG>'
param migratorImageTag = '<MIGRATOR_IMAGE_TAG>'
// Look it up with: docker buildx imagetools inspect cloudflare/cloudflared:<version>
param cloudflaredImageDigest = 'sha256:0000000000000000000000000000000000000000000000000000000000000000'

param sqlAdminObjectId = '<ENTRA_OBJECT_ID_OF_SQL_ADMIN>'
param sqlAdminLogin = '<SQL_ADMIN_UPN_OR_GROUP_NAME>'
param sqlAdminPrincipalType = 'User'
param sqlDatabaseSku = 'S1'

param enableDefenderForStorage = false
param alertEmail = ''

// Secrets come from environment variables so none of them is ever written to a file. The defaults
// only let the file compile; a deployment with a default still in place stores that text as the secret.
param cloudflareTunnelToken = readEnvironmentVariable('DRIVE_CLOUDFLARE_TUNNEL_TOKEN', '<SUPPLIED_AT_DEPLOY_TIME>')
param jwtSigningKeyCurrent = readEnvironmentVariable('DRIVE_JWT_SIGNING_KEY_CURRENT', '<SUPPLIED_AT_DEPLOY_TIME>')
param jwtSigningKeyPrevious = readEnvironmentVariable('DRIVE_JWT_SIGNING_KEY_PREVIOUS', '<SUPPLIED_AT_DEPLOY_TIME>')
param bootstrapAdminEmail = readEnvironmentVariable('DRIVE_BOOTSTRAP_ADMIN_EMAIL', '<SUPPLIED_AT_DEPLOY_TIME>')
param bootstrapAdminPassword = readEnvironmentVariable('DRIVE_BOOTSTRAP_ADMIN_PASSWORD', '<SUPPLIED_AT_DEPLOY_TIME>')
