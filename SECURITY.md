# Security policy

## Versions that get fixes

Osmium is provided as is and comes with no support. If a security problem is fixed, the fix goes into the next
release; older releases are not updated. There is no commitment to fix a report or to a time frame. Reports about
unreleased code on `main` are welcome too.

## Reporting a vulnerability

Report security problems privately, through GitHub's private vulnerability reporting:

1. Open the **Security** tab of this repository.
2. Choose **Report a vulnerability**. The form is also at
   <https://github.com/windfastt/osmium/security/advisories/new>.
3. Fill it in and submit it.

The report is private on GitHub: it is visible to you, the repository's maintainers and anyone they add to the
advisory. Please do not open a public issue, pull request or discussion about a vulnerability, and do not publish
details before a release that fixes it is available.

There is no email address for reports, no bug bounty and no fixed response time.

## What to include

- The Osmium version (`osmium version`, or the name of the file you downloaded) or the commit, and the Windows version
  and architecture (x64 or ARM64).
- The affected part (see the scope below) and the steps to reproduce the problem.
- What an attacker needs (for example: the victim opens a crafted archive, a PC on the same network, a local user
  account) and what they can achieve.
- A proof of concept if you have one, such as a small crafted `.osa` file or a script. Do not send private files, or
  passwords and cluster keys that you actually use.
- Whether the problem is already publicly known, and whether and how you would like to be credited.

## Scope

In scope:

- **Archive parsing and extraction.** A crafted `.osa` file that crashes or hangs Osmium, exhausts memory or disk
  space despite its checks, writes outside the destination folder (absolute, drive-letter or UNC paths, `..`,
  alternate data streams, reserved device names), replaces files it should not, drops the Mark of the Web, or gets
  damaged data past verification.
- **Encryption.** Weaknesses in the password-based encryption (AES-256-GCM, Argon2id, PBKDF2-HMAC-SHA512, HKDF), leaks of what
  it is meant to hide (file and folder names, sizes, times, content), or changes to an encrypted archive that go
  undetected.
- **The cluster channel.** Getting past the key check, recovering the cluster key, reading or changing traffic,
  replaying or reordering frames, spoofing discovery, a worker learning more than the samples, blocks and pipelines
  it is sent, or a wrong block from a worker that is accepted.
- **The installer and uninstaller.** Privilege escalation, unsafe file, folder or registry permissions, the firewall
  rule, the PATH change and the Explorer registration.
- **Local integration.** The named pipe between Explorer and the app, the link between the tray process and the window
  process (a second pipe; each end checks that the other is the program folder's other executable, with the same
  rights), and how settings and the cluster key are stored.

Documented behavior, not a vulnerability:

- The checksums of unencrypted archives (CRC-32, XXH3, XXH128) detect damage, not deliberate changes. Anyone who can
  write an unencrypted archive can change it.
- Without the password, an encrypted archive shows: that it is an Osmium archive, its container version, its archive
  id and flags, the key-derivation settings and salt, the number of blocks and the size of each block (unless Hide
  exact sizes was on), the length of the file list (padded, so only roughly), and the archive's total size. File
  names, file sizes, times, methods, the creator and the contents are encrypted.
- Workers see the content of the samples and blocks they compress, and anyone who has the cluster key is trusted.
  PC names, core counts and memory sizes are sent only after both PCs have proven they hold the key, encrypted. The
  cluster's identifier is visible in discovery broadcasts and handshakes. PCs of an older cluster protocol are
  refused, never served with a weaker handshake.
- Trial results from workers are spot-checked (about 5 %, chosen at random for every batch, none for Deflate or
  Brotli); a dishonest worker can make the planner choose a worse pipeline, but every block it returns is checked
  against the request and decoded and compared before it is used.
- The cluster key is stored in plain text in `settings.json`, in the user's profile or in the `data` folder of a
  portable copy. Treat that file like the key itself: anyone who can read it can join the cluster. It is not
  encrypted with the Windows account (DPAPI): a portable copy moves between PCs, and a program running as the same
  user could decrypt it anyway. In memory the key bytes are zeroed once a job no longer needs them.
