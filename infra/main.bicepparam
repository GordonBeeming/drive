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

// Optional: ranges the API trusts as the ingress proxy besides the apps subnet. After the first
// deployment, correct this from the peer address the API logs (docs/deploy.md, first-deployment checklist).
// param trustedProxyPlatformCidrs = ['100.100.0.0/17', '100.100.128.0/19', '100.100.160.0/19', '100.100.192.0/19']

// Secrets come from environment variables so none of them is ever written to a file. A variable that
// is unset or empty means "leave the stored secret alone": routine deployments set none, the first
// deployment sets all five, and a rotation sets only the one being rotated.
param cloudflareTunnelToken = readEnvironmentVariable('DRIVE_CLOUDFLARE_TUNNEL_TOKEN', '')
param jwtSigningKeyCurrent = readEnvironmentVariable('DRIVE_JWT_SIGNING_KEY_CURRENT', '')
param jwtSigningKeyPrevious = readEnvironmentVariable('DRIVE_JWT_SIGNING_KEY_PREVIOUS', '')
param bootstrapAdminEmail = readEnvironmentVariable('DRIVE_BOOTSTRAP_ADMIN_EMAIL', '')
param bootstrapAdminPassword = readEnvironmentVariable('DRIVE_BOOTSTRAP_ADMIN_PASSWORD', '')
