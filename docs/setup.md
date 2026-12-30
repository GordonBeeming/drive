# Setting up Drive on a Mac

This is for someone who has an account on a Drive server and wants their files in Finder. Standing up the server is a separate job; see [deploy.md](deploy.md).

## What you need

- The address of the Drive server, such as `https://drive.example.com`.
- An account on it. Sign-up is closed, so an administrator creates yours (see [Users and sharing](#users-and-sharing)).
- macOS 15 or newer.

## Install and sign in

```sh
brew install --cask gordonbeeming/tap/drive
drive login --api https://drive.example.com
```

Homebrew sets up Drive for your macOS account. It registers the Finder extension and starts the sync service, which waits for you to sign in. Choose an applications folder you can write to. Drive's setup runs as your user and doesn't need an administrator password.

`drive login` asks for your email and password and registers this Mac as a device. Drive remembers the server address after the first successful sign-in.

If macOS asks you to allow Drive, open System Settings, General, Login Items & Extensions, File Providers and enable Drive. Run `drive status` to check the service and account. Drive appears in Finder after you attach a mount.

If you installed from the DMG yourself, copy Drive.app into Applications and run `/Applications/Drive.app/Contents/Helpers/drive service install` once. Use that same full path to the CLI for login and the remaining commands if `drive` isn't on your path.

## Create a mount and attach it

A mount is one synced folder tree. Creating it and putting it on this Mac are two steps:

```sh
drive mount create artifacts
drive mount attach artifacts --at ~/Documents/artifacts
```

`mount create` makes the mount on the server and takes no path. A new mount is visible only to you. `mount attach` starts syncing it to this machine at the path you give.

Drive does not appear in Finder's sidebar until a mount is attached. With no mounts there is nothing to show, even when everything else is set up correctly.

On macOS the files of an attached mount live in `~/Library/CloudStorage/Drive-<mount>`, and the `--at` path is a link to that folder. Use either path.

## Upgrading the sync service

```sh
brew upgrade --cask gordonbeeming/tap/drive
drive status
```

Homebrew replaces the app and CLI together. On a Mac with the service installed, Drive registers the new extension and restarts the service. Existing mounts can show `starting` while they catch up. Check that they reach `ready`. If you never installed the service on an older version, upgrading leaves it off.

The first upgrade from 0.0.7 or earlier still runs the old cask's removal instructions. Those can request extra permissions on some Homebrew versions and can remove the service definition before the new installer sees it. For that first upgrade, use `HOMEBREW_NO_SUDO=1 brew upgrade --cask gordonbeeming/tap/drive` to refuse elevation. Drive checks for the service log in the default state folder on that transition. If you previously removed the service but kept its log, use `drive service uninstall` to turn it off again. If your old service used a custom state folder, see the recovery instructions below.

The first start of 0.0.7 upgrades the local database from version 8 to 9. Earlier services cannot open that database. Keep the current database and use a compatible service so you preserve pending edits.

### Recovering from an interrupted upgrade

If your service uses a custom `DRIVE_STATE_DIR`, keep the full path handy before reinstalling. The new cask passes that path between its removal and installation steps during the same Homebrew invocation. An older cask can lose that setting during removal. If Homebrew couldn't finish replacing the app, check `brew list --cask --versions drive`. If necessary, run `brew reinstall --cask gordonbeeming/tap/drive`. Once the app is present, `drive service install` restores a missing service. For a custom state folder, use `DRIVE_STATE_DIR="/path/to/your/existing/state" drive service install` with the original folder. Don't reset your mounts. If an existing mount reports that File Provider needs permission, enable Drive in System Settings. The service retries automatically. If a first attachment timed out, repeat the attach command after enabling Drive.

## How much is local?

`drive status` shows file counts and a storage table for each mount. The percentages use the sizes of files Drive tracks. They exclude untracked files such as ignored build outputs. A file counts as local while it waits to upload and as cloud only until a download finishes. The sizes can differ from the space Finder reports because the filesystem allocates space in blocks.

If Drive still needs to check a pending edit or finish a conflict copy, the table shows `pending` for the local size and total. Use `drive status --json` for the byte counts in `localBytes` and `cloudOnlyBytes`. An older service only returns file counts.

## Naming a file or folder

Commands that take a file or folder look for a mount first:

```sh
drive status artifacts
drive status artifacts/reports
drive ls artifacts/reports
```

| Typed | Read as |
| --- | --- |
| `artifacts`, `artifacts/reports` | The mount `artifacts`, when it is attached here. Otherwise a local path. |
| `:artifacts`, `:artifacts/reports` | Always the mount |
| `artifacts:/reports` | Always the mount; the same thing spelled with a colon |
| `./artifacts`, `~/x`, `/x` | Always a local path |

`status`, `pull` and `evict` take a mount path or a local path, so they fall back to a local path when no attached mount has that name. `ls`, `rm`, `mkdir`, `mv`, `unlock`, `cat` and the target of `put` only take a mount path.

A mount whose own name contains `/` is found by `status`, `pull` and `evict` like any other. The other commands need the colon form for it, as in `team/work:/reports`.

## Bringing in a folder you already have

The default adapter on macOS cannot take over a folder that already exists. If anything is at the `--at` path, the attach is refused and nothing changes. Move the folder aside, attach, then copy the files in:

```sh
mv ~/Documents/artifacts ~/Documents/artifacts-before-drive
drive mount attach artifacts --at ~/Documents/artifacts
rsync -a ~/Documents/artifacts-before-drive/ ~/Documents/artifacts/
```

The files upload as they arrive. Keep the copy you moved aside until `drive status` shows the local scan has finished and the upload queue has cleared. Check that the expected files are on the server before removing the copy.

The copy needs free disk space for the whole folder: a file stays on this Mac after it uploads, until it is evicted (`drive evict <path>` frees the space of files that are already uploaded). If the copy stops part way, for a full disk or anything else, run the same `rsync` again; it replaces the files that were cut short and carries on with the rest.

If you would rather sync a folder exactly where it is, attach it with the folder adapter:

```sh
drive mount attach artifacts --at ~/Documents/artifacts --adapter folder
```

It uploads what the folder already holds and keeps the files in an ordinary folder. The mount does not appear in Finder's sidebar, because Finder only lists File Provider mounts.

## What comes down when you open a file

Each attached mount has rules. See and change them with:

```sh
drive rule list artifacts
drive rule set artifacts --marker "*.html" --no-pull-marker .drive-no-pull
```

Opening a file that is not on this Mac brings it down, plus its project: the nearest folder at or above it that holds a marker, with everything under that folder. A new mount's markers are `.git`, `*.sln`, `*.slnx` and `package.json`. When no folder above the file holds a marker, only the files beside it come down.

A no-pull marker is for a large folder you never want brought down whole. Put a file with that name in the folder, and:

| You open | What comes down |
| --- | --- |
| A file directly in the marked folder | That file alone |
| A file further down, in a folder with a marker of its own | That folder and everything under it |
| A file further down, with no marker between it and the marked folder | The files beside it |

Use `drive rule add` to keep the current list and skip duplicates. For example, `drive rule add artifacts --ignore .cache` adds `.cache` to the patterns this mount ignores. With `drive rule set`, each of `--marker`, `--ignore` and `--no-pull-marker` replaces its whole list. Both commands leave other settings alone. Repeat the flag for each marker, as in `--marker .git --marker package.json`. A comma is part of the name.

## How long a project stays local

`drive rule set artifacts --cold-after 7` lets Drive turn clean files back into placeholders after seven days of project inactivity. The default is 30 days. Setting this to 0 makes clean files eligible at the next check. You can also free space yourself with `drive evict <path>`.

Say a project has a `.git` folder and you open its cloud-only `README.md`. Drive downloads the README first and queues the rest of the project. Each completed download starts the clock again, even if the file was last edited months ago. Create a file on day six and the whole project gets another seven days. Packages under the same project share that protection, even if each has its own `package.json`. A no-pull marker separates the projects on either side.

Drive asks macOS to keep files you save or download on disk until Drive releases them. Upgrading leaves existing placeholders alone. If a tool reports “Resource deadlock avoided” on an older project, run `drive pull <project-folder>`. Drive checks which files macOS still has and queues the missing copies. Wait for the downloads to finish before reopening the project.

On macOS, File Provider can miss reads of files already on disk. If you only read local files, Drive can still evict them. Use `drive pull <path>` to refresh the project. Outside a marked project, Drive only evicts files automatically when the filesystem can report reads reliably.

**Upgrading an existing mount?** Check `drive rule list artifacts` first. File Provider now uses the configured age for marked projects. Older clean files may go back to placeholders on the first check after the upgrade. You can download them again by opening them.

## Clean up ignored files

Drive leaves ignored files alone by default. You can opt in per mount, including on macOS File Provider. Check `drive rule list artifacts` first. **Cleanup permanently deletes local files and folders matching any ignore pattern, even when no cloud copy exists.** Adding a pattern later also makes those items eligible.

```sh
drive rule set artifacts --delete-ignored-after 7
```

With this setting, creating a file in `src` keeps the project's ignored `node_modules` for another seven days. A write inside `node_modules` also protects the project. Moving a file into the ignored folder or changing its metadata can restart the waiting period, even if the file has an old modification date.

Drive skips indexed paths and leaves cloud content alone. It also leaves a folder alone if it contains a hard-linked file, which can happen when a package manager shares dependencies across projects. The age you choose for ignored items is independent of `--cold-after`.

If cleanup stops during a save, look for a file or folder starting with `drive-cleanup-recovered-` beside the original. Drive keeps these recovery copies out of sync and leaves them alone during future cleanup. Rename a copy to restore it after checking its contents. Filesystems without atomic no-replace renames cannot run ignored cleanup.

Use `drive rule set artifacts --delete-ignored-after 0` to turn cleanup off.

## Stop syncing a mount here

```sh
drive mount detach artifacts
```

A folder-adapter mount keeps its files where they are. A File Provider mount's folder and link go away; the files stay on the server. Detach refuses when files have edits that were not uploaded yet, unless you pass `--force`.

## Users and sharing

One Drive server has many users, and each user's mounts are private until shared.

An administrator creates accounts, and is asked for the new user's password:

```sh
drive admin user add someone@example.com
drive admin user add another@example.com --admin
```

The owner of a mount gives other users a role in it:

```sh
drive mount share artifacts someone@example.com --role writer
drive mount members artifacts
drive mount unshare artifacts someone@example.com
```

| Role | What it allows |
| --- | --- |
| `reader` | List, read and download |
| `writer` | Everything a reader can do, plus create, change, move and delete files, and take the right to write one |
| `owner` | Everything a writer can do, plus share the mount and unlock a file |

Every user's files are stored in the server's one storage account, kept apart per mount. There is no storage quota per user. Someone who wants their own storage and their own bill deploys their own server.

## Moving a Mac to another server

`drive login --api <other address>` signs this Mac in to the other server and registers it there as a new device. Mounts belong to a server, so detach the ones from the old server first, and create or attach mounts again on the new one.

## Troubleshooting

### Drive is not in Finder's sidebar

Work down this list:

1. `drive status` shows the service running and the account signed in.
2. `drive mount list` shows at least one mount, and `drive status` shows it attached here.
3. Drive is enabled under System Settings, General, Login Items & Extensions, File Providers.
4. macOS is using the extension inside `/Applications/Drive.app`:

   ```sh
   pluginkit -m -A -D -v -i dev.drivesync.Drive.FileProvider
   ```

   There should be one line, starting with `+`, whose path is under `/Applications/Drive.app`.

### The extension is missing or listed from another path

Installing the service alone does not register the extension. If automatic setup reports a registration problem, register the installed copy and check which path macOS selected.

```sh
/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister -f /Applications/Drive.app
pluginkit -a /Applications/Drive.app/Contents/PlugIns/DriveFileProvider.appex
pluginkit -e use -i dev.drivesync.Drive.FileProvider
pluginkit -m -vv -i dev.drivesync.Drive.FileProvider
```

On a machine that has built Drive from source, macOS keeps the extension of every build it has seen, and may pick an old Debug build over the installed app. Remove the others and enable the installed one:

```sh
pluginkit -r "<path to the other Drive.app>/Contents/PlugIns/DriveFileProvider.appex"
pluginkit -a /Applications/Drive.app/Contents/PlugIns/DriveFileProvider.appex
pluginkit -e use -i dev.drivesync.Drive.FileProvider
```

### `drive status` says the sync service is not running

`drive service status` says whether it is installed. `drive service install` installs and starts it, and `drive service logs` shows why it stopped.

### `drive service check` fails

The message names the cause. "Cannot load the SQLite library" means the install is damaged: reinstall the cask. "Cannot open the sync state database" is about the temporary folder the check writes to, usually a full disk or a folder it may not write to; fix that and run the check again.