- A portable copy loads its own libraries from its folder. Keep it in a folder of its own (the ZIP unpacks into one,
  `Osmium`), not in Downloads or a folder other programs or users can write to: a library planted there is loaded
  only if it has the name of one Osmium ships, and Osmium's start-up check then reports it.
- The builds are not code-signed yet, so Windows SmartScreen may warn.
- Problems in third-party components belong with their maintainers (see
  [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)); please tell us if Osmium is affected.

**Sizes say something about the content.** Osmium compresses before it encrypts, so the size of each
compressed block is visible. Someone who has a candidate file can use the sizes to check whether an archive
probably contains it (known-file confirmation). When files that someone else chose are compressed in the same
block as secret files, the compressed sizes can reveal parts of the secret (a compression oracle). "Hide exact
sizes" (Settings → Security; Osmium 0.1 cannot open such archives) rounds every block up, at a cost of up to
12 % in size: it makes these checks less precise, but it does not remove them. When sizes matter, do not put
files that others can choose into the same encrypted archive as secrets. The file list is always padded in
archives made with Argon2id protection.

**Memory.** While Osmium checks a password, the key and the memory the key derivation works in can be written
to the Windows pagefile or hibernation file. Osmium wipes them as soon as it is done (for ZIP and 7z archives, the
ZipCrypto password and the 7z keys it keeps once the archive is closed), but it cannot wipe password text held by
the .NET runtime (strings cannot be wiped) or what the system has already written out.
If that matters, turn off the hibernation file and clear the pagefile at shutdown.

**Crash dumps.** A full-memory dump of a running Osmium process holds whatever the process holds at that moment:
a password while it is typed or used (as text), the passwords the app keeps for open archives (all those of the
session when *Remember passwords until Osmium exits* is on), derived keys, the cluster key, and the data being
compressed or extracted. Such dumps come from Windows Error Reporting when it is set to collect full dumps, from
*Create dump file* in Task Manager, from a debugger, or from a complete memory dump of Windows. Osmium writes no
dumps itself and turns none on, but it cannot keep a dump from holding these. Treat a full dump like the
passwords in it: do not attach one to a public report, and delete it when it is no longer needed.

**Files that change while an archive is made.** Osmium reads each file only while it is the file the scan saw: the
same size and last-write time, the same file (by its creation time on Windows and macOS, its file id on Linux), and
not a link, a pipe or a device. An .osa archive checks every file again this way after everything has been read; a ZIP
file checks each file's size and last-write time again on the open file as soon as it has read it. When a file fails a
check, an .osa archive is not written at all ("… changed after it was scanned. Archive not written."), and a ZIP file
leaves that file out and says so; when files keep changing while they are read, three times in a row, the ZIP file is
not written either. What is **not** detected: a change in place that keeps the file's size and last-write time, as a
program does that writes into a file and then sets its time back, or one that lands within the time resolution of the
drive (2 seconds on FAT32). The archive then holds the bytes as Osmium read them, which can be part old and part new
when the change came while the file was read, and its stored hash is the hash of those bytes, so Test reports the file
as intact. Two cases do catch it: with chunk dedup (the Insane and Exhaustive profiles, or Deduplication set to
Chunks) each chunk is hashed when the file is split and again when its block is read, and a change between the two
stops the archive; and *Move the originals to the Recycle Bin* reads every file again and compares it with the hash
the archive stores before anything moves, so such a file stays where it is. Do not archive files that other programs
are writing to; close them first.

**Genuine builds.** Osmium refuses encrypted archives that are not protected as it protects them (see
[docs/FORMAT.md](docs/FORMAT.md), section 5). A reader can check all of this, but it cannot prove that a writer did
not leak the password through fields that must look random (salt, archive id). The defence is using genuine builds,
which can be checked with the release's provenance attestation (`gh attestation verify <file> --repo
windfastt/osmium`) and, once releases are signed, the code signature.

## After you report

If a report is confirmed and fixed, the plan is to publish a GitHub security advisory with the release that contains
the fix, crediting you if you wish. Until then the report stays private on GitHub. There is no commitment to a fix or
a timeline.
