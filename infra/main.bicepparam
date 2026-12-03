using './main.bicep'

param environmentName = 'dev'
param location = 'australiaeast'

// Optional: keep the generated suffix, or pin one so a redeploy into a new subscription keeps names.
// param uniqueSuffix = 'abc12'

param imageOwner = '<GITHUB_OWNER>'
// Images are pinned by digest: docker buildx imagetools inspect ghcr.io/<owner>/drive-api:<version>
param apiImageDigest = 'sha256:0000000000000000000000000000000000000000000000000000000000000000'
param migratorImageDigest = 'sha256:0000000000000000000000000000000000000000000000000000000000000000'
// Look it up with: docker buildx imagetools inspect cloudflare/cloudflared:<version>
param cloudflaredImageDigest = 'sha256:0000000000000000000000000000000000000000000000000000000000000000'

param sqlAdminObjectId = '<ENTRA_OBJECT_ID_OF_SQL_ADMIN>'
param sqlAdminLogin = '<SQL_ADMIN_UPN_OR_GROUP_NAME>'
param sqlAdminPrincipalType = 'User'
param sqlDatabaseSku = 'S1'

param enableDefenderForStorage = false
param alertEmail = ''

// Optional: ranges the API trusts besides the apps subnet (docs/deploy.md, first-deployment checklist).
// param additionalTrustedProxyCidrs = []

// Secrets come from environment variables so none of them is ever written to a file. A variable that
// is unset or empty means "leave the stored secret alone": routine deployments set none, the first
// deployment sets all seven, and a rotation sets only the one being rotated.
param cloudflareTunnelToken = readEnvironmentVariable('DRIVE_CLOUDFLARE_TUNNEL_TOKEN', '')
param jwtSigningKeyCurrent = readEnvironmentVariable('DRIVE_JWT_SIGNING_KEY_CURRENT', '')
param jwtSigningKeyPrevious = readEnvironmentVariable('DRIVE_JWT_SIGNING_KEY_PREVIOUS', '')
param refreshDerivationKeyCurrent = readEnvironmentVariable('DRIVE_REFRESH_DERIVATION_KEY_CURRENT', '')
param refreshDerivationKeyPrevious = readEnvironmentVariable('DRIVE_REFRESH_DERIVATION_KEY_PREVIOUS', '')
param bootstrapAdminEmail = readEnvironmentVariable('DRIVE_BOOTSTRAP_ADMIN_EMAIL', '')
param bootstrapAdminPassword = readEnvironmentVariable('DRIVE_BOOTSTRAP_ADMIN_PASSWORD', '')
