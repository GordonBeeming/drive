# Releasing drive

Three workflows do the work: `ci.yml` on every pull request and push to main, `release.yml` when a version tag is pushed, and `deploy.yml` when you start it by hand.

## Cut a release

1. Make sure `main` is green.
2. Tag and push: `git tag v1.2.3 && git push origin v1.2.3`. Versions are `MAJOR.MINOR.PATCH` with no suffix, because the cask version is the tag.
   Alternatively run the Release workflow from `main` with the version as input; it creates the tag on that commit.
3. `release.yml` then runs these jobs:
   - `version` binds the version to the commit: the tag `v1.2.3` must not exist or must already point at this commit, and a dispatched release creates the tag before anything is published. Tags are never moved, so a version can't be released from two different commits.
   - `images` builds and pushes `ghcr.io/<owner>/drive-api` and `ghcr.io/<owner>/drive-migrator`, each tagged `1.2.3` and `latest`, with a signed provenance attestation. If the `1.2.3` tag already exists (a re-run for the same commit), the existing image is reused instead of pushed again, and a missing attestation on it is created only when the image's own labels say this build made it for this commit and version. An attestation for another commit, or no attestation and labels that do not match, fails the job instead of certifying the digest (`scripts/existing-image-state.sh`). Every image, new or reused, must pass `gh attestation verify` with this repository, `release.yml` as signer and the release commit as source before the job ends. `latest` only points at the newest build for people who want to try it; nothing in the deploy path reads it.
   - `cli` publishes the Native AOT `drive` binary for osx-arm64 and osx-x64.
   - `macos` joins the two into one universal binary, builds `Drive.app`, embeds the binary, signs, notarizes, staples, wraps it in a DMG, notarizes the DMG, and verifies it.
   - `release` creates the GitHub release with `Drive-1.2.3.dmg` and `SHA256SUMS`. If the release already exists it only accepts a DMG with identical bytes; assets are never replaced.
   - `cask` checks that the published DMG matches the notarized one, renders `packaging/drive.rb.in` and pushes `Casks/drive.rb` to the tap.
4. Deploy to Azure separately (below). Releasing never touches Azure.

If a job fails part way, fix the cause and re-run the failed jobs. The tap push is safe to repeat (an unchanged cask pushes nothing). Rebuilding a version whose release already exists fails at the `release` job, because a notarized rebuild never has identical bytes; cut a new version instead.

## Deploy

Run the Deploy workflow from `main` (any other branch is skipped), pick the environment and give a released version. Leave `set_secrets` off for a routine deploy: no secret parameters are sent and Key Vault is untouched. Tick it to write or rotate the Key Vault secrets: the five secrets above that have a value are passed to Bicep (each becomes the parameter named in camelCase, for example `JWT_SIGNING_KEY_CURRENT` to `jwtSigningKeyCurrent`), the others are left alone, and the run fails if none is set. The what-if summary lists only the change type and resource id of each resource, never parameter values. The job:

1. Resolves the version tag of each image to a digest once, verifies the digest's provenance attestation was signed by `release.yml` of this repository for the commit the version tag points at, and writes both digests to the job summary. Everything after this step uses digests (`name@sha256:...`), never tags.
2. Logs in to Azure with OIDC. The federated credential's subject is `repo:<owner>/drive:environment:<environment>`.
3. Runs `az deployment sub what-if` and writes the changes to the job summary, then `az deployment sub create`. Bicep is given the digests that are already running, so it never rolls the API. The migrator digest it keeps is the sweep job's, because the rollout script only moves the sweep job after a successful migration. If the installed images can't be read as digests (a failed lookup, a tag-form image), the job stops and says how to pin them by hand; only a first-ever deployment, with no earlier deployment record, uses the new digests. The first deployment creates the API before the schema exists, so the rollout script always creates a new revision (`--revision-suffix`) once the migration has succeeded.
4. Runs `scripts/deploy-migrate-and-roll.sh`: points the `migrate` job at the new migrator image, starts it, and polls the execution until it ends or `MIGRATE_TIMEOUT_SECONDS` (900) passes. On failure it prints the job's logs from Log Analytics and exits non-zero without touching the API. On success it moves the nightly `sweep` job to the same image, then updates the API container app and waits for the new revision to be provisioned, running and healthy. Only then does it start the same job again with `--args cutover`, which makes the node name key unique and drops the old index; the first execution only adds and fills, so the revision still serving while it ran keeps working. A cutover that fails or times out exits 3 and leaves a working system (the API is serving on the expanded schema); run it again.
5. Calls `https://<API_PUBLIC_HOSTNAME>/health` through the public hostname, retrying for about a minute.

A timeout leaves the execution running. Check it in the portal before deploying again, because two executions at once is exactly what the concurrency group is there to avoid.

## Secrets and variables

Names only. Values live in the password manager and are set by hand.

Repository environment `release` (signing and tap jobs run in it, so a protection rule there gates every release):

