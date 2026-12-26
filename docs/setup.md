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
drive service install
```

`drive login` asks for your email and password and registers this Mac as a device. It needs `--api` the first time; after a successful sign-in the address is remembered. `drive service install` installs the background sync service for your user and starts it. It is safe to repeat.

Then turn on the Finder integration: open System Settings, go to General, Login Items & Extensions, find File Providers and enable Drive.

Check where you are at any point:

```sh
drive whoami
drive status
```

## Create a mount and attach it

A mount is one synced folder tree. Creating it and putting it on this Mac are two steps:

```sh
drive mount create artifacts
drive mount attach artifacts --at ~/Documents/artifacts
```

`mount create` makes the mount on the server and takes no path. A new mount is visible only to you. `mount attach` starts syncing it to this machine at the path you give.

Drive does not appear in Finder's sidebar until a mount is attached. With no mounts there is nothing to show, even when everything else is set up correctly.

On macOS the files of an attached mount live in `~/Library/CloudStorage/Drive-<mount>`, and the `--at` path is a link to that folder. Use either path.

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

`--marker`, `--ignore` and `--no-pull-marker` each replace the current list, so name every entry you want to keep.

`--cold-after <days>` sets how long an uploaded file may go unused before it goes back to a placeholder. It has no effect on a File Provider mount, where macOS cannot say when a program last read a file; free space there with `drive evict <path>`.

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

### The extension is listed from another path

This happens on a machine that has built Drive from source: macOS keeps the extension of every build it has seen, and may pick an old Debug build over the installed app. Remove the others and enable the installed one:

```sh
pluginkit -r "<path to the other Drive.app>/Contents/PlugIns/DriveFileProvider.appex"
pluginkit -a /Applications/Drive.app/Contents/PlugIns/DriveFileProvider.appex
pluginkit -e use -i dev.drivesync.Drive.FileProvider
```

### `drive status` says the sync service is not running

`drive service status` says whether it is installed. `drive service install` installs and starts it, and `drive service logs` shows why it stopped.

### `drive service check` fails

The message names the cause. "Cannot load the SQLite library" means the install is damaged: reinstall the cask. "Cannot open the sync state database" is about the temporary folder the check writes to, usually a full disk or a folder it may not write to; fix that and run the check again.
