# AGS-Copy

[![build](https://github.com/stefanozanarini/ags-copy/actions/workflows/build.yml/badge.svg)](https://github.com/stefanozanarini/ags-copy/actions/workflows/build.yml)

Scheduled copies and backups for Windows, run by a service and set up from a window laid out like
Uranium Backup. Sources and destinations are local folders and disks, Windows shares, NAS, **SFTP**
servers and **OneDrive / SharePoint** document libraries. AGS-Copy has its own copy engine, which
keeps an index of the destination, compresses and **encrypts** (AES-256) what it writes, and
reaches SFTP and Microsoft 365; between Windows folders and shares, when none of that is asked,
it leaves the copy to **robocopy**. Around the copy: shadow copies of open files, versions of
changed and deleted files, restores, archive checks, scripts before and after, HTML reports,
export and import of the jobs, and a local HTTP API for monitoring consoles. The interface is in
Italian (default) and English.

- **One window, laid out like Uranium Backup.** The jobs are on the left, as a tree. Each job shows
  its state, the next run and a progress bar, and opens into four pages:
  - *Sources and destinations*: the job's name, then the list of sources above and the list of
    destinations below. Each is added or edited in its own window: path, account, *Check access*
    and a look at the folder.
  - *Mode and options*.
  - *Schedule*.
  - *Summary*: describes in plain words what is copied, where, and what is deleted, and runs a
    **simulation** (`robocopy /L`) that lists the files to copy and the files and folders to delete.

  Changes are saved only from the summary page. Leaving a job with unsaved changes asks first.
- **Several destinations per job**: each run copies every source into each destination, one
  after the other, a NAS and a USB disk for example. The sources' shadow copies and DFS or
  junction lookups are done once for all of them. Destinations inside each other, or overlapping
  a source, are refused. Each destination keeps its own versions, and a restore asks which one to
  read.
- **Several sources per job**, each copied into a folder of its own inside the destination
  (`E:\Backup\Data`, `E:\Backup\Mail`, …), so they never mix and a mirror of one never
  deletes the files of another. The folder defaults to the source's own name and can be
  changed. A job is refused when two sources overlap (one inside the other), when two would go
  into the same folder, or when a source and the destination overlap. Each source gets its own
  shadow copy, DFS links and versions folder, and one run covers them all: one progress bar,
  one log, one report. A source that cannot be prepared or copied (a destination folder the
  account may not write) fails alone: the others are still copied and the run ends with a
  warning. With a single source, its content goes into the destination itself, as
  before. A network folder left without an account uses the account of another folder of the
  job on the same server (the list shows it as "agscopy (as the server's other folders)"): runs,
  previews and the access check connect it with that account, so a password typed once serves
  every share of a server.
- **DFS namespaces**: a `\\domain\namespace\...` source is followed through its links.
  Robocopy sees DFS links as junctions, so `/XJ` would skip them, and the copy engine leaves
  reparse points out. AGS-Copy therefore asks the Windows DFS client which folders below the
  source are links (the namespace lists them itself, in one call, whatever its size; its folders
  are walked only when it does not answer) and copies each one, from the share it points to, into the same place in the
  destination. The rest of the source is copied without the links, which are excluded on both
  sides, so a mirror never deletes their copies. The link targets are connected with the source's
  credentials. A link whose server does not answer (error 53, *network path not found*) does
  not hold the others, which are read and connected all at once: it is left out, with a warning
  in the report, and its copy in the destination stays as it was. A source already inside a link
  needs nothing: the DFS client follows it. Through
  DFS two names can be the same folder, so runs and restores also compare the real shares
  behind the paths: a source is never copied into itself, and nothing is restored into a source.
- **Junctions on shares**: robocopy's `/XJ` (on by default) skips junctions and symbolic links,
  which avoids loops. On a `\\server\share` source, directory junctions are followed all the
  same (option *On network shares, follow directory junctions anyway*, on by default). The file
  server resolves them on its own disks, so a junction to another disk of the server brings that
  folder into the copy. Robocopy is not left to follow them, since a junction that points back to
  a folder above it would loop. AGS-Copy walks the share, many folders at once, and finds the
  junctions. It compares folder identities (volume and file id) to leave out the loops, then copies
  each junction as a source of its own, as it does for DFS links. Symbolic links stay excluded.
  The copy does not wait for the walk: it starts at once with the links already known (those the
  last walk found that are still links, and the namespace's DFS links) while the walk goes on, and
  links the walk finds besides are copied at the end of the same run (the report says which). The
  first run of a job thus copies its junctions last; later runs copy them with the rest. The copy
  engine (SFTP, `.gz`) still waits for the walk. Without `/XJ`, robocopy and the engine follow
  everything themselves.
  *Look for junctions and DFS links down to* limits the walk to the first levels of sub-folders
  (every level by default). When the links sit in the first 2 or 3 folders this cuts the walk of
  a large share to a few seconds; links further down are not followed, so robocopy skips them.
  The DFS links the namespace lists are followed at any depth.
- **Layout preview**: when a job has one source and one destination, adding them (or *Preview the
  layout*, for the selected source and destination) opens a window. It shows the source folder
  next to how the destination will look after the copy, folder by
  folder, with what is new, updated, kept, deleted or excluded. Robocopy copies the *content* of
  the source, so `C:\Data` → `E:\Backup` puts the files in `E:\Backup`, not `E:\Backup\Data`.
  The window says so, and warns when the destination already holds a folder named like the
  source (earlier copies went one level deeper), a `Data\Data` level too deep, or nothing in
  common with the source (a mirror would empty it). One click switches to
  `Destination\<source folder name>`.
- **The source is read-only, always.** There is no move mode. Extra robocopy arguments that
  would write to the source are refused, both when the job is saved and when the command is
  built: `/MOV` and `/MOVE` delete the source after copying, and `/M` resets its archive
  attribute. The source access check only reads.
- **Open files** of a local source are copied through a **Volume Shadow Copy** (VSS):
  - At the start of a run the service takes a snapshot of the volume (`Win32_ShadowCopy`,
    ClientAccessible) and links it as a folder under `%ProgramData%\AGS-Copy\vss`.
  - Robocopy reads from that folder; the snapshot is deleted when the run ends.
  - Snapshots left by a crash are removed when the service starts.
  - If VSS fails, for example on FAT volumes or with too little space, the run copies without
    it and ends with a warning.

  Network sources cannot use VSS.
- **Office temporary files** are excluded by default in every job, those saved before included
  (option next to the files to exclude): `~$*` (the owner files of Word, Excel and PowerPoint),
  `~*.tmp` (Word), `ppt*.tmp` (PowerPoint), `*.laccdb` and `*.ldb` (Access locks), `.~lock.*#`
  (LibreOffice) and `Thumbs.db` (the thumbnail cache Explorer writes in folders of pictures and
  keeps open while it shows them), and `.DS_Store` (the folder view settings a Mac's Finder leaves
  on shares). The `._*` AppleDouble files are not excluded by default: they hold resource forks,
  the whole font for old Mac fonts, and the Finder's tags; add `._*` to the files to exclude where
  they are not needed. They are open or gone while the copy runs and only brought warnings. Excel's
  own temporary files have no extension and cannot be told apart. Copies of them already in a
  mirror's destination stay: robocopy does not purge what it excludes.
- **NAS and Windows system folders** are excluded by default in every job, those saved before
  included (option next to the folders to exclude): `@eaDir`, `#recycle`, `#snapshot` and
  `.SynologyWorkingDirectory` (Synology), `@Recycle`, `@Recently-Snapshot` and `.@__thumb`
  (QNAP), `System Volume Information` and `$RECYCLE.BIN` (Windows). A NAS makes them for itself
  (thumbnails, extended attributes, recycle bin, snapshots): a mirror to a NAS would delete them
  at every run and the NAS make them again. The Windows ones sit at the root of each volume, so
  also in a share or DFS link that starts there, and only the system may read them: copying
  them brought only "access denied" errors. Excluded on both sides, they are neither copied nor
  deleted.
- **File versions** (optional, per job): before each copy, destination files that robocopy
  would overwrite or (in Mirror) delete are moved to
  `Destination\_AGS-Copy-Versions\<yyyy-MM-dd_HHmmss>\`, keeping their relative path.
  - A `robocopy /L` pass decides what to move. With parallel processes each lists its own part
    and starts copying as soon as its part is moved, while the others are still listing.
  - Version folders older than the retention (days, 0 = forever) are deleted when each run
    starts, before anything is copied, so they make room first.
  - The versions folder is always excluded from robocopy, so a mirror never purges it.
  - A NAS that tells case apart can hold `Word` and `word` side by side, which Windows sees as
    one name: the second one moved in the same run is kept as `Word (2)`.
- **Full destination** (option, Mirror without versions): the extras, which a mirror deletes
  anyway, are deleted before the copy instead of after it, so the new files have room. The
  `robocopy /L` pass tells what they are; the report lists them as usual.
- **Restore** (*Restore…* in the main window):
  - Choose a moment: now, or "before the backup of …" for each run that kept versions. The
    backup is rebuilt as it was then: each item comes from the earliest versions folder from
    that run on, otherwise from the current copy.
  - Tick files and folders, and pick a folder to restore into. Files come back with their
    paths and original dates, and the `.gz` files AGS-Copy wrote are unpacked.
  - The backup is only read. Restoring into the job's source, which is always read-only, or
    into the backup itself is refused.
  - A job with several sources shows one folder per source. A restore point covers them all,
    because one run archives every source under the same date.
  - AGS-Copy's `.gz` files carry the gzip comment `AGS-Copy`, so a `.gz` that was already in
    the source comes back as it was.
- **HTML reports**: every run writes a page to `%ProgramData%\AGS-Copy\reports\<job>\`, and
  an `index.html` shows all jobs.
  - A run page has outcome, duration, speed and files copied, skipped and failed. Errors are
    listed with path, Windows code and a plain explanation. It also lists files moved to the
    versions and items a mirror deleted.
  - The index has, for each job, the last successful backup and the last 30 runs as coloured
    squares linking to their pages.
  - The GUI opens them from *Report* (main window) and *Open report* (history).
- **SFTP** sources and destinations (`sftp://server[:port]/path`), with a password or an
  OpenSSH/PEM private key (its passphrase in the password field), stored encrypted like the
  Windows passwords. *Check access* records the server's host key fingerprint (SHA256); runs
  accept only that key and stop with a clear error if the server presents another one.
- **OneDrive and SharePoint** sources and destinations, through Microsoft Graph. *Microsoft 365…*
  in the source or destination window opens a picker: the account, then the user's OneDrive or a
  site (searched by name, or opened by its address), its document library and a folder. The path
  is `m365://<drive id>/<folder>`; lists, summaries and reports show the library's name instead.
  - **App registration.** Each customer registers its own app in its Entra tenant: a public client
    with the redirect URI `http://localhost` (*Mobile and desktop applications*) and the delegated
    permissions `Files.ReadWrite.All`, `Sites.ReadWrite.All` and `User.Read` (MSAL adds
    `offline_access`). None of them needs an administrator by itself, but tenants that block user
    consent need one to grant it once. Tenant and client ID are entered when adding the account.
    `register-m365-app.ps1` (next to `install.ps1`, and installed by the MSI) does all of it with a
    tenant administrator's sign-in (module `Microsoft.Graph.Authentication`): it creates or updates
    the app, grants the admin consent and prints tenant and client ID. With `-AppOnly` it also
    creates the certificate in `LocalMachine\My` (run it, elevated, on the AGS-Copy PC) and grants
    `Sites.Selected` with write access to `-Sites` and read access to `-ReadSites`, or every site
    with `-AllSites`. With `-ReadOnly` the app gets read permissions only (`Files.Read.All`,
    `Sites.Read.All`, read on the chosen sites) and a second run takes away the write ones.
  - **Read-only accounts**, for sources: ticked when adding the account, they ask only for read
    permissions, and neither the editor nor the service lets a destination use them. Together with
    an app registered `-ReadOnly`, Microsoft 365 itself refuses any change.
  - **Accounts** are kept by the service in `DataDir\m365-accounts.json` and shared by every job
    that uses them. *User sign-in (delegated)*: the person signs in in the system browser (MFA and
    Conditional Access included); the GUI hands MSAL's token cache to the service, which keeps it
    DPAPI-encrypted for LocalSystem and gets its access tokens silently from then on, saving the
    refresh token MSAL rotates. The refresh token lasts 90 days from its last use, so a job that
    runs at least that often never loses it; a password change, *revoke sessions*, a disabled
    account or a Conditional Access sign-in frequency end it sooner. The account is then marked
    *sign in again*, its runs fail saying so, and one *Sign in again* in the picker brings back
    every job that uses it. A dedicated service account is best: the copies then do not depend on
    a person, and appear as modified by it. *App-only (certificate)*: no user; the app's
    certificate, with its private key, in `LocalMachine\My`, and application permissions an
    administrator consented to: `Sites.Selected` for the chosen sites (opened in the picker by
    their address), or `Sites.ReadWrite.All` / `Files.ReadWrite.All` for every site and user's
    OneDrive (a user's OneDrive is opened by their email address).
  - **A source library is only read.** The engine gets it as a `GraphSource`, which can list and
    download and has no call that writes, over a Graph connection that sends nothing but GET
    (anything else throws before leaving the PC and stops the run). The same read-only connection
    serves *Check access* and listings of a source, the picker, and restores (which only read the
    backup). Only a destination's `GraphStore` writes, and a mirror deletes extras only there.
  - **Copies.** Folders are read 1000 items a page; files are downloaded from Graph's redirect and
    written with an upload session in 10 MiB pieces, straight to their name (replacing the old one)
    with their modified time in the same call: no temporary item in the library, and one version
    per copy where the library keeps versions (they count against the site's quota). Each file
    waits in `DataDir\temp` until its upload. Times come from `fileSystemInfo`. Throttling (429,
    503) waits as long as `Retry-After` says, and gateways and dropped connections back off and
    retry; the engine reads 4 folders and copies with up to 8 threads at a time. `.gz`
    compression works as on SFTP. Mirror deletions go to the site's recycle bin. OneNote
    notebooks are left alone. SharePoint may rewrite Office documents' properties on upload, which
    changes their size: without compression those documents may be copied again when the
    destination is read in full.
- **Azure VMs** as a source (*Azure VM…* in a source's window): an offline copy of a VM's managed disks
  on a disk or share, with its history there too, next to Azure Backup rather than instead of it.
  - **An add-on, not in the MSI**, so a computer that only copies files carries none of it. The first *Azure
    VM…* offers to install it; `agscopy addon install vm` does the same from a script. The service downloads
    `AGS-Copy-Addon-vm-<version>.zip` from the releases of its own version, or takes the zip given with
    `--file` (computers offline), and installs it only when its SHA-256 is the one built into the service with
    that version: a changed or other package is refused. It goes to `Program Files\AGS-Copy\addons\vm`, where only
    SYSTEM and administrators write, and is loaded from there into memory. After an upgrade the service installs
    the add-on of the new version by itself (it remembers it in `ProgramData\AGS-Copy\addons.json`); offline, VM
    jobs fail saying so until it is installed by hand. Removing AGS-Copy removes the add-ons. The portable
    version has none. `agscopy addon list` tells what is installed.
  - Each run takes an incremental snapshot of every disk in the VM's resource group, asks Azure which
    ranges changed since the previous snapshot, and downloads only those (in parallel, each range
    checked against the MD5 Azure sends). The first run downloads what the disks hold. The VM and its
    disks are only read; the job's own snapshots are the only thing written in Azure, and all but the
    last one (the base of the next run) are deleted.
  - **Incremental, with fulls on a schedule.** Every run adds a point with only the blocks changed since the
    last one. A full starts a new chain: in the destination `<vm>\full-<date>\` (`week-<date>` for chains made
    before 0.5.22) holds one fixed `.vhd` per disk, always the latest point of the chain, mountable as it is,
    and uploadable to Azure as a disk. Before a block is overwritten its old content goes to the run's reverse
    delta (`points\<stamp>.<disk>.rdelta`), flushed first, so every point of the chain can be rebuilt.
  - **A run cut short goes on from where it stopped.** Its snapshots stay in Azure (they cost only the space
    they hold), and every 30 seconds the manifest records how far each disk got. The next run, within 7 days,
    takes up the same snapshots, asks for the same ranges and downloads only the blocks not yet written, a
    first full included; the point keeps the time the run started. Past 7 days, or when a snapshot was deleted
    or the VM's disks changed, the run is undone as before (its blocks put back from the journal, a new chain
    removed) and starts again. A read URL (SAS, 24 hours) is asked again 2 hours before it expires or when
    Azure refuses it, so a long download never meets an expired one.
  - *Mode and options → VM backup* says when a new full comes: every N days (7 by default), every week on a
    day, or every month on a day (31 = the last day). Days are calendar days in the computer's time, and a day
    missed (computer off) is made up at the first run after it. The full is *synthetic* by default: the last
    chain's `.vhd` is copied on the destination, not downloaded again, and every 4 MiB block of the copy is
    checked against the SHA-256 recorded when it was written (`<disk>.vhd.blocks`); a block that does not
    match is downloaded again. An *active* full downloads every disk again instead (slower, billed as egress),
    and does not depend on the chain before. *Run now with a full check* starts a synthetic full at once.
  - Retention removes whole chains, once their last point is older than the days set there (0 = never): with
    a full every 7 days and 18 days, about three chains stay; with monthly fulls a chain stays until the
    retention has passed over its last day.
  - **Single files**: *Restore* on a VM job lists the points; *Mount* attaches the disks of a point
    read-only with drive letters (the chain's `.vhd` for its latest point, a differencing `.vhd` written in
    `ProgramData\AGS-Copy\vm-restore` for an earlier one) and *Open* shows them in Explorer. They are
    dismounted with the window, or when the service stops; a backup of the job waits for that.
  - Access: an app account (certificate) of the account list, the same Entra app as Microsoft 365.
    `installer\register-m365-app.ps1 -AppOnly -AzureVm -Subscription <id> -ResourceGroups <rg>` creates
    the role *AGS-Copy VM backup* (read VMs and disks; create, read, open and delete snapshots) and
    gives it to the app on those resource groups. The access check says which actions are missing.
  - The engine (`VmImageBackup`) reaches the VM only through `IVmPlatform` (disks, a snapshot of all of them,
    what changed since the last point, their data), so other hypervisors can use the same folders, restores and
    retention. The VM's name is its folder in the destination and must be a plain name; a manifest
    (`agscopy-vm.json`) that names a folder or file outside the VM's folder is refused, not followed.
  - Downloads from Azure are billed as egress: the first run moves the used size of the disks, the
    following ones what changed. Snapshots are crash-consistent (as after a power cut), disk by disk.
- **Backup copy** (*New backup copy…* in a job's menu): a job that copies what another job wrote in
  one of its destinations to destinations of its own (a second disk, a NAS, a share elsewhere, SFTP;
  Microsoft 365 for file backups), without going back to the sources (`BackupCopy.cs`). The job's
  destination is only read.
  - The tree is copied as it is: versions folder, `.gz` and `.agsenc` files. On the way every `.gz`
    AGS-Copy wrote is checked against its CRC-32 and every `.agsenc` file part by part with the job's
    passwords (the service keeps them with the copy, also after the job is deleted): a file that fails is
    not copied, the copy keeps what it had, and the report says to run an archive check on the job.
  - Folders of versions stay in the copy for its own retention (*Keep for N days*, 0 = for ever), whatever
    the job's retention does. What the job deleted leaves the copy, or goes to the copy's own versions
    folder when the job keeps no versions.
  - A VM backup (a folder with `agscopy-vm.json`) is copied by block: only the 4 MiB blocks of each `.vhd`
    whose hash in `.blocks` differs from the copy's, each checked against that hash before it is written,
    then the new reverse deltas, the hashes and the manifest last. A new chain starts from the copy's chain
    before, copied within the destination (as the job's synthetic full did), so a weekly full does not go
    over the line again. Which blocks are written is saved as it goes (`.blocks.copying`): a copy cut short
    goes on from there. Until the manifest is written `agscopy-copy.incomplete` says the VM's copy is not
    whole. A VM whose last backup did not finish waits for the next one that does. Chains the job removed
    stay in the copy for its retention; a VM the job no longer backs up stays in the copy until removed by
    hand. VM backups need a destination that can write inside a file (disk, share, NAS, SFTP).
  - Runs when the job ends well or with warnings (*Start after the job copied*, on by default), and/or on
    a schedule of its own. It never reads a destination being written: a copy due while the job runs waits
    for it, and a job that starts while its copy runs stops the copy, which starts again when the job ends
    and goes on from where it was (what it copied is there).
  - Optional encryption with a password of its own, for a job that does not encrypt. A copy of a copy, and
    a copy of a Microsoft 365 destination, are refused. A restore from a copy never writes into the job's
    destination. Slow lines: the line wait and bandwidth cap of the copy apply, as for any job.
- **Compression** (option, per job), of the files worth it: photos, videos, archives, PDFs and
  Office documents, already compressed, are left as they are (`Compression.cs`).
  - NTFS destination (local disk or Windows share): robocopy copies as usual, then the copies
    are compressed with Windows (NTFS) compression. They stay ordinary files. Before choosing,
    a test file is compressed in the destination: a NAS that declares NTFS compression and then
    refuses it ("Incorrect function") is treated as one without it.
  - Any other destination (a NAS without NTFS compression, SFTP, OneDrive/SharePoint): each such file is written as
    `name.gz` while it is copied, so no temporary space is needed on the PC. 7-Zip and Windows 11
    Explorer open them. A name with no room left for `.gz` (255 characters, or 255 UTF-8 bytes on
    a NAS) is copied as it is. A file the destination already holds as it is and up to date (a
    copy made by robocopy, or before compression was turned on) is kept: neither copied again as
    `.gz` nor deleted by a mirror. It gets its `.gz` when it changes in the source.
  - Space saved by the `.gz` files: each run's report tells what the files it compressed took in
    the source and what was written (also in the history, *Saved*). A run that reads the whole
    destination (the weekly full check, or *Run now with a full check*) also tells the total of
    all the `.gz` files there: their size is read from the listing it makes anyway, so the total
    costs no extra request and is never estimated. NTFS compression is not counted.
  - Source and destination totals (engine runs): each report tells the files in the source and
    their size, how many of them the destination holds with their size, and the files Copy mode
    keeps that the source no longer has. The full check reads them from the destination, with what
    they take there; the other runs take them from the destination index (the last full check and
    what was copied or deleted since), and the report says so with the date of that check. Source
    files missing from the destination make the run a warning and are named in the report.
- **Encryption** (option, per job): every file is written encrypted with a password chosen for the
  job, as `name.agsenc` (`name.gz.agsenc` when it is also compressed, which comes first). Whoever
  reaches the destination (a NAS, a USB disk, an SFTP server, OneDrive) reads nothing; file and
  folder names stay visible. AES-256-GCM in 64 KiB parts, each authenticated with its number and
  a last-part mark, so a part changed, swapped, dropped or cut off is found; the file's own key is
  derived (HKDF-SHA256) from the job's key, itself PBKDF2-SHA256 (600,000 rounds) of the password
  with a salt written in every file, next to a check of the key that tells the right password
  from a wrong one. The password is kept DPAPI-encrypted for the service and never comes back to
  the GUI. A new password serves the files written from then on; the old ones stay readable, as
  the service keeps the passwords used before and tries each on a file (its key check says which
  wrote it). The same password typed on another computer opens the old files: the salt travels
  with them. Restores decrypt, and *Check archive* authenticates every encrypted file (and the
  gzip inside). Encryption goes through the AGS-Copy engine, like compression to a NAS. Turned on
  for an existing backup, the files are written again encrypted, and a mirror removes the plain
  copies. **Without the password the backup cannot be restored:** the window says so and asks
  before it saves a new one.
- **Scripts before and after** each run (per job, *Mode and options*): commands run by the service
  as SYSTEM through `cmd.exe`, to stop a database, wake a NAS, mount or eject a disk, shut the PC
  down. The one before runs before the network folders are connected; when it fails (exit code
  other than 0, or too long) the run fails without copying, or with the option off copies all the
  same with a warning. The one after runs whatever the outcome, once the folders are let go. They
  get `AGSCOPY_JOB_NAME`, `AGSCOPY_JOB_ID`, `AGSCOPY_RUN_ID`, `AGSCOPY_PHASE`, `AGSCOPY_TRIGGER`,
  `AGSCOPY_MODE`, `AGSCOPY_SOURCES`, `AGSCOPY_DESTINATIONS` (`|`-separated), and after the copy
  `AGSCOPY_OUTCOME` (Success, Warning, Failed, Cancelled), `AGSCOPY_FILES_COPIED`,
  `AGSCOPY_BYTES_COPIED`, `AGSCOPY_ERRORS`, `AGSCOPY_MESSAGE` (names from the source can be in it:
  the characters cmd treats specially, `& | < > ^ % ! "`, arrive as `_`; still write `"%AGSCOPY_MESSAGE%"`
  in quotes). Scripts run as SYSTEM: only administrators see their text. Their output (the last 64 KB) goes
  to the run's log, a failure to the report; a script still running after its time (30 minutes by
  default) is stopped with every process it started; one that asks for input gets none. Archive
  checks run no scripts.
- **Export and import** (*Export…* and *Import…* in the main window): the jobs chosen go to an
  `.agscopy` file (JSON), with the names and users of the network accounts they use. Passwords
  (network folders, network accounts, SFTP passwords and keys, encryption passwords with those used
  before) are left out, or included sealed with a password chosen for the file (PBKDF2-SHA256,
  AES-256-GCM). The import shows what the file holds first, the scripts in evidence (they would
  run as SYSTEM); the jobs come in as new ones, switched off, since the same backup run from two
  computers would fight over the destination. Network accounts already there (same id, or same
  name and user) are reused, the others made, without password when the file has none. What is
  left to do on each job is listed: passwords to type, Microsoft 365 accounts to choose on this
  computer (their sign-in does not travel), checks that fail here.
- **API for other programs** (*API…* in the main window, off by default): a backup or monitoring
  console's agent, or a script, on the same computer reads the jobs and their runs and may start
  or stop them, at `http://127.0.0.1:47800/api/v1/` (port configurable). Only programs on this
  computer are served: the address of each caller is checked, not only the name it asks for.
  Every request carries a key (`Authorization: Bearer agsc_…`), made in the window and shown
  once; the service keeps only its SHA-256. A *read only* key reads; a *run* key also starts,
  stops and checks jobs. Each key has a name and its last use; deleting it shuts its program out.

  | Request | Answer |
  |---|---|
  | `GET status` | the service (version, computer, scheduler paused) and every job |
  | `GET jobs` | every job: enabled, running and progress, next run, last run |
  | `GET jobs/{id}` | one job: its state and settings, without passwords |
  | `GET jobs/{id}/runs?limit=N` | its runs, newest first (50 by default, up to 200) |
  | `GET jobs/{id}/runs/{run}` | one run: outcome, times, counts, sizes, message |
  | `GET jobs/{id}/runs/{run}/report` | its HTML report |
  | `GET jobs/{id}/runs/{run}/log` | its log, as text |
  | `GET jobs/{id}/activity` | what a running job is doing right now |
  | `GET runs?since=ISO-8601&limit=N` | the runs of every job since then (a day by default) |
  | `POST jobs/{id}/run[?fullCheck=true]` | starts it (202, or 409 when running); *run* keys |
  | `POST jobs/{id}/stop` | stops it; *run* keys |
  | `POST jobs/{id}/verify` | checks its archive; *run* keys |

  Runs started this way show *API* as their trigger. The portable version has no API.

  **backup-console** needs no setup: its agent, running as SYSTEM, asks the service over its pipe
  (`\\.\pipe\AgsCopy.Service.v1`, administrators and SYSTEM only) for `api.provision`. The service
  switches the API on and answers with the URL and a new read-only key named `backup-console`,
  replacing the one made before (asking again, say after the agent lost its key, shuts the old one
  out). An administrator who switches the API off in the window keeps it off: `api.provision` is then
  refused until it is switched on there again.

  ```powershell
  $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', 'AgsCopy.Service.v1', [IO.Pipes.PipeDirection]::InOut)
  $pipe.Connect(5000)
  $w = [IO.StreamWriter]::new($pipe, [Text.UTF8Encoding]::new($false)); $r = [IO.StreamReader]::new($pipe)
  $w.WriteLine('{"command":"api.provision","lang":"en","payload":{"name":"backup-console","scope":"Read"}}'); $w.Flush()
  $answer = $r.ReadLine() | ConvertFrom-Json   # {ok, error, payload:{url, port, secret, error}}
  $pipe.Dispose()
  ```
- **Unattended installations and the command line**, for a GPO or an RMM agent (Tempra RMM):
  - *Install*: `msiexec /i AGS-Copy-x.y.z.msi /qn CONFIG="\\server\share\jobs.agscopy" CONFIGPASSWORD="..." TRAY=0`.
    `CONFIG` is an export of jobs (*Export…*, or `agscopy export`): the service applies it at every
    start and every hour, so changing the file on the share changes every computer (read with the
    computer's account: *Domain Computers* need read access). `CONFIGPASSWORD` opens the passwords
    sealed in it; the installer hides it from its log and leaves it in a registry key only SYSTEM
    and Administrators read, from which the service takes it (DPAPI) and deletes it. `TRAY=0`
    installs no tray icon, and later upgrades remember it. Both are kept across upgrades.
  - *Import folder*: an `.agscopy` file dropped in `%ProgramData%\AGS-Copy\import` (GPO
    preferences, an RMM copying a file) is applied within seconds and moved to `import\done`, next
    to its outcome (`.result.json`). A `name.agscopy.password` next to it gives its password and is
    deleted. Only SYSTEM and Administrators may write in the folder: the jobs' scripts run as SYSTEM.
  - A configuration is trusted as it is: its jobs' scripts run as SYSTEM on every computer that
    applies it. Keep the `CONFIG` file on a share **only administrators may write to**, reach it by
    its full name (`\\server.domain\share`, not a short name or an IP another host could answer
    for) and require SMB signing.
  - Applied configurations **update the jobs with the same name** in place (history, destination
    index and versions are kept) and add the others; jobs keep the enabled state they have in the
    file; passwords the file does not carry stay as they are on the computer. The same
    configuration applied again changes nothing. Jobs the configuration does not name are left alone.
  - *`agscopy.exe`* (on the PATH) talks to the service as the window does; what changes something
    takes an administrator or SYSTEM. The exit code of a run is its outcome: 0 success, 1 warning,
    2 failed, 3 cancelled; 4 refused (no such job, already running, not an administrator), 5 no
    service, 64 wrong command line. Runs started this way show *Command line* as their trigger.

    ```
    agscopy jobs [--json]
    agscopy status [<job>] [--json]
    agscopy run <job> [--wait] [--full-check] [--timeout <minutes>] [--json]
    agscopy stop <job>
    agscopy history <job> [--limit <n>] [--json]
    agscopy copy --source <path> --dest <path> [--name <name>] [--mirror] [--compress]
                 [--versions <days>] [--no-vss] [--exclude <pattern>]... [--exclude-dir <name>]...
                 [--source-account <name>] [--dest-account <name>] [--no-wait] [--json]
    agscopy addon list [--json]
    agscopy addon install <name> [--file <zip>]
    agscopy import <file|-> [--password <p> | --password-env <var> | --password-file <file>] [--new]
    agscopy export [<job>...] [-o <file>] [--password <p> | --password-env <var> | --password-file <file>]
    ```

    `copy` copies at once without a job set up beforehand: the copy is kept as a job (named after
    the paths, or `--name`), so the next one with the same name compares against its index and
    shows in the history. `import --new` adds the jobs as new ones, switched off, as the window does.
- **Progress bar** in the job list while a job runs: percentage, bytes and files done out of the
  total, and an estimate of the time left. Robocopy jobs start copying at once, without listing the
  whole tree first: the bar shows the bytes and files copied so far, and a percentage only when
  the `robocopy /L` pass of versions (or extras deleted first) has given the totals. The copy
  engine also copies while it compares, and shows a percentage once its comparison is done. The
  tray tooltip shows the percentage, or the bytes copied.
- **Activity** (*Activity…* in the main window, while a job runs), refreshed every second: what
  the run is preparing (network connections, shadow copy, link lookup), how far each walk for links
  is (folders read, links found, also while it goes on alongside the copy), each robocopy process
  with its state (listing, versions, copying, done and exit code), files, data, errors and the file
  it is on, and robocopy's latest 500 lines.
- **A busy service**: when the service runs but does not answer within a few seconds, the main
  window says so instead of reporting it stopped; copies go on. The service keeps threads to spare
  for the window (its link walks use threads of their own), and the watchdog restarts it only after
  minutes without an answer.
- **Two modes**:
  - *Copy* (`/E`) never deletes anything.
  - *Mirror* (`/MIR`) deletes destination items the source no longer has. It is shown in red
    and needs an explicit confirmation to save.
- **Network paths** (`\\server\share`) with their own user and password. The service connects
  with `WNetAddConnection2` and needs no mapped drive. Passwords are encrypted with DPAPI and
  bound to the service account: they never leave the service, and the GUI only learns that one
  is stored.
  **Network accounts** (toolbar *Network accounts…*, or the folder's *Account* menu) keep a user
  and password once for every job: a share chooses one of them, the service's own account, or a
  user and password typed for that folder only. A password changed in the account serves every
  job that uses it at once (the window asks, naming them); *Check* connects each share that uses
  the account; an account in use cannot be deleted. The list says which jobs and how many
  folders use each account. Upgrading from an earlier version moves the users and passwords
  typed in the jobs' shares to accounts by themselves, one per user and password (a user found
  with two passwords gets two accounts, the second named "user (2)"), and keeps the jobs file as
  it was in `jobs.json.pre-network-accounts`. Accounts live in
  `%ProgramData%\AGS-Copy\network-accounts.json`, passwords encrypted as above.
  Each source has its own account. Windows allows one user per server in a session, so a job that
  would reach two shares of the same server, or a source and the destination, with different
  users is refused when saved (it would fail with error 1219). The server's name and its IP
  address count as two servers.
- **Speed**:
  - *Automatic* (default): when a run starts the service measures free CPUs, CPU load
    and available RAM. From those it picks processes and threads (`AutoTune`): several threads
    per free core, more over the network, up to a quarter of the free RAM. The run's history
    records the values it used.
  - *Threads* `/MT:n` (1-128) inside each robocopy process, when set by hand.
  - *Processes*: up to 16 robocopy processes side by side, one per top-level folder of the
    source, each with its own threads.
  - Optional `/J` for very large files.
- **Scheduling** in a Windows service: once, daily, weekly, monthly or every N minutes. Runs
  missed while the computer was off can be caught up at the next start.
- **Tray icon** for every user, unelevated. Its colour shows the state (idle, copying, failed,
  paused, service down). It shows a notification when a job ends, and its menu runs jobs and
  opens the configuration.
- **History and logs** per job: the last 200 runs, with robocopy's full log and report.
- **Watchdog**: a second service, `AGS-Copy-Watchdog`, checks the main one every minute. It
  starts it when it has been stopped for two checks in a row, and kills and restarts it when it
  is running but has not answered on its pipe for three checks in a row (or is stuck starting
  or stopping). It does nothing while a Windows Installer setup runs or when `AGS-Copy` is set to
  *Disabled*. To stop AGS-Copy on purpose, stop the watchdog first. The interval can be changed
  with the DWORD `IntervalSeconds` (5 to 3600) in `HKLM\SOFTWARE\AGS-Copy\Watchdog`, read when
  the watchdog starts; the end-to-end test sets it to 5 seconds.

  It also brings back the jobs a crash cut short. A run still marked as running when the service
  starts was interrupted by a crash or a kill; a clean stop cancels its runs first. The history
  says so, and at its next check the watchdog asks the service to run those jobs again (trigger
  *Resumed after a crash*). A job interrupted more than twice in a row is not started again, so a
  job that brings the service down cannot keep it in a loop; it waits for its schedule or a
  manual run. Robocopy runs inside a Windows job object that ends with the service, so a crash
  never leaves a robocopy copying on its own next to the resumed run.
- **Network folders that do not answer**: when a share of the job cannot be reached at the start
  of a run (a NAS restarting, a VPN or a domain controller down), the run tries again every 5
  minutes, 4 times in all, before it goes on and fails as before; a wrong password or account is
  not tried again. The history says how many attempts it took. During the copy each file is tried
  again 5 times, 30 seconds apart (`/R:5 /W:30`), long enough for a share that drops for a minute
  or two; the copy engine does not wait on a file another program keeps open. Jobs saved before
  0.5.13 with the old defaults (2 times, 5 seconds) get the new ones; values changed by hand stay.
- **Updates**: at every start, the configuration window and the tray icon ask GitHub for the
  latest release of `ags-copy-releases`. When it is newer, the window shows a banner and the tray a notification and a
  menu entry. *Update now* downloads the `.msi`, runs it (Windows asks for an administrator) and
  starts the tray icon again. Offline computers just skip the check.

## Architecture

```
AGS-Copy.exe (WPF, elevated)  ──┐
AGS-Copy.exe --tray (unelevated)├── named pipe "AgsCopy.Service.v1" ──► AgsCopy.Service.exe
AGS-Copy.exe --run <job id>   ──┘   JSON lines, one request per connection     (Windows service,
                                                                                LocalSystem)
                                                                                  │
                                                          %ProgramData%\AGS-Copy  ├─ jobs.json
                                                          (SYSTEM + Administrators├─ history\<job>.json
                                                           only)                  └─ logs\<job>\*.log
```

| Project | Content |
|---|---|
| `src/AgsCopy.Core` | Job model, robocopy command builder, output parsers, preview, parallel plan, scheduling, DPAPI and network shares, pipe protocol, copy engine (`Sync/`), texts (`Loc.Strings.cs`) |
| `src/AgsCopy.Service` | Worker service: job store, history, executor, scheduler, pipe server, SFTP (SSH.NET), Microsoft 365 accounts (MSAL), NTFS compression |
| `src/AgsCopy.Vm` | The Azure VM add-on (disk images from snapshots, VHD, restore points), shipped as a zip of its own and loaded by the service only when installed |
| `src/AgsCopy.Watchdog` | Worker service that starts or restarts `AGS-Copy` when it is down or hung |
| `src/AgsCopy.App` | WPF GUI: job tree and editor, endpoint dialogs, history, restore, tray |
| `tests/AgsCopy.Core.Tests` | xUnit tests of the Core logic (they also run on Linux) |

### Points worth knowing

- **Two copy engines.** Robocopy does every Windows-to-Windows job. Jobs with an SFTP or Microsoft 365 endpoint,
  or with compression on a destination without NTFS compression, go to AGS-Copy's own engine
  (`Core/Sync`). Its rules are the same:
  - the source is reached only through `ISourceStore` (list and read);
  - Copy never deletes, and Mirror deletes extras or moves them to the versions folder;
  - files are written under a temporary name and moved in place (on Microsoft 365 the store
    buffers them locally and uploads each straight to its name, see `GraphStore`);
  - files are compared by time (2 s tolerance) and, for plain files, size.

  It does not scan both trees before copying: it reads source and destination folder by folder,
  16 folders at a time on shares (one at a time on SFTP), and hands each folder's copies to the
  copy threads as soon as that folder is compared. With *delete extras first* the copies wait for
  the comparison, which deletes the extras. A share or DFS cannot tell which files changed, so
  the source is read in full at every run; the destination is not: what the engine leaves there
  is kept in a destination index (`DataDir\index`, one per job and destination), and later runs
  compare the source with it. Every 7 days, when there is no index yet, or when the top folder of
  the destination no longer matches the index (emptied, another disk), the run reads the whole
  destination and rebuilds the index. A file deleted from the destination by hand therefore
  comes back at the next full check, not before. **Run now with a full check** (Mode and
  options, under compression) runs the job at once reading the whole destination, for when
  files were deleted, moved or restored there by hand. A folder the index has but the
  destination no longer (a run stopped before it saved the index, a folder deleted by hand) is
  no error: a file copied into it makes it again, an extra already gone counts as deleted, and
  the next run reads the whole destination. A file moved or deleted from the source while the
  run copies it is reported once, not retried. A report lists the first 5,000 errors and counts
  them all; the run's log has every one.

  **Check archive** (same place) reads back every .gz file AGS-Copy wrote in the job's
  destinations, decompresses it and compares it with the CRC-32 and length its gzip trailer
  recorded when the source was read; the source is not read, the versions folder and .gz files
  copied as they were from the source are left out. The run shows in the history as *Archive
  check* and does not count as a backup. A damaged file goes in the report, is renamed with
  `.damaged` and dropped from the destination index, so the next run copies it again from the
  source (a mirror then removes the damaged copy, or keeps it as a version). It reads the whole
  archive: on a NAS it can take hours.

  A folder that cannot be listed because the connection dropped (a file server stalled by a
  snapshot or restarting, error 64) is tried again like a copy: the job's retries, at once. If it
  still fails, it is read once more at the end of the walk, with new connections, before it is
  reported. A folder that is not there or that the account may not read is reported at once.
  Nothing below an unreadable folder is copied or deleted in that run.

  **Slow or unstable lines** (*Mode and options → Slow or unstable connections*). When the line drops
  during a run to or from SFTP or Microsoft 365, or the download of an Azure VM, the run waits for it:
  each call or connection is tried again, waiting 5 s, 10 s, 20 s… up to 5 minutes between attempts, until
  the line has been down for the job's wait (60 minutes by default, 0 to 1440). A dropped SFTP connection is
  opened again and a plain copy goes on from the bytes its temporary file already holds (a compressed or
  encrypted file is written again whole); a Microsoft 365 upload goes on with its upload session; a VM
  disk goes on from its last checkpoint. A download that receives nothing for 2 minutes, or a call with no
  answer in 15, counts as the line dropped. Only failures of the line are waited for: a refused access or
  a missing file is an error at once, and a busy Microsoft service (429, 503) gets its usual attempts.
  Past the wait the run stops, and the next run goes on from there. A wait ends at once when the run is
  stopped. Shares copied by robocopy keep their own retries (*In case of error*); *Restartable copies*
  adds `/Z`, so a large file cut off by the network goes on where it stopped (with *Backup mode* `/ZB`
  already does). The **bandwidth cap** (Mbit/s, off by default) holds the job's SFTP, Microsoft 365 and
  VM transfers under it, all threads together; with robocopy it becomes `/IPG` (a gap after each 64 KB
  packet of each thread), approximate and below the cap on a slow line.

  A full destination stops the run: disk full or quota used up (errors 112, 39, 1295), or any
  other write error while less than 64 MB is free there (a full NAS may answer 1450,
  *insufficient system resources*). The run fails at once, without the retries that would fail
  the same way, and says how much space is left; run it again once there is room and it goes on
  from where it stopped. When the comparison is done, a run that has more left to copy than the
  destination has free says so (a warning: .gz files may still fit). Every job, robocopy ones
  too, checks before it starts that the destination has at least 64 MB free.

  It keeps dates and times but not Windows permissions and attributes. Extra robocopy arguments
  do not apply to it.

- **Robocopy output is translated** by Windows ("New File" becomes "Nuovo file"). The parsers
  never read the labels. A line is a number, a tab and an absolute path (`/FP /BYTES`). Paths
  under the source are copies and paths under the destination are extras. The final table is
  read by position.
- **Parallel runs** have one *root* pass and one pass per top-level folder:
  - The root pass copies the root files. In Mirror mode it also purges destination folders the
    source does not have.
  - It excludes the source folders with `/XD`, so it never touches the folders the per-folder
    passes are copying.
  - If the command line would grow past 30,000 characters (thousands of folders), the job falls
    back to a single process.
- **Permissions**: everyone logged on can read the status (the tray) and the jobs, without the
  text of their scripts. Every other request (edit, run, simulate, read logs) needs an elevated
  administrator. The service checks this on the token of the pipe connection itself, and the GUI
  and `agscopy` send nothing until they know the other end of the pipe is the AGS-Copy service
  (a program that created the pipe while the service was stopped gets no request).
- **Security rules** the service keeps while it works as SYSTEM:
  - names from a listing that Windows would read as something else (`..\`, `C:\`, `name:stream`,
    a trailing dot, `CON`; an SFTP server on Linux allows them) are reported and skipped, never
    used to build a path: nothing is written, moved or deleted outside the job's folders;
  - a junction or link that a user who is not an administrator made in a local destination, in
    place of it, in the versions folder or in a restore folder is never gone through (the item is
    reported; deleting an extra that is a link removes only the link). Links that SYSTEM or the
    administrators own (a disk mounted in a folder) are fine. Destinations users may write in stay
    readable by them: the copies take the destination's permissions;
  - a saved password (network folder, SFTP) is only sent to the server it was saved for: after
    changing the server it must be typed again. In an export each sealed password carries its
    server, and is not used if the job in the file now points elsewhere. Network accounts are
    the exception: they go to any share they are chosen for;
  - `%ProgramData%\AGS-Copy` made by a user before the installation (they would own it) is moved
    aside to `AGS-Copy.untrusted-<date>` and made again;
  - extra robocopy arguments cannot hold switches that could change the source or which
    folders are copied (`/MOV`, `/MOVE`, `/M`, `/JOB`, `/SD`, `/DD`, `/NOSD`, `/NODD`), and file
    exclusions cannot start with `/`;
  - an encrypted file whose header asks for an unusual number of rounds is treated as written
    with another password; a downloaded update must come from GitHub over https and match the
    SHA-256 GitHub publishes.
- Two shares of the **same server with different accounts** are a Windows limit (error 1219).
  Use the same account, or reach one of them by IP address.

## Build

The .NET 8 SDK is not needed on the host. `build/docker.sh` runs `dotnet` in the official
container:

```bash
build/docker.sh build -c Release
build/docker.sh test tests/AgsCopy.Core.Tests
build/publish.sh            # → publish/AGS-Copy (self-contained win-x64)
```

The icon (`src/AgsCopy.App/AGS-Copy.ico`, `Tray.png`) is drawn from the AGS Media mark by
`python3 assets/make_icon.py` (Pillow); the result is committed, so builds do not need Python.

`build/publish.sh` also makes `publish/AGS-Copy-Portable.exe`. The MSI is built with WiX 5,
which runs only on Windows: `build\package.ps1 [-Version x.y.z]` gives
`publish\AGS-Copy-<version>.msi` and `publish\AGS-Copy-Portable-<version>.exe`. On Windows with the SDK: `dotnet build`, `dotnet test`.

### GitHub Actions

`.github/workflows/build.yml` runs on every push and pull request, except those that change only
`*.md` files or the license. The Linux and Windows jobs run side by side; a release waits for both.

- tests on Linux, including SFTP against a throwaway `atmoz/sftp` container: host key check,
  backup with compression and versions, restore from SFTP, copy from SFTP;
- the MSI and the portable exe on Windows, kept as workflow artifacts;
- `build/e2e.ps1` on the same Windows runner. It drives the installed service over its pipe:
  - installs the MSI and starts the services;
  - runs a mirror job with versions and compression, with a file held open, and checks the
    shadow copy, the NTFS compression and the reports;
  - changes the source and checks the versions;
  - restores the earlier state, and checks that restoring into the source is refused;
  - saves a job with two sources: overlapping sources and a shared folder are refused. It then
    runs the job twice and restores both sources from one restore point;
  - shares a folder over SMB with a junction to another folder and one back to the share itself,
    then checks that the first is copied and the loop is not, that the first run copies the
    junction found by its walk at the end without purging an earlier copy of it meanwhile, that
    the next run starts with it, and that a junction added later is found and copied;
  - saves a job with two destinations and *delete extras first*, then checks both copies, the
    extras deleted before the copy, nested destinations refused, and a restore from the second
    destination;
  - makes the watchdog check every 5 seconds, stops the service and waits for the watchdog to
    restart it;
  - checks the activity of a running job (the process copying and its file, robocopy's lines),
    then kills the service during that run, checks that robocopy died with it, and waits for the
    watchdog to bring the service back and run the job again to the end, then puts the watchdog
    back to one check a minute;
  - uninstalls.

  A failed check stops the release.

A `v1.2.3` tag also publishes a release named after it, with both attached, in the public
repository [ags-copy-releases](https://github.com/stefanozanarini/ags-copy-releases): the
downloads stay public even when the source repository is private. The notes list the commits
since the previous tag. That release is what installed copies find when they look for updates.
The workflow needs the `RELEASES_TOKEN` secret: a fine-grained token with *Contents: read and
write* on `ags-copy-releases` only. To release:

```bash
git tag v0.2.0 && git push origin v0.2.0
```

## Install

### MSI (recommended)

Run `AGS-Copy-<version>.msi`. It installs per machine and does five things:

- installs AGS-Copy in `C:\Program Files\AGS-Copy`;
- creates and starts the `AGS-Copy` service and the `AGS-Copy-Watchdog` service (automatic
  start, restart on failure);
- adds the tray icon to every user's logon (it appears at the next logon);
- adds the Start menu entry;
- adds AGS-Copy to *Apps & features*, from where it can be uninstalled.

A newer MSI upgrades the installation in place. Jobs, credentials and history live in
`%ProgramData%\AGS-Copy`, outside the package: upgrades and removals leave them there.

Unattended, or through Group Policy / Intune:

```bat
msiexec /i AGS-Copy-0.2.0.msi /qn
msiexec /x AGS-Copy-0.2.0.msi /qn
```

The package is not code-signed yet: SmartScreen may warn the first time.

### Portable

`AGS-Copy-Portable-<version>.exe` is one file that needs no installation: copy it anywhere
(a USB stick too) and run it. It asks for administrator rights, like the installed version.

- The service's engine runs inside the window, on a pipe private to the process. Jobs, copies,
  summary, layout preview, VSS, versions and reports work the same.
- Nothing runs in the background: scheduled jobs start only while the window is open, there is
  no tray icon and no watchdog. Closing the window stops running copies (it asks first).
- Jobs, history, logs and reports go to `AGS-Copy-Data` next to the exe, so they travel with it.
  If that folder is read-only they go to `%LocalAppData%\AGS-Copy-Portable`.
- Stored network passwords are encrypted for the Windows user and computer that saved them: on
  another PC they must be typed again.
- When a newer version is out, *Update now* opens the release page to download the new exe.

### PowerShell scripts

`publish/AGS-Copy` (from `build/publish.sh`) also holds `install.ps1` and `uninstall.ps1`, which
install the same services without an MSI. `uninstall.ps1 -RemoveData` also deletes the jobs and
history.

## Status

This is the first version. The Core logic is covered by unit tests. The GUI, the services, the
MSI and robocopy itself have not been tried on Windows yet.

Planned next:

- an email report after each run;
- dated backup sets with retention;
- code signing of the MSI.

## License

AGS-Copy is free software, released under the GNU Affero General Public License v3.0
(AGPL-3.0); see [LICENSE](LICENSE). Copyright © AGS Media.

It uses [SSH.NET](https://github.com/sshnet/SSH.NET) (MIT) for SFTP and the
[Microsoft Authentication Library](https://github.com/AzureAD/microsoft-authentication-library-for-dotnet) (MIT)
for Microsoft 365.