| Secret | What it is |
| --- | --- |
| `DEVELOPER_ID_CERTIFICATE` | Base64 of the Developer ID Application certificate and key exported as `.p12` |
| `DEVELOPER_ID_PASSWORD` | Password set on that `.p12` |
| `APPLE_ID` | Apple ID used for notarization |
| `APPLE_TEAM_ID` | 10 character team id; also written into `macos/Local.xcconfig` for the build |
| `APPLE_APP_PASSWORD` | App-specific password for that Apple ID |
| `HOMEBREW_TAP_DEPLOY_KEY` | Private half of the tap deploy key, see below |

| Variable | What it is |
| --- | --- |
| `CASK_MIN_MACOS` | Optional. Minimum macOS as a Homebrew symbol name, default `sonoma` |

One environment per deploy target (`dev`, `uat`, `prod`; the name you pick is what the OIDC subject carries):

| Name | Kind | What it is |
| --- | --- | --- |
| `AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID` | secret | The app registration and subscription the federated credential belongs to |
| `CLOUDFLARE_TUNNEL_TOKEN`, `JWT_SIGNING_KEY_CURRENT`, `JWT_SIGNING_KEY_PREVIOUS`, `BOOTSTRAP_ADMIN_EMAIL`, `BOOTSTRAP_ADMIN_PASSWORD` | secret | Optional. Only read when a deploy is started with `set_secrets` ticked; see below |
| `AZURE_LOCATION` | variable | Region for the subscription-scope deployment |
| `API_PUBLIC_HOSTNAME` | variable | Cloudflare route hostname for the smoke check, no scheme (created by hand, not by Bicep) |
| `BICEP_PARAMETERS_FILE` | variable | Repo path to a JSON parameters file with the non-secret parameters: `environmentName`, `sqlAdminObjectId`, `sqlAdminLogin`, `cloudflaredImageDigest` |

The resource group, API app, migrate job and Log Analytics workspace id are read from the deployment outputs (`resourceGroupName`, `apiAppName`, `migrateJobName`, `sweepJobName`, `logAnalyticsWorkspaceCustomerId`), so none is configured here.

`main.bicep` must also accept `imageOwner`, `apiImageDigest` and `migratorImageDigest`, which the workflow supplies. The secure parameters are written to a private temporary file, never the command line, and the file is deleted after the deployment.

CI uses no secrets and runs safely on fork pull requests.

## Protect the repository

The workflows check these things themselves, but only repository settings stop a branch from editing the workflow. Set them once, with `OWNER` replaced by the repository owner.

Deployment branches and tags for each environment (run once per environment; `release` allows `main` for dispatched releases and `v*` tags for pushed ones, the deploy environments allow `main` only):

```sh
gh api -X PUT repos/OWNER/drive/environments/prod \
  -F 'deployment_branch_policy[protected_branches]=false' \
  -F 'deployment_branch_policy[custom_branch_policies]=true'
gh api -X POST repos/OWNER/drive/environments/prod/deployment-branches -f name=main -f type=branch
# release environment only:
gh api -X POST repos/OWNER/drive/environments/release/deployment-branches -f name='v*' -f type=tag
```

Add required reviewers to an environment in Settings, Environments, if you want a human to approve. Approval is per job, so `release` asks once for each image, once for the macOS job and once for the cask.

Tag protection, so a version tag can't be created by anyone else, moved or deleted (a repository ruleset; add yourself or the release bot to `bypass_actors` if you cut tags by hand):

```sh
gh api -X POST repos/OWNER/drive/rulesets --input - <<'JSON'
{
  "name": "version tags",
  "target": "tag",
  "enforcement": "active",
  "conditions": { "ref_name": { "include": ["refs/tags/v*"], "exclude": [] } },
  "rules": [{ "type": "update" }, { "type": "deletion" }, { "type": "non_fast_forward" }]
}
JSON
```

`scripts/check-repo-settings.sh owner/drive` asserts all of the above through `gh api` (deployment branches on `dev`, `uat`, `prod` and `release`, required reviewers on `release`, the tag ruleset) and prints what is missing. Run it once the repository is on GitHub and after any settings change.

The ruleset deliberately leaves tag creation open: the dispatched release creates its tag with `GITHUB_TOKEN`. A pushed tag is still refused by the `version` job unless its commit is on `main`.

## The tap deploy key

The cask is pushed to `GordonBeeming/homebrew-tap` with a key that can write to that one repository and nothing else.

1. Generate a key pair for this repository only: `ssh-keygen -t ed25519 -N "" -C "drive release" -f drive-tap-deploy-key`.
2. Store the private file in the password manager, and paste its whole contents into the `HOMEBREW_TAP_DEPLOY_KEY` secret of the `release` environment.
3. In the tap repository's Settings, Deploy keys, add `drive-tap-deploy-key.pub` with "Allow write access" ticked.
4. Delete both local files.

