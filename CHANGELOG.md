# Changelog

All notable changes to Osmium. Versions follow [Semantic Versioning](https://semver.org). The `.osa` container has a
version of its own, independent of the app version: 1.0 up to Osmium 0.1.x, 1.1 from 0.2.0 on.

## [0.2.0] — unreleased

### Fixed
- **Writing .osa:** an archive whose name is close to 255 characters can be written; a file time before 1601 is
  stored as 1601-01-01 with a warning naming the file, instead of failing the archive at the end; Pause and Cancel
  work while the file list is compressed; the file list is compressed once, and the spare-copy rule counts one frame
  as FORMAT §4.1 says; two names that would be stored as the same are refused before the archive is made; a
  temporary name cut short keeps the archive's extension, so the default exclude still leaves a half-written .osa
  out. Opening refuses a file list whose paths are not in order, and block offsets or segment ends that would wrap
  around.
- **Test and salvage:** Test holds the pieces of a file that arrive early within a memory bound. A file whose pieces
  change block often is checked with the blocks it uses kept within the memory limit (each block decodes once when
  they fit, and a block too large to keep is counted while its pieces are hashed); one that cannot be checked within
  the limit is reported as not verified, with a warning, instead of damaged, and `osmium t` checks an .osa within
  `--mem`, as `osmium x` does. A Test job then says that the memory limit stopped the check and that nothing was found
  damaged, also beside files that need a newer Osmium, instead of saying every other file verified. Salvage measures
  what it writes against the size of the archive with a file list too; decodes each different file list once, and at
  most 16 of them; charges every decryption attempt to its budget and lists at most 4,096 frames that are damaged or
  set aside (or one per 4 KiB of the file, when that is more), however they are mixed; marks a frame intact only once
  it parses and keeps this archive's own frames when another file list claims them; sets aside copies of another
  archive's file list in time that grows with the file; refuses a block of an encrypted archive made plaintext even
  when stray frames are not listed; reports a missing or wrong footer as damage and a newer writer's header copy as
  part of the archive; calls a file lost, not waiting for a newer version, when another of its blocks fails to decode;
  uses a password a damaged header's check value refuses only when several frames authenticate, and says so; writes
  its report through a part file, never through a link, with a time that reads the same in every language. When the
  file list is lost, salvage writes block files as extraction does, never through a link or over one, and a newer
  writer's header copy found after the spare file list counts as part of the archive. Salvage shows a header's creator
  no longer than opening the archive shows it.
- **Pause and Cancel when extracting:** a paused extraction stops writing until it is resumed; Pause and Cancel reach
  LZMA decoding and the long filter loops, and Cancel reaches the check of a WinZip AES entry's authentication.
  Running out of memory while decoding BZip2 or PPMd is no longer reported as damaged data. Pause and Cancel also
  reach the image filter's colour pass and a large Brotli block while it decodes.
- **Password check progress:** while the password of a ZIP or 7z archive is checked, `osmium x` and `t` show its
  percentage.
- **Other archive types:** a file whose head is another format is no longer opened as .osa because of an .osa footer
  at its end; a folder entry named `.`, `./` or `/` is the destination itself and is skipped (a file of such a name is
  still refused).
- **TAR:** an archive ending after an extended header, a link or device entry that declares data and a number with
  junk after it are reported as damage, and data after the end is reported; the PAX time always wins, dates before
  1970 and fractional seconds are kept, and a GNU archive with a file dated before 1970 opens; star headers get their
  longer prefix, and backslashes in names become folder separators. A hard link whose file is not selected or was
  skipped is written from the archive: all such links are served by one more pass, and links to the same file copy the
  first one. Extracting with Skip no longer refuses an archive because of hard links that are already in the
  destination. The size check before extracting or testing counts everything that will be read (all headers, entries
  not chosen, every copy made for hard links, chained links), so an archive over the limit is refused before anything
  is written; Test counts only what Test reads.
- **ZIP:** an archive of more than 65,535 entries whose writer kept only the low 16 bits of the count lists all its
  entries instead of only the first (count mod 65,536); a folder entry that really holds data is reported (an empty
  deflate stream, as Java writes, is not). A second large-size extra field, a local name that differs from the central
  one and more central records than the count are damage; a streamed entry's sizes are read in the form they match;
  Unix modes are read only from Unix hosts; folders and links of an encrypted archive list as encrypted and no longer
  ask for a password the extraction never uses; the extended time is read past 2038 and from the local header; PPMd
  with a frozen model is unsupported rather than damaged.
- **7z:** memory, expansion and damage checks match what decoding really does: each LZMA coder is charged for its
  literal tables, the expansion check counts the files of a solid block before the last selected one, every file name
  counts against the file-list budget, and an LZMA properties byte out of range is damage. A file name with a lone
  surrogate now gets a warning (U+FFFD stands in its place). Damage in a selected file that is skipped, and in the
  stored target of a link, is reported by Extract and Test; times or attributes kept outside the header are reported
  as unsupported. Deletion markers are not listed as files, and Test warns about them as Extract does. A ZIP or 7z
  entry whose decoder cannot be set up no longer leaves its decrypting stream open. With Skip, a block whose files are
  all already in the destination is no longer read and its password is not asked for, nor is the password of an
  encrypted block that holds only refused entries. Links in an encrypted block are listed as encrypted (the command
  line's verbose listing marks them) and have their password checked before the start.
- **Compressed files:** a .zst or .tar.zst that starts with up to 64 skippable frames, as pzstd writes, is
  recognised and opens, and a skippable frame of wrapping size is refused instead of hanging the open; every xz block
  header is checked when the data is opened, so an entry with a block Osmium cannot read counts as unsupported and the
  rest of a ZIP still extracts; a single .gz file takes the time in its gzip header when one is set; progress of xz and
  Zstandard files no longer counts the layout scan as bytes read.
- **Extraction:** names up to 255 characters extract and are salvaged; Overwrite replaces a read-only file at once
  instead of retrying; the System attribute is never restored on a file; an archive's `desktop.ini` never replaces the
  one of a customised folder; replacing a link replaces the link itself and says so; a file already there with a
  temporary file's name is never deleted; TAR hard links to a file that was swapped since are refused. The expansion
  and free-space checks count the blocks that must really be decoded and whole clusters, and results count what was
  really written. Mark of the Web reaches every extracted file, including from other formats and salvage. A replace
  denied while the file in its way is going away is tried again within the usual 3 s. After a crash, an Extract here
  into the root of a drive is offered to finish or keep instead of being dropped.
- **ZIP files:** a ZIP that lacks some of the asked-for files never replaces an existing one (the CLI's `--force`
  allows it); the ZIP being written is never put inside itself; files of exactly 4 GiB − 1 byte are left out with a
  plain reason; device names and trailing dots are refused in entry names; already-compressed files (.osa, .txz and
  similar) are stored; skipped inputs are counted once. A file replaced by another after the scan is left out on
  Windows and macOS too, not only on Linux; a file whose size or last-write time changed after the scan is left out
  with "it changed after it was scanned", and no file is read past its scanned size, even one that grows while it is
  read. A ZIP job shows Writing and then Verifying, its progress going on to the end through the check instead of
  starting again.
- **Watch folders:** changing a folder's patterns, settle time, minimum size, profile or output folder takes effect at
  once, and a file is compressed with the settings of the folder that holds it when its job is created, even if
  folders were changed a moment before. After a watcher fails (for example during a burst of copies), the folder is
  rescanned in full, so copies that kept old times are still compressed; each folder retries on its own with a growing
  pause, up to 5 minutes. When Osmium starts, each watch folder compresses the files that arrived while it was closed,
  once each (not files moved in from the same drive), and files still waiting when it stopped are carried over to
  whichever folder owns them now. A wake from sleep restarts the settle time of waiting files, and checking waiting
  files no longer holds up the tray icon. A file whose archive can't be created keeps waiting and is retried less and
  less often, up to once an hour. A file is recorded as handled only once its job exists, so stopping Osmium at the
  wrong moment, or an output folder that can't be created, no longer loses it or archives it twice; a file handed over
  while Osmium exits is compressed after the next start. A file waiting in a nested watch folder is no longer lost
  when that folder is added or removed, and a file that another program keeps open no longer causes other files to be
  compressed again after a restart. A waiting file is no longer skipped when its network folder is unavailable for a
  while. A watch folder at the root of a drive (such as `Z:\`) now compresses its files. A watch folder never takes
  Osmium's own settings, history, logs or temporary files, or anything in a Recycle Bin or System Volume Information,
  so watching a drive's root or your profile folder no longer starts job after job. A folder in a Recycle Bin, in
  System Volume Information or in Osmium's own data folder can no longer be added as a watch folder, and both Settings
  pages say so. Such a folder listed by an older version or by hand is no longer watched, and the Watched folders list
  and the tray say why.
- **Excludes and rules:** `build/**` and `node_modules/**` now exclude those folders under a chosen project folder,
  and `/name` anchors at that folder; rule paths match however they are written; a rule's own pipeline keeps its
  values and the parameter search leaves values that rules set alone; identical files under different rules are each
  stored by their own rules; a forced pipeline is held to the rules and the memory budget; a broken rule is reported
  once and left out instead of failing every job; a rule's regular expression no longer fails with a timeout on a
  busy machine.
- **Sizes and numbers:** option prefixes, sizes and rule patterns read the same under every regional setting; a value
  out of range, a size without digits and a parameter given twice are refused with a message that says so, and a size
  option far below zero, such as `--mem`, is called out of range instead of too large. Settings and rules files also
  say "out of range" for a size or parameter too large for a number.
- **OneDrive and unusual files:** downloaded OneDrive files and folders are archived (online-only ones are still left
  out and never downloaded); very deep folders cannot crash the scan; names that are not valid Unicode, an input's own
  name included, are left out with a warning; hard links changed through another name no longer fail the job.
- **Planning and building:** planning holds only a few groups' samples at a time; coloured logs and text-only PDFs
  are detected as text, object files get no branch filters, and weak signatures no longer force Store; a filter that
  would make a block too large falls back instead of failing the job, and a file that cannot be chunked is left out
  with a warning.
- **Licensing:** every download now carries the license texts it must: `LICENSE.txt`, `THIRD-PARTY-NOTICES.txt` (now
  with full license texts and copyright lines for ZstdSharp/Zstandard, SharpCompress and its Bouncy Castle notice, the
  code SharpCompress carries from other projects (DotNetZip and zlib, Apache Ant's BZip2 with Ant's NOTICE lines,
  Info-ZIP, UnRAR, PPMd, SharpZipLib's LZW decoder, ADC), the LZMA SDK and its NuGet packaging, System.IO.Hashing, the
  .NET runtime, the window's Avalonia, SkiaSharp, HarfBuzzSharp, ANGLE and fonts, the native encoders' LZMA SDK and
  Zstandard code, and Inno Setup) and the .NET runtime's own license and notices (`dotnet-LICENSE.txt`,
  `dotnet-THIRD-PARTY-NOTICES.txt`). Before, the portable ZIP and the command-line executable shipped no license at
  all. The notices say which PPMd code serves which format, describe the window's fonts as modified versions, and name
  the Inno Setup version that builds the installer.
- **Installer:** the optional firewall rule also opens UDP 46511, which LAN discovery of cluster workers needs, and
  the firewall rules cover the command-line tool too. An all-users upgrade, also a silent one run as SYSTEM by a
  deployment tool, first asks every signed-in user's Osmium to quit as Exit does; if a file is still in use, setup
  changes nothing and exits with code 7. An Osmium it closed starts again at that user's next sign-in. An all-users
  uninstall, also a silent one run as SYSTEM, does the same; if a file is still in use, it removes nothing and exits
  with code 1. Uninstalling an all-users copy removes the Run values that start it from every signed-in user, keeping
  those of other copies. The in-use checks that setup and uninstall run elevated load PowerShell modules only from
  Windows' own PowerShell folder and compile nothing. Setup and uninstall never start Osmium elevated from a folder
  its user can change, and the tray no longer starts elevated after setup. An all-users install stays under Program
  Files, replaces an earlier per-user copy and removes the old all-users start-up entry; Start with Windows is always
  the user's own. Turning off the PATH or firewall task on an upgrade removes what an earlier install added, and a
  PATH that cannot be read is left alone. An elevated `Osmium.App.exe --quit` reaches a normal tray, and the other way
  round.
- **`osmium` password prompt:** arrow keys, Esc and other keys that type no character no longer add hidden characters
  to the password (Tab is still a character of it); Ctrl+C cancels the prompt.
- **Settings file:** the start-up log says whether a settings file that could not be used was damaged or only
  unreadable (and left as it is) and whether a copy was kept, instead of always saying it was reset and backed up.
- **Library loading:** the engine and the app logic look for Windows system libraries in System32 only.
- **Settings page:** *Apply* saved a copy of the settings taken when the page was first shown, silently reverting
  anything changed elsewhere since (a cluster key saved on the Cluster page, the tray toggles for the default profile,
  watch folders and lending this PC). It now saves only the settings you edited. The *Verify every block* warning
  appeared when turning verification on instead of off.
- **Cluster keys:** a key pasted with line breaks, spaces, typographic dashes or invisible characters was rejected,
  and extra characters were ignored. Keys are now read the way people paste them, and errors say what is wrong (too
  short or too long, a likely typo, a look-alike character, a checksum mismatch). *Show*/*Hide* works and says what
  it does, *Generate* shows the new key, the key boxes fit a whole key, and *Copy* copies the canonical form. An
  invalid saved key, or a worker that stopped, is shown on the Cluster page, in the tray tooltip and once as a
  notification; *No workers answered* explains what discovery needs.
- **`osmium worker`** without `--key` generated a new random key on every start that matched no other PC. Without a
  key it now refuses to start and says how to get one (`osmium keygen`, or the Cluster page of the app) and how to give
  it (`--key` or the `OSMIUM_CLUSTER_KEY` environment variable).
- **Explorer verbs:** the window or password prompt opened from Explorer stayed behind Explorer, so a password typed
  right away went to Explorer.
- **Compress page:** the prompt for a new archive's password now stays open when the two entries do not match, instead
  of closing and reopening.
- **Keyboard:** Enter in a single-line box runs its action (the cluster key, the settings search, the rule test path).
  The Tune dialog takes Enter and Esc, and Ctrl+Enter from any of its boxes; every list selects all rows with Ctrl+A,
  copies the selected rows with Ctrl+C (as tab-separated text) and opens a row with Enter; on the Compress page, Enter
  opens the Tune dialog for the selected file, as a double-click does, and Ctrl+V adds files copied in Explorer.
  Ctrl+1–8 open the pages, also with the numeric keypad's digits, Ctrl+, opens Settings and Ctrl+Q exits, asking first
  as Exit does. These take Ctrl alone: with Shift or Alt also held (AltGr types characters such as { on many
  keyboard layouts) a digit no longer switches the page.
- **Display:** ports and counts no longer show thousands separators ("46,510"). The Tune dialog shows each codec
  parameter with a fitting editor (checkbox, list of choices, sizes such as `64M`) instead of raw numbers. The Rules
  page no longer discards unsaved edits when shown again, and the settings search waits until you stop typing. Sizes
  and durations are rounded before their unit is picked ("1.0 MiB", not "1024.0 KiB"; "1m 00s", not "60s") and read
  the same under every regional setting. A date outside the calendar of the regional setting shows in the Gregorian
  calendar in `osmium l` instead of stopping the listing, and log file names and default archive names always use it.
- **Planner:** each of a sample's 16 slices read its whole block, so a 4 MiB sample of a 112 MiB block read about
  1.8 GB; slices now read only their own bytes (the samples are identical). The parameter search checked memory
  against the sample instead of the block, so it could choose a pipeline that exceeds the memory budget.
- **Archives made by a newer Osmium:** a block using a newer method or parameter made the whole archive fail to open
  with a message that read like corruption. Now the archive opens and lists, every block this version understands
  extracts, and each of the rest is reported as needing a newer version ("This archive needs a newer version of
  Osmium: block 3 uses method id 63."). Values read from an archive are checked and never clamped.
- **Mark of the Web:** a file extracted from an archive downloaded from the internet lost Windows' "downloaded from
  the internet" mark when the archive marked it read-only (the mark was written after the attribute, and the failure
  was ignored). The mark is now written before any attribute, and a failure to write it is reported.
- **Extracting into a folder with links:** Osmium could write through a symbolic link or junction that was already in
  the destination; it now plans every target before writing and refuses to write through a link. Each file is
  written to a new part file that stays open until it is verified, then moved into place.
- **Canceling an extraction** left partly written `.osmium-part-…` files behind; they are now removed (files that were
  finished stay).
- **Extracting over an existing folder** could change that folder's attributes and dates; Osmium now sets them only on
  folders it creates, and never makes a folder it creates read-only or a system folder.
- **Names that differ only in case** (`Makefile`, `makefile`) could replace each other on Windows; the second is now
  renamed and reported. An entry that matches an existing file only through its short 8.3 name gets a free name
  instead of replacing it.
- **Renamed files could collide:** when extracting next to existing files, two files could be given the same new name,
  or a renamed file could take the name of another file in the same archive (`report (2).txt`). Every file now keeps
  its own name or gets one that nothing else uses.
- **Memory when extracting:** Osmium reserved memory only for the first step of a block's decoding, so some archives
  could make it use more memory than its limit; it now reserves for the largest step, and a block whose stored sizes
  or pipeline differ from the file list's is refused before it is decoded.
- **Passwords on the command line:** a password option without a value, or an empty password, no longer writes an
  archive without encryption (an empty password is refused in the app too), and `--password-stdin` reads UTF-8 (a
  byte order mark is ignored). A number option that is too large or not a whole number (`--kdf-iterations`,
  `--threads`, `--mem`, …) is refused with a message instead of ending the command line with an error report.
- **Remote workers and encryption:** `osmium a --encrypt --workers …` no longer sends the blocks of an archive
  encrypted with a typed password to remote workers; as with `--password`, that needs `--allow-remote-encrypted`.
- **Salvage** never replaces the archive it reads, also when the destination reaches it by another path, and tries at
  most two copies of an encrypted archive's header, so a damaged or crafted file cannot keep it deriving keys for
  hours.
- **Insane and chunk dedup:** a file that repeats a chunk, such as a run of zeros, could not be archived; each
  repeated chunk is now stored once.
- **Memory while compressing:** finished blocks waiting to be written were not counted against the memory limit;
  they now keep their share until they are written, so the next block to be written can always finish. The memory
  estimate for Zstandard levels 20–22 with large windows follows the level's tables instead of being too low.
- **Reading the files to compress:** every source is read only while it is the file the scan saw (checked by its file
  id), duplicates are read from that same file, and pipes and devices are left out of the scan instead of being
  read. A malformed PE or BMP header can no longer stop planning.
- **Password protection:** checking the password of an archive protected with PBKDF2 (Compatible) no longer waits
  for another job's Argon2id key derivation; an archive is never made with more key-derivation work than the Maximum
  preset; and ZIP and 7z archives wipe the ZipCrypto password and the 7z keys they keep once they are closed.
- **Names shown in the app and the CLI:** invisible, bidirectional, joining and look-alike characters in names are shown
  as `<U+202E>`-style markers in every view, while emoji sequences and joined scripts stay readable; a backslash in a
  name is no longer shown twice escaped in error lines; a second variation selector after a symbol is shown as a marker,
  also with a combining mark between them, so a name with one selector and a name with several no longer look the same.
  Long archive comments, creators and profiles are capped where they are shown, and tray names and the command line's
  progress line are never cut inside a character or a marker. An archive's planner log (the Archives page and
  `osmium explain`) is shown line by line, each line capped and at most 5,000 lines.

### Added
- **A new window and tray.** The app is two programs in one folder: the tray (`Osmium.App.exe`, with the same name,
  arguments, Explorer verbs and Start with Windows entry as before) and the window (`Osmium.Window.exe`), which the
  tray starts when it is needed and which stays for three minutes after it closes, so it opens again at once. Both are
  compiled to native code and the app no longer ships the .NET Windows Desktop runtime; beside them are the libraries
  the window draws and shapes text with (`libSkiaSharp.dll`, `libHarfBuzzSharp.dll`, `av_libglesv2.dll`), the licences
  of its fonts, and the command-line tool with its .NET runtime. The window follows the Windows theme, light or dark.
  Setup first closes a running Osmium, its window included, and removes what the Windows Forms version shipped and
  this one does not (its program, the .NET Windows Desktop runtime with its translations, debug symbols).
- **Archives page:** browses every archive Osmium reads. Archives open in the background with progress and Cancel; the
  password and protection questions come in order, each defaulting to Cancel. A folder tree sits beside the file list,
  with a path bar; names sort naturally with folders first, and search covers every name (substring or glob). Extract
  all, Extract selected and Test run as jobs. A double-click opens one file from a private temporary folder (asking
  first for programs and scripts); changed copies are listed in one banner and can all be saved, and copies from
  encrypted archives are kept apart and labelled as not encrypted. Drag and Ctrl+C hand out up to 1,000 files and
  256 MB. Damaged .osa archives, and a file named .osa that no format recognises, offer Recover files. While a file
  opens from a password-protected ZIP or 7z archive, its dialog shows "Checking the password" with its progress; dates
  outside the calendar of the regional setting show in the Gregorian calendar; the planner log is shown line by line,
  capped. Lists stay fast with 100,000 entries.
- **Compress page:** choose an .osa archive or a ZIP file; the preview and per-file patches match the job that runs,
  and a pipeline chosen in the Tune dialog becomes the file's patch. Its analysis follows Threads under Performance,
  as the job does, at most eight files at once. **Jobs page:** the running job, outcomes and logs (long lines wrap;
  Copy takes the whole log). **Password dialog:** strength hint, Caps Lock warning, retry line.
- **Log page:** Osmium's log followed live as it is written (the tray's log, which also holds the window's lines). It
  keeps the last 2,000 lines and says so once older ones are dropped. Pause holds the list while lines keep arriving;
  the level choice and the search narrow it; Copy takes the selected lines or every line shown; Save as writes the
  lines shown through a temporary file, under a suggested name with a Gregorian date under every regional setting;
  Open log folder. Messages and levels are shown escaped.
- **Settings page:** a warning banner shows what the last load of the settings file repaired or could not use: a
  damaged or unreadable file and each value dropped or brought into range (at most twenty, the rest in the log).
  Screen readers read its whole text and announce it; it goes away once a load has nothing to report. In Watch
  folders, adding a folder inside or around another asks first, a folder listed twice is refused, and the Watched
  folders list shows each folder's state.
- **Cluster page and tray:** while this PC lends itself, the Cluster page shows how many coordinators are connected,
  how many tasks run and are done and how much was received, and the status line names the coordinators and tasks
  done; a portable copy says "Portable mode" there. The tray's Extract archive offers every archive type the Archives
  page opens. Watch folders and Lend this PC say "(not running)" in the tray menu when they should run but do not, and
  a notification's click opens the job, the Jobs, Cluster or Settings page it is about.
- **Lab:** closing the window during a Lab run asks first, names the run with any unsaved pages and offers Keep
  running; the tray's exit question names the run as well.
- **Opening files and folders:** the window starts Explorer by its full path from the Windows folder, and every file,
  folder, report, licence or link it opens has the Windows folder as its working folder, so a program started on a
  file from an archive does not look for its libraries among the archive's other files.
- **Explorer:** Osmium menu on ZIP, 7z and TAR files; Compress to ZIP (warns that a ZIP is not encrypted); Extract
  here goes through a staging folder and never scatters files; Extract to uses a safe folder name; a retry prompt
  after a wrong password. The installer adds Send to ZIP and removes every menu it ever registered.
- **Encrypt new archives by default** now covers Explorer verbs (asks for a password) and watch folders (they pause,
  visibly, instead of writing a plain archive).
- **Jobs:** extract and test every archive type Osmium reads; warnings go into the job log ("Completed with
  warnings"); jobs run one at a time so their memory never adds up; history and settings are written atomically and a
  damaged history file no longer stops Osmium; tray texts say what really happened. A paused extraction of any type
  stops writing until it is resumed, and while the password of a ZIP or 7z archive is checked, extract and test jobs
  show "Checking the password" with its progress instead of sitting at 0%. Watch folders never miss, repeat or misname
  a file, say why a folder is paused and recover a failed watcher.
- **Shortened paths:** a path shortened in the middle is never cut inside a character made of two code units or inside
  an escape marker; it uses the same cut rule as all other shortened text.
- **Use only the built-in encoders** (Settings → Compression) and `--encoders auto|native|managed` on the command line
  (`a`, `lab`, `tune`, `worker`); `osmium version` names the encoders in use. After Osmium closes unexpectedly while
  compressing, the next session uses the built-in encoders and says why. The window's Lab measures with the encoders
  the jobs use.
- **Spare copy of the file list and header.** Archives of 1 MiB and more whose file list is small next to their data
  (at most 2 % of it) keep a second copy of their file list and header at the end, which costs the size of the file
  list plus 4 KiB. If the main copy is damaged or unreadable, as with a bad sector, Osmium opens the archive from the
  spare and tells you so; *Test* also checks the spare. `osmium a --spare-copies auto|always|never` chooses when they
  are written, and `osmium info` shows an archive's own .osa version and whether it has a spare copy. The .osa
  container is now version 1.1. Archives of version 1.0, made by Osmium 0.1.x, keep opening, testing and extracting
  as before, and Osmium 0.1.x opens, tests and extracts 1.1 archives whose blocks use only the methods it knows, spare
  copies included (archives with the new methods: see Osmium CM2 below).
- **Argon2id password protection.** Encrypted archives get their key from Argon2id with 1 GiB of memory by default
  (Settings → Security → Password protection: Standard, Strong, Maximum, or Compatible for archives Osmium 0.1 must
  open; on the command line `--protection standard|strong|maximum|compatible`). Osmium 0.1.x refuses an archive
  protected with Argon2id before it asks for the password ("Unsupported key-derivation function."). Archives compressed
  in the app use the protection chosen in Settings. Archives made with earlier versions keep opening. Encryption stays
  AES-256-GCM.
- **Hide exact sizes** (Settings → Security, or `--hide-sizes`) pads encrypted blocks so their exact sizes are hidden,
  at a cost of up to 12 % in size; Osmium 0.1 cannot open such archives.
- **Opening encrypted archives safely:** an archive whose key derivation would need more memory or time than allowed
  is refused before the password is asked for, saying which option allows it (`--mem`, `--allow-slow-kdf`,
  `--allow-weak-protection`); `osmium info` says whether the password was verified.
- **Open other archive types from the command line.** `osmium l`, `x`, `t` and `info` work with ZIP, 7z, TAR (also
  .tar.gz/.tgz, .tar.bz2/.tbz2, .tar.xz/.txz and .tar.zst) and single compressed files (.gz, .bz2, .xz, .zst).
  Password-protected ZIP (ZipCrypto and AES) and 7z archives are supported. Archives are recognised by their content,
  so a renamed file still opens. RAR archives are not supported. The app's Archives page and Explorer menu open them
  too.
- **Safe extraction for every format.** Osmium writes only inside the folder you chose, never creates or follows
  links, refuses reserved device names, and renames files whose names Windows does not allow, saying so. It checks
  each file against the checksum the format stores: CRC-32 for ZIP and 7z, the authentication code of AES-encrypted
  ZIP entries, and the gzip, bzip2, xz and Zstandard checks. TAR stores none, and `osmium t` says so. An archive that
  would expand to more than 1,000 times its size and more than 1 GiB stops unless `--force` is given. Files from
  downloaded archives keep the mark that they came from the internet. A password counts as right only when data it
  decrypted passes a checksum; a wrong password writes nothing, and it is reported after a few small checks rather than
  after decrypting the whole archive.
- **Writing ZIP files:** `osmium a name.zip` writes a ZIP file other tools open (before, it wrote `name.zip.osa`); names
  of types Osmium cannot write are refused with a reason. The finished ZIP is read back and checked before it appears,
  and a file that changes while it is read is left out, never stored torn. ZIP files are not encrypted; for a password,
  use an encrypted .osa archive.
- **Verifiable downloads:** every release file carries a build provenance attestation, so
  `gh attestation verify <file> --repo windfastt/osmium` shows that it was built by the repository's own workflow from
  the published source; a modified copy fails the check. CI builds drop machine-specific paths, so a commit builds to
  the same files wherever it is built.
- **Osmium CM2**, a new context-mixing codec (method id 8): bit-history models, contexts from an approximate x86/x64
  instruction decoder (opcode, ModRM, prefixes, previous instruction) and a larger mixer. With the new **x86v2**
  filter (id 71), which converts RIP-relative operands as well as CALL/JMP targets, Ultra made a 124.1 MiB folder of
  Windows program files 22.98 % of its original size, against 27.29 % for the previous release on the same folder
  and 25.60 % for ZPAQ -m5 (sizes measured on one Linux machine; timings were not comparable because the machine
  was loaded). On the 16 MiB mixed test folder Ultra's archive is 8.3 % smaller. CM2 needs about 1.1 times the time
  of Osmium CM and the same memory. x86v2 also helps the faster profiles on x64 code (about 7 % smaller with LZMA).
  Archives with a CM2 or x86v2 block need Osmium 0.2.0 or later. Osmium 0.1.x refuses such an archive whole while it
  reads the file list, extracts nothing and says "Method 8 is not supported by this version of Osmium (archive made
  by a newer version?)." (71 for x86v2). Osmium CM stays unchanged, so existing archives decode as before.
- `osmium license` prints the license and third-party notices; `osmium version` and the help text state Osmium's
  license and that Osmium comes without warranty.
- **`osmium salvage <archive> <destination>`** recovers what can be trusted from a damaged archive. It scans for
  intact frames without relying on the footer or the index, writes only files whose blocks and own hash verify (or,
  when the index is lost, each verified block as `block-<n>.bin` with a report of its pipeline, sizes and hashes),
  and lists every file it could not recover and why. Encrypted archives need the password and an intact enough
  header; archives stored inside an archive are never mistaken for it. It refuses to write more than the expansion
  limit or the free space allows unless `--force` is given, and exits with 0 only when nothing was lost. It uses the
  spare copies of the file list and header when the main ones are lost, including the key of an encrypted archive
  whose header is destroyed, and writes recovered files by the same rules as extraction.
- **About Osmium** (tray menu and Settings page): version, engine fingerprint, license, and buttons that open the
  license and third-party notices.
- Exiting asks first when the Settings, Rules or Cluster page has unsaved edits.
- **Move the originals to the Recycle Bin after a verified compression** (Settings → Compression, off by default).
  An input moves only when the job finished with every block verified and no warnings, the archive holds it unchanged
  under a name Osmium can extract, a folder holds nothing that was not archived (hidden, system and excluded files
  count) and no links or cloud placeholders, the archive is not inside it, and it is on a fixed local drive. Each
  input is checked again just before it moves: every file it holds is read again and must match the hash the archive
  stores for it, so an edit that keeps a file's size and time, or a change to one of several identical files the
  archive stores once, keeps the input where it is, as does canceling the job during this check. An input that holds
  data in an alternate data stream, which archives do not keep, stays too (only the mark of the web may be left
  behind), as does a folder holding names that differ only in case, since extraction on Windows could not give both
  back. A folder holding an empty folder that the archive does not hold (hidden, system or excluded) stays, since
  extraction would not bring it back, and so does a file with other names (hard links), whose move would free no
  space. Nothing more moves once the archive itself has changed after it was checked, a paused job moves nothing until
  it is resumed, and an item Windows moves without being given it stops the operation. Windows is never
  allowed to delete anything permanently or to take along items it was not given (such as a web page's `_files`
  folder). The job log names what moved and why the rest stayed; the job summary, history and notification count
  both.
- **Tests:** golden vectors that pin the output of every Osmium CM model set and every filter, planner tests with
  scripted trial results (successive halving, parameter search, Store preference, the top-two race, thread-count
  independence), sampling and memory-limit tests, tests for archives from a newer version, cluster-key parsing and
  settings-editing tests.

### Changed
- **License:** Osmium is now licensed under the MIT + NO CLAUDE License (MITNC-1.0, SPDX `LicenseRef-MITNC-1.0`):
  MIT terms for everyone except Anthropic, PBC and its affiliates, to whom it grants no rights. Releases up to 0.1.1
  remain under the MIT License.
- **Zstandard 1.6.0 in the built-in codec (ZstdSharp 0.9.1).** It fixes CVE-2026-124851, through which a crafted
  `.zst` file or Zstandard entry in a ZIP file could put uninitialized memory or stale data into the extracted file.
  Zstandard blocks compressed with long-distance matching (which windows of 128 MiB and more turn on) get slightly
  different bytes; they decode as before, and every archive keeps opening in this and earlier versions. Cluster PCs
  with the old encoders (`managed-1`) and the new ones (`managed-2`) do not work together. The native encoders are
  built from Zstandard 1.6.0 too (`native-2`).
- **Stricter command line:** commands refuse extra arguments, out-of-range numbers and blank `--include` patterns;
  `t` honours `--include` for .osa; an `--include` that matches nothing fails; SIGTERM and SIGHUP cancel cleanly; if
  workers cannot be searched for, compression warns and runs locally. Text from .osa archives is shown escaped in
  every command, `--include docs` selects the folder, and `x` refuses a derived destination that is a link. Invalid
  JSON in a rules file names the line and position. An unknown option is refused (and shown only by its first
  characters, so a mistyped password is never printed), `--` ends the options, and each command accepts only the
  options it uses. `osmium t` exits with 3 when every file verified but there were warnings, with 4 when none was
  found damaged but some could not be checked within the memory limit (`--mem`), and with 2 after an error. More than
  1,000 files of the same name in an archive of another format are refused.
- **Cluster:** every block a worker returns is checked against the request before it is decoded, and the result is cut
  off at the size the block can need; a worker that returns a wrong block is quarantined and the block is compressed
  locally. Trial spot checks are drawn at random, and an honest worker whose trial fails (for example for lack of
  memory) is no longer quarantined. A slow, stuck or unreachable worker no longer hangs a job or leaves connections
  open; offline workers no longer add 10 s each to the start of a job, and a bad worker address no longer fails it.
  Workers check every size and count before allocating and accept at most 4 connections per PC and 16 in total.
- **Cluster protocol version 2:** an authenticated handshake; PC names, cores and memory are exchanged only after it.
  **Update all PCs in a cluster together**: older versions are refused with a message. Discovery lists each worker
  once (at most 32, never the PC itself), an unanswered probe no longer fails a job on Windows, and
  `osmium worker --bind IP` limits a worker to one address.
- **Balanced:** large groups are cut into 32 MiB blocks instead of 64 MiB, so they compress and verify in more blocks
  at once, for an archive about 0.6 % larger (35,392,814 against 35,188,250 bytes on a 124 MiB Windows application
  folder). Near-identical files or versions that together exceed 32 MiB no longer share a block and compress worse;
  two versions of a 22 MiB file went from 7.7 MB to 11.7 MB. For such folders, set *Solid block size* to 64 MiB. A
  single WAV or BMP of up to 64 MiB still gets its audio or image pipeline in one block.
- **Parameter search:** Ultra and Insane screen each step of their search on a smaller sample first and compress only
  the promising variations in full, where that cuts the work.
- **Profiles:** Ultra, Insane and Exhaustive use CM2 instead of Osmium CM; x64 code gets the x86v2 filter, 32-bit x86
  code keeps the x86 filter and is grouped separately. Forbidding `cm` or `x86` in rules or settings also forbids the
  newer member of the family, and `cm.*` parameters apply to CM2. The CM memory setting goes up to 1 GiB (24); the
  experimental 4 GiB table option is gone, since CM2 at 1 GiB compresses better than Osmium CM at 4 GiB.
- **Robustness:** a truncated context-mixing stream now fails where it ends instead of decoding to its declared
  size, and a block whose data makes a decoder fail unexpectedly is reported as damaged on its own instead of
  stopping the whole extraction.
- **Website:** rebuilt from the real product. The mock-ups of the tray and the main window (with invented data) are
  gone; fonts are served from the site itself (no requests to other sites); claims are qualified; the footer states
  the license and warranty disclaimer, third-party notices, trademarks, benchmark conditions and privacy. The page is
  generated by `tools/site/build.py` from the repository's data.
- **Docs:** BLUEPRINT describes only what is built (unbuilt ideas are marked planned); README, BENCHMARKS and ROADMAP
  claims are qualified. The settings-reference generator (`tools/settingsdoc`) and benchmark corpus builder
  (`tools/bench`) are in the repository. ROADMAP lists what 0.2.0 is building.
- **Tools:** `tools/crosscheck.py --only` runs selected tool families and accepts a relative path to Osmium;
  `tools/site/fetch_screenshots.py` imports the screenshots CI renders with the real app.
- **CI:** every test suite, the tray's and the window's included, also runs natively on Windows ARM64, where the
  release's ARM64 downloads are checked to be ARM64 code and get the installer tests (upgrades over a running 0.1.1
  included), the UI self-test and a CLI round trip; a failing test suite on Windows could pass unnoticed when another
  suite ran after it, now every suite's result counts; the UI self-test runs the tray and the window, does real work
  on a generated sample folder and renders every page, dialog and tray state at a fixed size in light and dark; the
  product page and the settings reference are checked against their generators. A compatibility check builds Osmium
  0.1.1 from its tag and has it test and extract archives made by this version, and refuse, writing nothing, those it
  cannot read.
- **Rules files** keep `&`, `<`, `+` and non-ASCII characters readable instead of writing `&`-style escapes.
- **Compressing:** the check of a new archive now also fails when the archive opens with any warning or its spare
  copies do not check out; such an archive is never kept.
- **Releases:** a release tag must be a SemVer `v` tag whose version matches the build's; every executable carries
  that version and CI checks it, along with the .NET runtime versions the third-party notices name. A published
  release is never changed: files are uploaded to a draft, files left over from an earlier run are removed, and the
  release is published last. CI actions are pinned to commits, warnings fail CI builds and every package, transitive
  ones included, is audited. The standalone command-line executable is about half the size, and downloads no longer
  carry debug symbols.
- **Product page:** fits every width from 320 px (the sections fold into a menu), has a skip link, visible focus
  and Escape to close the menu and tips, says which platforms each release was tested on, explains how to check the
  SHA-256 sums and the build attestation, and shows failed benchmark runs. Its generator escapes what it inserts, the
  screenshot import checks image sizes before decoding, and `tools/crosscheck.py` runs its tools without a shell.
- **Encrypted archives:** Osmium refuses archives that claim to be encrypted but are not, that hold unprotected data
  beside the encrypted parts, or that are protected more weakly than any Osmium preset. Encrypted archives no longer
  show the Osmium version in the clear. A change to an encrypted archive is reported as damage or a change, never as
  an archive made by a newer version of Osmium.
- **File lists are checked as they are read:** a list that declares more entries or blocks than it holds, more entries
  or deeper paths than the import limits allow, or names that would add up to gigabytes of text is refused before
  memory is spent on it.
- **Single compressed files** extract next to the archive. One without a compression extension extracts as
  "name (decompressed)", so it never replaces itself.
- **Extraction, also of .osa archives:** the archive being read is never replaced, even when the destination reaches
  it through another path. A file already in the destination where the archive has a folder gives the folder a free
  name; a folder there is never replaced by a file. A long name that needs a free name is shortened to stay within
  255 characters, and a name that cannot be created fails at once instead of being retried.

## [0.1.1] — 2026-11-24 — patch release

### Fixed
- **Analysis:** files without a byte-order mark were classified as UTF-16 text whenever ≥ 40 % of odd bytes were zero
  and ≥ 40 % of even bytes printable — which little-endian integer tables satisfy, so they never got the delta and
  transpose candidates meant for them. Thresholds are now 90 %/90 %, with regression tests both ways.
- **Planner:** hill-climbing no longer "optimizes" resource limits (CM memory, LZMA dictionary, PPMd memory) on small
  samples, where a smaller table could win by hash-collision noise and then lose on the full block.
- **Settings that had no effect are now wired:** *CM: all context models* and *Distribute symmetric codecs*
  (Experimental), the *Ask* and *Folder* output modes for Explorer quick-compress, *Remember passwords until Osmium
  exits*, automatic Explorer re-registration when Integration settings change, and a worker restart when its port,
  slots, memory or key change. Theme and invocation batching are marked "restart required".
- **Tray app:** the tray menu could stay closed on first open (empty `ContextMenuStrip`); the Tune dialog could throw
  on open (`BeginInvoke` before handle creation); timer errors could pop a dialog every half second; fonts were
  allocated per settings row and per menu open (GDI leak); settings re-rendering skipped disposing half its controls;
  exit could stall ~2 s waiting on the IPC server; list columns did not scale with DPI; the Rules splitter was clamped
  before layout; *Copy all* on an empty log threw.
- **Robustness:** the final atomic renames (archive commit, extracted files) retry for up to 3 s when antivirus or
  indexers briefly lock a just-written file; encrypted archives derive their key once instead of twice after writing.
- **CLI:** the summary line reports total time including planning (Insane spends most of its time planning).
- **Installer:** Pascal identifiers renamed to avoid clashes with built-ins.

### Changed
- **Planner:** independent groups (text, code, audio, …) are now planned concurrently through one shared pool of
  trial slots instead of one after another. Plans and archives are identical; on the 16 MiB mixed test folder,
  Ultra's planning time fell from 428 s to 292 s on 4 cores (483 s → 346 s in total).
- **CI:** a `v*` tag publishes its release with this changelog's section as the release notes.

### Added
- Planner fixture tests (random → Store, text → text codecs, records → delta/transpose, x64 PE → branch converter,
  WAV/BMP → predictors with parsed geometry, rule-forced pipelines win). 60 core + 15 desktop tests.
- `docs/SETTINGS.md` — every setting, profile and codec/filter parameter, generated from the code.
- `tools/crosscheck.py` and `docs/BENCHMARKS.md` — reproducible comparison with zip, bzip2, Brotli, Zstandard, xz,
  7-Zip (LZMA2 and PPMd), lrzip and ZPAQ, with every round trip verified.
- Product website: `docs/index.html` (GitHub Pages serves it from `/docs`; pages ask search engines not to index them).
- `ROADMAP.md`: next steps, starting with the gaps the benchmarks found (x86 code against ZPAQ, planning time).

## [0.1.0] — 2026-11-24 — first implementation

- `.osa` container: per-block pipelines, CRC-protected frames, length-prefixed index, dedup segments,
  AES-256-GCM encryption with hidden file names, salvage-friendly frame headers.
- Codecs: Osmium CM (original context mixing), LZMA, PPMd, Zstandard, Brotli, BZip2, Deflate, Store.
- Filters: x86/x64 and ARM64 branch converters, delta, byte-plane transpose, 16-bit PCM (+LMS), 2-D image (MED),
  text dictionary + capitalization.
- Planner: signature/structure analysis, stride detection, profiles Store → Insane (+ Exhaustive), successive-halving
  trials, hill-climbing, top-2 race, whole-file and FastCDC chunk dedup, rules/patches with provenance and explain.
- Cluster: pairing-key workers, ECDH + HKDF + AES-GCM channel, LAN discovery, distributed trials and blocks with
  local verification and quarantine.
- CLI (`osmium.exe`), WinForms tray app (`Osmium.App.exe`), Inno Setup installer, GitHub Actions CI.
