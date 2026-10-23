# CASCHost

CASCHost builds a modified CASC/TACT build from Blizzard's original one and hosts it as a CDN. A client pointed at CASCHost
downloads your custom and replaced files as if they were part of the official build.

Supported: everything from Warlords of Draenor up to current retail (11.x / 12.x, TVFS), Classic, Classic Era, Anniversary and World of Warcraft: Forever.

## Requirements

* [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (the runtime is enough for a published build)
* A database for the FileDataIds CASCHost assigns:
  * **SQLite** - nothing to install, a single file next to CASCHost, or
  * **MySQL** 5.7.7+ / 8.x (or MariaDB 10.3+)
* The client's `.build.info` (the build you want to modify)
* About 6 GB of free RAM for a rebuild and a few GB of disk space for the downloaded system files

## Usage

1. Build the solution:

   ```bash
   dotnet build CASCHost.sln -c Release
   ```

2. Go to `CASCHost\bin\Release\net8.0`.
3. Start CASCHost once, or create the folders yourself. CASCHost creates `wwwroot\Data`, `wwwroot\Output` and `wwwroot\SystemFiles` on startup:

   | Folder | Purpose |
   | --- | --- |
   | `wwwroot\Data` | Your files, using the game's folder structure, e.g. `wwwroot\Data\interface\glues\common\glues-wow-midnightlogo.blp` |
   | `wwwroot\SystemFiles` | The client's `.build.info` and Blizzard's system files (downloaded automatically) |
   | `wwwroot\SystemFiles\listfiles` | Optional `fileDataId;path` files with your own FileDataIds (see [FileDataIds](#filedataids)) |
   | `wwwroot\Output` | The generated build that CASCHost serves - never edit it by hand |

4. Copy the client's `.build.info` (from the game's root folder, next to `_retail_`) to `wwwroot\SystemFiles`.
5. Edit `appsettings.json` (see [Settings](#settings)), at least `HostDomain`, `Database` and `Locale`.
6. Run `CASCHost.exe` (or `dotnet CASCHost.dll`) and wait for `CASC rebuild finished` in the console.
7. Point the client at CASCHost (see [Client setup](#client-setup)).

The first rebuild downloads Blizzard's system files (encoding, root, download, size and the TVFS manifests, about 400 MB)
and the community listfile, so it takes a few minutes. Later rebuilds take about a minute.

### Rebuilding after changes

Files in `wwwroot\Data` are checked on startup only. After adding, replacing or deleting files either restart CASCHost or
open the rebuild url **on the CASCHost machine**:

* `http://localhost:5100/rebuild` - when `RebuildPassword` is empty
* `http://localhost:5100/rebuild/<RebuildPassword>` - otherwise

Every rebuild changes the build's encoding file (it lists every file of the build), so each client downloads about 190 MB
once after a rebuild. Batch your changes instead of rebuilding after every file.

### Switching to a new client build

1. Stop CASCHost.
2. Replace `wwwroot\SystemFiles\.build.info` with the new client's one.
3. Clear `wwwroot\Output`.
4. Start CASCHost. FileDataIds are kept in the database and reused.

## Settings

`appsettings.json`:

| Setting | Description |
| --- | --- |
| `MinimumFileDataId` | Smallest FileDataId for new files. Keep it well above Blizzard's ids (retail is past 7,000,000), e.g. `100000000` |
| `HostDomain` | Public address of CASCHost: a domain or `localhost` with an optional port, e.g. `cdn.myserver.com` or `localhost:5100`. IP addresses are not supported |
| `CDNs` | Additional CDN hosts that serve this build (e.g. mirrors) |
| `Database` | `sqlite` or `mysql` |
| `SqliteFile` | SQLite database file, relative to CASCHost's folder. Default `caschost.db` |
| `SqlConnection` | MySQL connection string, e.g. `server=127.0.0.1;uid=root;pwd=root;database=caschost` |
| `PatchUrl` | Blizzard's version service, `{product}` is replaced by `Product`. Default `https://us.version.battle.net/v2/products/{product}` (use `eu.` etc. for your region) |
| `Product` | TACT product: `wow`, `wow_classic`, `wow_classic_era`, `wow_anniversary`, `wowf` (Forever), `wowt` (PTR)... Empty uses the first active entry of `.build.info` |
| `Locale` | Client locale, e.g. `enUS`, `ruRU`. Locale specific files are only replaced for this locale |
| `ListFile` | Path to the community listfile. Default `wwwroot\SystemFiles\listfile.csv` |
| `ListFileUrl` | Where the listfile is downloaded from when missing or older than a week. Empty disables the download |
| `ProxyBlizzardCDN` | `true` (recommended): only CASCHost is listed as CDN and Blizzard's files are proxied through it. `false`: Blizzard's CDNs are listed too - less traffic for CASCHost but custom files may fail to stream (disconnects / crashes when loading maps) |
| `BNetAppSupport` | Also update the install manifest and download the launcher blobs, only needed for the Battle.net app |
| `StaticMode` | Write the output in Blizzard's CDN folder structure to host it with nginx/Apache instead of CASCHost, then exit |
| `RebuildPassword` | Password for the rebuild url |
| `DirectoryHash` | Internal, used to detect changes made while CASCHost was not running |

`hosting.json` sets the listening address (default port `5100`). An HTTPS endpoint can be added with Kestrel's settings:

```json
{
  "Kestrel": {
    "Endpoints": {
      "Http": { "Url": "http://*:5100" },
      "Https": { "Url": "https://*:5101", "Certificate": { "Path": "cert.pfx", "Password": "..." } }
    }
  }
}
```

## FileDataIds

Modern clients load files by FileDataId, and since 8.2 most files in the root have no name, so CASCHost has to know which
id a path belongs to. For every file in `wwwroot\Data` the first match wins:

1. **`_fdid` folder** - `wwwroot\Data\_fdid\1234567.blp` replaces FileDataId `1234567`
2. **Name in the root** - existing game files that still have a name, e.g. `interface\glues\common\glues-wow-midnightlogo.blp`
3. **Custom listfiles** - `fileDataId;path` lines in any `.txt` / `.csv` in `wwwroot\SystemFiles\listfiles` (e.g. exported by your map editor). Paths are relative to `wwwroot\Data`, `/` or `\`
4. **WDT references** - files of a map get the ids its WDT expects: `_lgt.wdt`, `.wdl`, ADT tiles, map textures and minimaps. Ids of existing game files are ignored
5. **Community listfile** - existing game files without a name, e.g. `sound\music\midnight\mus_120_midnight_maintitle.mp3` is `7713732`
6. **Database** - the id CASCHost assigned to this path before
7. **New id** - the next free id above `MinimumFileDataId`. The log shows `added as a new file with FileDataId ...`

A WDT's own FileDataId can't be derived from anything, so either add it to a custom listfile or use the id from the log in your `Map` hotfix / DB2.

The assigned ids are stored in the database (`root_entries`). **Do not delete it**: new files would get different ids and
break every DB2 / hotfix that references them. Deleted files keep their entry for a week before it is removed.

## Client setup

The client gets its build from the version service (`versions` / `cdns`), CASCHost serves both.

### Patched executable

`CASCPatcher` rewrites the version service url in the client executable:

```bash
dotnet CASCPatcher.dll "C:\Games\World of Warcraft\_retail_\Wow.exe" cdn.myserver.com --ignore-build-info
```

* Writes `Wow_CASCHost.exe` next to the original, `--in-place` overwrites `Wow.exe` and keeps `Wow.exe.bak`
* `--ignore-build-info` makes the client always take the build from CASCHost instead of the install's `.build.info`
* The host must fit into the original string (31 characters on retail)
* Retail clients check their own integrity, a statically patched executable may close shortly after starting

### Launcher

Launchers that take a version url must be given a template, the client fills in region, product and file:

```
--versionurl "http://localhost:5100/%s/%s/%s"
```

A fixed url (e.g. `http://localhost:5100/versions`) makes the client read `versions` as `cdns` and fail with `invalid cdn string`.

### Without a patched client

Copy `wwwroot\Output\.build.info` over the install's `.build.info` after every rebuild. Keep the original, the Battle.net
app will repair the install otherwise.

## Troubleshooting

The client logs to `_retail_\Logs` (`Tact.log` for downloads, `Connection.log`, `Client.log`); crash reports are in `_retail_\Errors`.

| Problem | Cause / fix |
| --- | --- |
| `CAS ... invalid cdn string` | The launcher's version url has no `%s` placeholders, see [Launcher](#launcher) |
| `CAS ... Error (8): data error` | A file from CASCHost was rejected. Clear `wwwroot\Output` and rebuild |
| `CAS ... Error (7): not available` | A file is missing from CASCHost and Blizzard's CDNs. Check `Tact.log` for the key and make sure the client and `SystemFiles\.build.info` are the same build |
| Disconnect while loading a custom map | The WDT / ADTs don't have the FileDataIds the map expects. Check the log for `added as a new file` and see [FileDataIds](#filedataids) |
| Replaced file has no effect | It was added as a new file: no name in the root and not in a listfile. Add it to a custom listfile or use the `_fdid` folder |
| `Unable to download ...` on rebuild | Blizzard removed that build from the CDNs, update the client and its `.build.info` |
| Rebuild is very slow | Not enough free RAM, the rebuild needs about 6 GB |

Clearing `wwwroot\Output` and rebuilding fixes most issues, the database keeps the FileDataIds.

## Tools

* **CASCPatcher** - client executable patcher, see [Patched executable](#patched-executable)
* **CASCExtractor** - extracts the system files of a build from a local install into `_SystemFiles` (place it next to `.build.info`). Useful when Blizzard no longer hosts a build. Not tested with 11.x+ installs

## Thanks

* [TOM_RUS](https://github.com/tomrus88) for [CASCExplorer](https://github.com/WoW-Tools/CASCExplorer)
* The [wowdev](https://wowdev.wiki) contributors and [TACTSharp](https://github.com/wowdev/TACTSharp)
* The [community listfile](https://github.com/wowdev/wow-listfile) maintainers