`scripts/publish-cask.sh` writes the key to a temporary file, connects with `StrictHostKeyChecking=yes` against `packaging/github-known-hosts` (GitHub's published host keys), and removes the file when it exits. If GitHub rotates its keys, update that file from <https://api.github.com/meta>.

## Decisions

- **Universal binary.** One `drive` built for both architectures with `lipo`, so there is one app, one DMG, one notarization and one cask with no architecture branches. The cost is a larger download. The Xcode build also targets both architectures.
- **CLI location.** `Drive.app/Contents/Helpers/drive`. `Contents/MacOS` is for the bundle's main executable; Helpers is where extra executables belong. The script signs it first with its own identifier, then the extension, then the app, so the app's seal covers it. The cask links it onto the PATH with `binary`.
- **DMG.** It matches the other casks in the tap and gives non-Homebrew installs a drag target. The app is notarized and stapled before it goes in the DMG, and the DMG is notarized and stapled too.
- **Unsigned Xcode build, signed afterwards.** `xcodebuild` runs with signing off so the app is signed once, after the CLI is in. The project derives the signing team and the app group (`<team>.dev.drivesync`) from `DRIVE_TEAM_ID`, which the build script writes into `macos/Local.xcconfig` and then checks against the resolved `DRIVE_APP_GROUP`. Xcode expands `$(DRIVE_APP_GROUP)` in the entitlements only when it signs, so `macos-sign-app.sh` expands each target's entitlements itself from the target's build settings and refuses to sign if any setting stays unresolved. `macos-check-entitlements.sh` reads the entitlements back out of the signed app and extension, and `macos-verify.sh` runs it on the DMG: both must carry the same group, equal to `<signing team>.dev.drivesync`. Set `APP_ENTITLEMENTS` or `EXTENSION_ENTITLEMENTS` to override the source files.
- **Tools in the signing job are pinned.** xcodegen is downloaded from its GitHub release and checked against a SHA-256 kept in `scripts/install-xcodegen.sh`, not installed with Homebrew.
- **Key Vault access.** Each identity gets Key Vault Secrets User on individual secrets, not on the vault: the API reads the two JWT signing keys, the migrator job the bootstrap admin email and password, cloudflared the tunnel token. Azure's name-based role conditions for Key Vault are still in preview, so these are plain per-secret assignments. A secret has to exist to carry one, so each is created by the deployment that writes the secret (`set_secrets`) and kept by later ones. The first deployment of an environment must therefore tick `set_secrets`, which it needs anyway because the apps reference the secrets by name.
- **Secrets stay out of process arguments.** The Apple app password is saved into the temporary signing keychain with `notarytool store-credentials`, answered through a pseudo-terminal so it arrives on stdin, and every later `notarytool` call uses `--keychain-profile`. `security import` is the exception: it takes the `.p12` passphrase only as `-P` on the command line or through a GUI prompt, with no environment or stdin form. That one command runs on an ephemeral runner during a job that has no other concurrent steps, so nothing untrusted can read the process list, and the password is masked in logs. The password flow is tested with a stub terminal prompt, not against Apple.
- **Provenance.** Images carry a GitHub build provenance attestation (`gh attestation verify oci://ghcr.io/<owner>/drive-api:1.2.3 --owner <owner>`). Buildx's own provenance is off so the tags stay plain single-platform manifests.

## Verify an installed build

```sh
app=/Applications/Drive.app
codesign --verify --deep --strict --verbose=2 "$app"
spctl --assess --type execute --verbose=2 "$app"
xcrun stapler validate "$app"
codesign -dv --verbose=4 "$app" 2>&1 | grep -E 'Authority|TeamIdentifier|flags'
lipo -archs "$app/Contents/Helpers/drive"      # arm64 x86_64
"$(command -v drive)" --version                # resolves into the app bundle
readlink "$(command -v drive)"
```

`spctl` should say `accepted` with `source=Notarized Developer ID`. The `flags` line should include `runtime`.

To check the download itself: `shasum -a 256 -c SHA256SUMS` next to the DMG, and compare with the `sha256` in the tap's `Casks/drive.rb`.

## Test the scripts locally

`scripts/tests/run.sh` runs the deploy script against a fake `az` (success, failed migration, timeout, unhealthy revision), renders the cask and checks it with `ruby -c`, `brew style` and `brew audit` (skipped without Homebrew), and pushes to a local bare repository standing in for the tap. `actionlint` and `shellcheck -x scripts/*.sh scripts/tests/*` cover the rest, and CI runs all three.

## Only provable once the repository is on GitHub

The signing, notarization, stapling, DMG and Gatekeeper steps need a macOS runner and the Apple secrets. The image push, attestation, GitHub release, tap push over SSH and the OIDC login need GitHub. Cut the first release as a throwaway version such as 0.0.1 and delete its release and the tap commit afterwards, and check the entitlement paths and the Xcode scheme name (`Drive`) against `macos/project.yml`.
