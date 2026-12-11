# Osmium — Blueprint

> **Osmium** (the densest naturally occurring element) is a Windows desktop compressor/archiver whose one
> overriding goal is the **smallest possible lossless output**, with every speed/ratio trade-off exposed — from
> "Fast" to "Insane" and an experimental "Exhaustive" mode where hours of CPU per gigabyte are acceptable.

Companion documents: [FORMAT.md](FORMAT.md) (binary spec) · [PLAN.md](PLAN.md) (phases, multi-agent process)
· [CHECKLIST.md](CHECKLIST.md) · [IMPROVISATION.md](IMPROVISATION.md) (critic review, changes, backlog).

## 1. Goals and non-goals

**Goals**
1. Best-in-class ratio through: per-block pipelines (reversible filters + codec + tuned params), a context-mixing
   codec, dynamic per-file analysis, trial compression with successive halving, parameter search, dedup, and
   similarity-ordered solid blocks.
2. Every knob available: a large multifaceted settings surface, per-file manual overrides ("patches") and rules,
   experimental features behind an explicit switch.
3. Scale out: spread trials and heavy block compression over other PCs on the LAN, securely.
4. First-class Windows citizen: notification-area (tray) app, Explorer context menu, `.osa` association,
   watch folders, installer, CLI.
5. Never lose data: verify before commit, atomic writes, integrity hashes everywhere, deterministic codecs.

**Non-goals (v1)**
- Writing 7z, RAR or TAR archives, and reading RAR. Osmium writes `.osa` archives and ZIP files (`osmium a name.zip`,
  never encrypted); it opens, tests and extracts ZIP, 7z, TAR and single compressed files (.gz, .bz2, .xz, .zst) from
  the command line.
- Bit-exact recompression of embedded deflate (PNG/ZIP/PDF) and lossless JPEG recompression — requires
  native libraries (preflate, packJPG/lepton) that cannot be used managed-only; backlog.
- Top-level Windows 11 context menu (needs a signed sparse MSIX package) — backlog.

## 2. Architecture

```
                         ┌────────────────────────────── Windows only ──────────────────────────────┐
 Explorer verbs ──┐      │  Osmium.App.exe (tray process, native code)                              │
 Send To / CLI ───┼─pipe─┤   TrayHost · jobs · notification-area icon and menu · Explorer verbs ·   │
 Installer ───────┘      │   cluster worker · Win32 adapters: registry, theme, icons, power         │
                         │        │ link pipe (".link", current user only)                          │
                         │  Osmium.Window.exe (window process, Avalonia, native code)               │
                         │   MainWindow pages · TuneDialog · SettingsRenderer · dialogs             │
                         └───────────────▲──────────────────────────────────────────────────────────┘
                                         │ references
 ┌──────────────── net10.0 (cross-platform, unit-tested on Linux) ────────────────────────────────────┐
 │ Osmium.Desktop   settings model + [Setting] descriptors · IPC protocol · coalescer ·               │
 │                  shell registration plan · tray text · watch-folder settle engine                  │
 │ Osmium.Core      Container (.osa) · Codecs · Filters · Analysis · Planning · Rules · Jobs ·        │
 │                  Distributed (secure channel, discovery, scheduler) · Crypto · Hashing             │
 │ Osmium.Cli       osmium.exe: a / x / l / t / analyze / explain / lab / tune / worker / rules check │
 └────────────────────────────────────────────────────────────────────────────────────────────────────┘
   Engine dependencies (managed): ZstdSharp.Port · LZMA-SDK (7-Zip C# SDK) · SharpCompress (BZip2, PPMd) ·
   System.IO.Hashing · BCL (Brotli, Deflate, AES-GCM, ECDH, HKDF, PBKDF2, SHA-256). The window adds Avalonia with
   SkiaSharp, HarfBuzzSharp and ANGLE (native libraries beside Osmium.Window.exe).
```

Data flow for compression:
`scan → rules pre-pass → analyze (sniff + stats) → rules → dedup → group & order → plan pipeline per group
(trials / search, possibly distributed) → compress blocks in parallel (memory-budgeted) → verify each block →
write blocks + index + footer to .tmp → verify archive → atomic rename`.

## 3. Container format (summary — full spec in FORMAT.md)

```
[Header + TLV extensions + CRC32] [Frame]* [Index frame] [Footer 32 B]
Frame      = "OBLK" | flags | frameNumber | bodyLength | CRC32 | body
Block body = descriptor (stages + per-stage input sizes + named params) | rawHash XXH128 | payloadHash XXH3 | CRC32 | payload
Index      = an ordinary (compressed, optionally encrypted) frame: block table + front-coded entries + metadata
Footer     = indexOffset | indexLength | archiveId[0..8] | CRC32 | "OSAE"
```
- Each **block** is an independent unit with its own pipeline, so the planner can mix codecs inside one archive.
- **Entries** (files, dirs) reference ordered **segments** `(frame, offsetInBlock, length)`. Dedup and files
  spanning blocks fall out naturally.
- Integrity: CRC-32 on every structural header, XXH3 of each payload (quick test), XXH128 of each raw block and
  each file.
- Forward compatibility: critical/ignorable header flags and extension records; unknown methods disable only the
  affected block.
- Frame headers carry magic + frame number + CRC, so a lost index can be salvaged by scanning.
- Encryption: Argon2id (kdf 2, 1 GiB, 2 passes, 4 lanes by default; PBKDF2-HMAC-SHA512, kdf 1, for archives Osmium 0.1 must
  open) → HKDF → AES-256-GCM key + password verifier; the *whole* block body (descriptor,
  hashes, payload) and the index are encrypted, so no plaintext content hash or file name is exposed.
- Frames are written in the order of the plan, whatever order parallel compression finishes them in; the index maps
  segments to frame numbers.

## 4. Codecs

| Id | Codec | Implementation | Key parameters (range, default) | Notes |
|---|---|---|---|---|
| 0 | Store | – | – | |
| 1 | Deflate | BCL | level 1–9 (9) | compatibility baseline |
| 2 | Brotli | BCL `BrotliEncoder` | quality 0–11 (11), window 10–24 (24) | strong on text, very fast decode |
| 3 | Zstd | ZstdSharp.Port | level 1–22 (19), windowLog 0–31 (0 = automatic), LDM on/off, LDM minimum match, strategy | fast decode, long range |
| 4 | LZMA | LZMA-SDK | dict 64 KiB–512 MiB (64 MiB), lc 0–8 (3), lp 0–4 (0), pb 0–4 (2), fb 5–273 (273), mf bt2/bt4 (bt4) | lc+lp tuned per data |
| 5 | BZip2 | SharpCompress | block size 9 | rarely wins; kept for exhaustive search |
| 6 | PPMd (var. I) | SharpCompress | order 2–16 (8), memory 1–256 MiB (64 MiB) | excellent on text |
| 7 | **Osmium CM** | original | table bits 16–26 (22), model set flags, counter limit, mixer rates, match min length, record stride, APM rate | frozen: its output is pinned by golden vectors; kept for reading and explicit pipelines |
| 8 | **Osmium CM2** | original | table bits 16–24 (22), model set flags (adds x86/x64 instruction contexts, 8192), and the parameters of Osmium CM | the context-mixing codec the profiles use; symmetric, about 1.1 times the time of Osmium CM; needs Osmium 0.2.0 to decode |

Full parameter list with ranges and searched values: [SETTINGS.md](SETTINGS.md).

**Spike results** (this container, 3 MB text / 8 MB .NET DLL): Osmium CM 121 502 B / 2 294 222 B vs `xz -9e`
134 624 B / 2 571 252 B — ≈ 10 % smaller than xz on both.

### 4.1 Osmium CM (original context-mixing codec)
- **Coder**: 32-bit carry-less binary arithmetic coder, 12-bit probabilities, 4-byte flush of `x1`.
- **Models**: order-0 and order-1 direct tables; hashed orders 2, 3, 4, (5), 6, (8); word unigram and word-pair
  (case-folded letters + UTF-8 bytes); sparse contexts (bytes −2/−3, −4/−8, −2/−4); match model (min length 6,
  verified candidates, length-bucketed adaptive predictor + strength input).
- **Storage**: 64-byte buckets = checksum/priority word + 15 nibble-tree nodes; 2-way associative, lower-priority
  victim, survivor aging. Node = 22-bit probability + 10-bit count with count-based learning rate `1/(n+1.5)`
  down to `1/limit`.
- **Mixing**: 4 first-layer neurons with weight sets selected by partial byte, (context hits × bit position),
  (match state × bit position), previous byte; a final mixer per bit position. Integer fixed-point throughout.
- **SSE**: three interpolating APMs (order-0, order-1, match-state); final probability is a fixed blend.
- **Determinism**: no floating point anywhere; tables generated from integer constants. Encoder and decoder
  share one predictor class, so they are symmetric by construction.

### 4.2 Osmium CM2 (`Osmium.Core/Codecs/Cm2`)
- **Contexts**: hashed contexts in 64-byte lines of four 16-byte slots, each a check byte and the 15 bit-history
  states of one nibble tree; a miss replaces the slot whose first node has seen the fewest bits. Each model maps its
  states to probabilities with an adaptive state map. Orders 0 and 1 also keep direct counters, and a match model
  predicts the bit after the longest recent repeat.
- **x86/x64 model** (model flag 8192): an approximate instruction decoder gives contexts from the opcode, ModRM,
  prefixes and the previous instruction.
- **Mixing**: first-layer neurons with weight sets selected by partial byte, contexts found, match state, the last two
  bytes and, with the x86 model, the decoder's field and byte index; a final neuron per bit position; three APMs
  (order 0, order 1, match) and a learned blend.
- **Determinism**: integer arithmetic only; vector and scalar mixer kernels give identical results. Golden vectors
  pin its output (`Cm2Tests`).

## 5. Reversible filters

| Id | Filter | Transform | Invertibility |
|---|---|---|---|
| 64 | x86 E8/E9 | At each E8/E9 whose operand's top byte is 00/FF: rel → (rel + pos + 5) mod 2²⁵, keep the 00/FF marker as bit 24; skip 5. Otherwise skip 4 (not 1). | The decoder sees the same byte at the cursor and the same marker byte at +4, because a transform only rewrites bytes inside the window it just evaluated and the scan never revisits them. |
| 65 | ARM64 BL | Every 4-aligned word with top six bits `100101`: imm26 → (imm26 + pos/4) mod 2²⁶ | Opcode bits unchanged, so the decoder selects exactly the same words. |
| 66 | Delta(s) | `y[i] = x[i] − x[i−s]` | Sequential prefix sum. |
| 67 | Transpose(s) | Byte planes: all byte-0s of each s-byte record, then byte-1s…; tail kept as-is | Pure permutation determined by (length, s). |
| 68 | PCM16(ch) | Per channel: fixed order-2 predictor, then optional sign-sign LMS (order ≤ 32) on the residual; output zig-zag residuals, optionally split into low/high byte planes | Prediction uses only already-reconstructed samples; arithmetic is exact mod 2¹⁶ and the LMS update uses the same wrapped residual on both sides. |
| 69 | Image(w,bpp) | Optional subtract-green, then MED/LOCO-I prediction per channel; residual mod 256; row padding passes through | Two invertible passes (pointwise, then causal prediction). |
| 70 | Text | Words (maximal `[A-Za-z]` runs) classified lower / Capitalized / UPPER / mixed; case flags + lowercase form; frequent words → 1-byte or 2-byte codes; reserved bytes (escape, flags, codes) are rare non-letters, and their literal occurrences are escaped | Reserved bytes are never letters and are always escaped as literals, so parsing is unambiguous; a word token is always followed by a non-letter, so the decoder's case-run boundary equals the encoder's word boundary. |
| 71 | x86v2 (`calls`) | Follows the instruction stream with an approximate 64-bit decoder and rewrites RIP-relative memory operands (relative to the end of their instruction) and, with `calls=1` (default), CALL/JMP rel32 at instruction starts, as positions in the block; operands whose top byte is 00/FF only, modulo 2²⁵ with the marker kept as in x86; an all-zero operand and conditional jumps are left alone. Needs Osmium 0.2.0 to decode. | Only displacement and immediate bytes are rewritten and every decoding decision reads only prefix, opcode, ModRM and SIB bytes, so the inverse walks the same instruction boundaries; each rewrite is a bijection on its 25-bit value for a given position. |

The Id column is the method id in the archive (FORMAT §2.2).

Filters that depend on alignment (ARM64, Delta, Transpose, PCM, Image) are fed aligned data: the group builder
pads members of such groups to the stride (padding is unreferenced and compresses to nothing), and PCM/Image files
get their own block with region parameters taken from the parsed header. A block whose pipeline output is not
smaller than the block itself is stored whole with Store; single stages never fall back on their own. A filter that
grows a block past the block limit makes the block try the codec alone, then Store.

Filters are chosen by analysis/trials, never blindly: a filter that does not shrink the trial output is dropped.

## 6. Dedup, solid grouping, verification and safety

- **Whole-file dedup**: files with identical size + XxHash128 are confirmed by SHA-256 and stored once.
- **Content-defined chunking** (Insane and Exhaustive, or Deduplication = Chunks in Settings): Gear rolling hash
  (FastCDC normalised chunking), min 16 KiB / avg 64 KiB / max 256 KiB; chunks identified by SHA-256; duplicate chunks
  become shared segments.
- **Solid blocks**: one per (class, group) split at `BlockCap`; ordering by extension, then name, then path. A single
  audio or image file gets a block of up to 64 MiB (or `BlockCap`, if larger) so that its filter sees the whole file;
  a larger one is treated as records. A similarity order is available behind a profile switch, off by default (§8.3).
- **Verification** (always on; advanced opt-out): every block is decoded through the full pipeline and its XXH128
  compared before it is written — remote results are additionally re-checked by the coordinator; after writing, the
  archive is re-opened and every frame is structurally verified (CRCs, payload hashes, index) before the atomic rename.
- **Safety**: `<name>.osa.partial-xxxx` output, fsync, rename; never touches sources; refuses to overwrite an existing
  archive unless asked; extraction writes `*.osmium-part-xxxx`, verifies the file hash, then renames; paths are
  validated with Windows rules on every OS (FORMAT §7); a source that changes while being read fails the job.
  Sources are read only while they are the file the scan saw: never through a link, never a pipe or a device, and of
  the scanned size, modification time and file id (creation time where there is no id). Where the file id matches,
  the open has reached that very file, so the folders on the way are not checked for links. Known limit: the scan
  records file ids on Linux only (Windows gives none without opening every file), so on Windows and macOS a file put
  in a source's place with the same size, modification time and creation time is read as the source; a link in its
  place is refused.
## 7. Analysis (`Osmium.Core/Analysis`)

### 7.1 Reading and sampling
- Positional reads (`RandomAccess.Read`) so analysis of many files runs in parallel (default 8, 2 on HDD).
- Deterministic sampling seeded by file size: identical content ⇒ identical samples ⇒ reproducible plans.
- Header (first 4 KiB) and tail (last 4 KiB) are used for signatures/trailers only, never for statistics.
- Body: whole file if ≤ 1 MiB; otherwise K stratified 64 KiB windows
  (Fast 1, Balanced 16, Max 32, Ultra 64, Insane 128).
- Windows are spread evenly over the body (stratified sampling). *Planned:* placing them inside parsed structure
  regions when known (PE code sections, WAV `data`, BMP pixels).

### 7.2 Signatures (kind detection)
Implemented: PE (machine → x86/x64/ARM64; IL-only .NET assemblies get **no** x86 filter), ELF, WAV (format, bits,
channels and the `data` region; the PCM predictor handles 16-bit), BMP (8/24/32 bpp, row stride), text (BOMs, strict
UTF-8 rate, printable ratio, UTF-16 LE/BE), already-compressed formats (ZIP/Office/JAR, 7-Zip, RAR, gzip, xz, zstd,
bzip2, LZ4, CAB, JPEG, PNG, GIF, WebP, MP3, MP4/MOV/HEIC, MKV/WebM, FLAC, Ogg, WOFF/WOFF2, Osmium archives), PDF
(detected; mostly-deflated PDFs are noted), SQLite and OLE compound files.

*Planned (not built yet):* Mach-O, 24-bit and float WAV predictors, the share of `FlateDecode` bytes in PDFs, ESE and
Jet/ACE databases, SQLite page size as a record hint, and text subtypes (XML/JSON/CSV/log/source).

### 7.3 Statistics
- H0 (order-0 entropy), H1 (empirical order-1 on the sample), printable / high-bit / zero ratios, zero-run coverage,
  strict UTF-8 validity, newline density.
- `ProbeZstd1Ratio`: a real zstd-1 pass on the sample — a cheap redundancy proxy.
- Stride detection: equality autocorrelation for s = 1..64, delta-entropy gain D(s) and transpose gain T(s) for
  s ∈ {1,2,3,4,6,8,12,16,24,32}; harmonic suppression (smallest s within 0.9× of the best); significant if gain ≥ 0.5 bit/byte.

### 7.4 Compatibility classes → seed candidates

| Class | Rule | Seed pipelines |
|---|---|---|
| Incompressible | compressed kind, or H0 ≥ 7.9 and zstd-1 ratio ≥ 0.985 | Store (Ultra+: one LZMA trial, keep only if ≥ 1% gain). Never CM. |
| x86/x64 code | PE/ELF x86 or x64 (not IL-only) | x86v2 filter for x64, x86 filter for 32-bit x86 + CM (all models, exe models), LZMA (lc0/lp2/pb2 and lc3/lp0/pb2), PPMd, zstd |
| ARM64 code | PE/ELF ARM64 | ARM64 filter + same |
| Text | printable > 0.95 | Text filter + CM(text), PPMd o6–o16, Brotli 11/w24, zstd 19 long |
| UTF-16 text | UTF-16 detection | Transpose(2) + PPMd/CM; raw PPMd |
| PCM audio | WAV 16-bit | PCM16(channels) + CM / LZMA(lc0 lp1 pb1) |
| Raster image | BMP 24/32 | BMP 2D + CM / LZMA |
| Structured, stride s | significant stride | Delta(s), Transpose(s) each + LZMA/CM; also unfiltered |
| Repetitive/sparse | zero-run coverage > 30 % | zstd 22 + long window, LZMA large dictionary |
| Generic binary | otherwise | LZMA (two lc/lp/pb variants), zstd 22, CM(default), PPMd |

CM in this table is CM2 (§4.2), which measured smaller than Osmium CM on every class; Osmium CM is used only when a
pipeline names it.

## 8. Planner and profiles (`Osmium.Core/Planning`)

### 8.1 Profiles

| Profile | Analysis | Trials | Parameter search | Solid cap | Intended use |
|---|---|---|---|---|---|
| Store | none | none | – | 64 MiB | packaging only |
| Fast | sniff + H0 | none (table: zstd 3 / Store) | – | 16 MiB | quick |
| Balanced (default) | 16 windows | none; table + filters (zstd 19 long / LZMA / PPMd) | – | 32 MiB | everyday |
| Max | 32 windows | 1 rung (1 MiB), ≤ 4 candidates, no CM | – | 256 MiB | strong, still fast to decode |
| Ultra | 64 windows | rungs 1 MiB → 4 MiB, η = 3, ≤ 10 candidates, CM allowed | hill-climb ≤ 24 evals/group | 512 MiB | archival |
| Insane | 128 windows | rungs 256 KiB → 16 MiB, ≤ 40 candidates, **top-2 raced on full blocks**, chunk dedup | hill-climb ≤ 48 evals/group | 1 GiB | "any hassle" |
| Exhaustive *(experimental)* | full | every candidate in the bounded grid on full data | grid ≤ 500 evals/group | class-wide | research / tiny inputs |

### 8.2 Objective
`J = predictedSize + λe·EstEncodeSec + λd·EstDecodeSec`, with hard constraints on encode and decode memory.
Times come from a **deterministic cost model** (per-codec reference throughput), not wall-clock measurements, so
plans are reproducible and identical whether trials ran locally or on workers. λd defaults to 0; the
"decode speed weight" setting (None / Light / Strong) penalises symmetric codecs such as CM.
Ties are broken by the ordinal spec string, so plans are deterministic. A profile switch (`PreferFasterDecoder`)
gives candidates within 0.1 % of the best after the last rung to the one that decodes fastest; it is off in every
profile, because no group of the benchmark folders has such a near tie.

### 8.3 Group formation
1. Apply rule pre-pass (Exclude / Store / analysis depth).
2. Dedup (whole-file always; CDC chunks when enabled).
3. Partition by `(forced spec ?? compatibility class, named solid group)`; `solid: own` ⇒ singleton block.
4. Order within a class: by extension, then file name, then path; a file's units (several with chunk dedup) stay
   together and in order. A profile switch (`SimilarityOrder`) instead chains the files of text, code, binary and
   structured groups of 3 to 20 000 files by a SimHash of sampled 4-grams, greedy nearest neighbour from the first
   file in name order. It is off in every profile: it made 4 296 C headers 3 % larger, because their names already
   group them better.
5. Split into blocks ≤ `BlockCap` = min(profile cap, memory-derived cap); a single audio or image file gets up to
   max(profile cap, 64 MiB), within the same memory-derived cap.
6. *Planned:* for Ultra and above, merge adjacent small groups when the merged sample compresses smaller.

### 8.4 Core loop
```
plan(files):
  pre-rules → analyze (parallel) → resolve rules (with provenance) → dedup → groups
  for g in groups by descending estimated cost:
     if g.forced: spec = forced ⊕ param overrides
     else:
        cands = seeds(g.class, g.stats, profile) ⊕ overrides, filtered by rules + memory, capped
        spec  = successiveHalving(g, cands)          # rungs of growing sample size, keep top 1/η
        if profile ≥ Ultra: spec = hillClimb(g, spec) # ±1 step per parameter dimension, toggle filters; a step
                                                      # tries its neighbours on an earlier rung's sample (at most
                                                      # half the last) and the best few on the last, when that
                                                      # cuts its work
        if profile = Insane: spec = race top-2 on the full group, keep the smaller
     emit(g, spec, explain)                            # the final compression starts immediately
```
Every candidate, rung result, pruning reason and search move is recorded in an **explain** log that is
stored in the archive's metadata and shown by `osmium explain` and the app.

## 9. Rules and per-file patches (`Osmium.Core/Rules`)

```csharp
record Rule(string Id, bool Enabled, int Priority, RuleMatch Match, RuleActions Actions, RuleOrigin? Origin);
record RuleMatch(string[]? Globs, string? Regex, string[]? Extensions, SizeRange? Size, FileKind[]? Kinds, string? Path);
record RuleActions(PipelineSpec? Pipeline, bool? Store, bool? Exclude, string[]? ForbidCodecs, string[]? ForbidFilters,
                   string? Solid /* auto | own | group:<name> */, bool? SkipDedup,
                   Dictionary<string,string>? Params /* "lzma.dict": "256MiB" */, string? Profile);
```
- Match fields are AND-ed, array items OR-ed. Globs and paths use `/` separators (a `\` in a path is read as `/`) and
  match the archive path or the path below the chosen folder, so `build/**` is the build folder of a chosen project;
  a leading `/` anchors at the chosen folder, a glob without `/` matches a name at any depth, `*` stays within a name
  and `**` crosses folders. Case-insensitive. Regex uses `RegexOptions.NonBacktracking` with a timeout.
- **Precedence per action property**: highest `(Layer, Priority, Order)` wins (specificity was dropped after the
  critic review — simpler to explain). Layers: built-in < global (`%APPDATA%\Osmium\rules.json`, plus the codec/filter
  switches from Settings) < job (per-file patches from the Compress page).
  `ForbidCodecs/ForbidFilters` are unioned; `Exclude` from any rule wins; `Store` ≡ pipeline Store.
- Every effective value carries provenance (rule id + layer) for explain.
- **Patch = rule with `Origin.type = "tuned"`** created by "Tune this file" (app right-click → Tune / Deep auto-tune,
  or `osmium tune`). Matching by exact path (default), content hash, or `*.ext` in the folder.

## 10. Jobs (`Osmium.Core/Jobs`)

- Job kinds: Compress, Extract, Test, Analyze, Tune/Lab.
- States: Queued → Scanning → Analyzing → Planning → Running → Verifying → Finalizing → Completed / Failed / Canceled
  (+ Paused).
- **Progress snapshots** (immutable records) polled by the UI at 2–4 Hz: bytes in/out, files, current file, phase,
  ETA computed in cost units (not bytes — CM and Store differ ~1000×).
- **Pause/cancel**: codecs call a checkpoint at least every 64 KiB–1 MiB of input; the checkpoint blocks while
  paused and throws when cancelled.
- **Memory budget**: a weighted async semaphore in bytes (default min(user cap, 70 % of available RAM − 1 GiB));
  every task leases its estimated encode/decode memory. Planner clamps model/dictionary sizes so no single task
  exceeds the budget.
- Codecs are single-threaded per task (determinism); parallelism is across blocks and trials.
- **Crash safety**: output goes to `<name>.osa.partial-xxxx`; it is renamed only after the index is written, flushed
  and the archive structurally re-verified. The engine never touches the sources. Since 0.2.0 the app can move them to
  the Recycle Bin after a verified compression when that setting is on (`Compression.RecycleOriginals`); nothing is
  ever deleted for good.

## 11. Distributed compression (`Osmium.Core/Distributed`)

### 11.1 Roles and work units
- **Worker** = `osmium worker` (or the app's "Lend this PC" toggle). **Coordinator** = the machine running the job.
- The local machine is just another execution node; the job always finishes even if every worker vanishes.
- Work units: `Trial` (compress a sample, return only the size) and `CompressBlock` (return packed bytes).
- **Workers never see file names** — only anonymous byte blobs and a pipeline spec.
- Policy: trials are shipped freely. Final blocks are shipped only for **asymmetric** codecs (LZMA, Brotli, zstd ≥ 19),
  because the coordinator must verify every remote block by decoding it — for symmetric codecs (CM, PPMd) that costs as
  much as compressing locally.

### 11.2 Secure channel
- TCP port **46510**, UDP discovery **46511**.
- Handshake (cluster protocol 2): `Hello(version, fingerprint, nonceC, ephemeral P-256 pub, clusterTag)` →
  `Challenge(version, fingerprint, nonceS, ephemeral pub, clusterTag)`, each read exactly (nothing may follow; the key
  must be an uncompressed P-256 key). `transcriptHash = SHA-256("osmium/cluster/v2/transcript" ‖ len ‖ Hello ‖ len ‖
  Challenge)`; `PRK = HKDF-Extract(salt = transcriptHash, K_master ‖ ECDH secret)` gives the session keys and two
  confirmation keys: `Auth = HMAC(K_c, "c-auth" ‖ transcriptHash)` → `AuthOk = HMAC(K_s, "s-auth" ‖ transcriptHash)`.
  The client proves knowledge first; comparisons use fixed-time equality. Names, slots and memory follow encrypted
  (`Caps`), clamped to 4096 slots and 16 TiB. A peer of another protocol version is refused with a message, never
  downgraded.
- `K_master` = 32 random bytes shown as a pairing code (`OSM1-…`, base32 with a checksum). Passphrase-derived keys
  were removed after the critic review (an eavesdropper could brute-force them offline from the handshake).
  `K_disc` and `clusterTag` are HKDF/HMAC derivations of it.
- Session keys: from the same PRK → separate keys and IVs per direction
  (forward secrecy). Frames: `u32 len | AES-256-GCM(type ‖ body) | tag`, nonce = IV ⊕ sequence number,
  AAD = length; strict sequence check rejects replay/reorder. Max frame 1 MiB + overhead.

### 11.3 Discovery and scheduling
- Discovery probes are HMAC-authenticated with `K_disc`, timestamped (±5 min) and nonce-checked; workers answer only
  members of their cluster. Manual `host:port` entries cover routed networks/VPNs.
- Scheduler: central priority queue (largest estimated cost first). Remote nodes get `slots + 1` outstanding units.
  Node silent for 10 s ⇒ dead; its units are re-queued; after 3 remote failures a unit becomes local-only.
- **Integrity**: every remote block is decoded locally and its decoded bytes compared with the raw block, byte for
  byte, before it is accepted; a random 5 % of remote trials are recomputed locally and must match exactly (100 % in
  paranoid mode). A mismatch quarantines the worker for the job.

## 12. Desktop application

### 12.1 Projects
- `Osmium.Desktop` (net10.0, no user interface): settings model + `[Setting]` descriptors, IPC protocol and invocation
  coalescer, the tray–window link (messages, limits, peer checks), shell registration plan, tray text/menu model,
  watch-folder settle engine. Unit-tested on Linux.
- `Osmium.Tray` (net10.0, no UI framework) → `Osmium.App.exe`, the tray process: icon, menu, balloons, jobs, Explorer
  verbs, watch folders, the cluster worker. `Osmium.Ui` (net10.0, Avalonia on Win32 with Skia) → `Osmium.Window.exe`,
  the window process: the pages and dialogs. Both are published as native code; the tray keeps the executable name,
  mutexes, pipe and arguments of the 0.1 app, so the installer, the Explorer verbs and Start with Windows are
  unchanged. The CLI is `osmium.exe`; distinct names avoid a case-insensitive collision.

### 12.2 Tray
- The tray process runs its own Win32 message loop and starts the window process on demand (Open, a page, a dialog);
  the window stays for three minutes after its last window closes, so a reopen is instant. `--tray` starts hidden.
- Menu: header (status) · Open Osmium · Compress files… · Compress folder… · Extract archive… · Profile ▸ ·
  Recent jobs ▸ · Pause/Resume all · ☑ Watch folders · ☑ Lend this PC (worker) · Settings… · About · Exit; it follows
  the app theme.
- Left click opens the window. The progress ring icon is drawn per DPI, theme and state and cached; colours follow the
  *taskbar* theme (`SystemUsesLightTheme`). Icons are destroyed when replaced (no handle leaks), and the icon is added
  again when Explorer restarts.
- Tooltip clamped to 127 chars. Balloon notifications on completion with savings ("photos.osa — 1.20 GB → 708 MB,
  41 % smaller"), aggregated within 5 s; All / Failures only / None. A balloon click opens the job, Jobs, Cluster or
  Settings.
- Close button hides to tray (configurable); Windows shutdown / installer close requests are always honoured.
  Exit ends the window process first; the icon is removed on every exit path (no ghost icons).

### 12.3 Single instance, shell invocations and the link
- Mutex `Local\Osmium.App.{UserSid}`; named pipe `Osmium.App.{UserSid}.{SessionId}` with `CurrentUserOnly`. Both
  processes hold the installer's sentinel `Osmium.App.Running`; `--quit` also ends a window left after a tray crash.
- Secondary instances forward their command line before any window or icon is created, and exit.
- Explorer starts one process per selected file; the **coalescer** batches invocations with the same verb within a
  350 ms sliding window (hard cap 4 s / 10 000 paths) into one job.
- Messages: length-prefixed UTF-8 JSON (`invoke`, `show`, `quit`, `ping`).
- The window talks to the tray over a second pipe (the same name plus `.link`): versioned, length-checked JSON
  messages, one window at a time; each end first checks that the peer is the program folder's other executable,
  in the same session with the same integrity level and elevation. The tray owns jobs, settings and
  the worker; the window shows them and asks. A window that stops answering is treated as gone, and every question it
  leaves open gets the answer that writes nothing.

### 12.4 Main window
Nav rail + pages: **Compress** (file list with detected type / plan / patch indicator; right-click Tune, Deep auto-tune,
Store, Exclude, Save as rule), **Jobs**, **Archives** (browse/extract/test/info), **Lab** (benchmark matrix),
**Rules & patches**, **Cluster**, **Settings**, **Log**. TuneDialog edits a pipeline (filters + codec + params) and
runs quick tests or a budgeted deep auto-tune.

### 12.5 Settings
- Stored as JSON in `%APPDATA%\Osmium\settings.json` (schemaVersion, unknown properties preserved, atomic writes,
  corrupt file backed up and replaced with defaults).
- `[Setting(Category, Label, Description, Min, Max, Unit, Experimental, RequiresRestart, Advanced, Dangerous,
  VisibleWhen, Editor)]` attributes drive a generic renderer: bool → checkbox, enum → dropdown, numeric → spinner/slider,
  byte size → spinner + unit, path → textbox + browse. The same renderer shows codec parameters in TuneDialog.
- Categories: General, Compression, Codecs, Filters, Analysis, Dedup & Solid, Performance, Security, Integration,
  Watch folders, Cluster, **Experimental** (master switch with explicit acknowledgement; archives made with experimental
  features are flagged).

### 12.6 Theming and DPI
- Dark/light tokens (`Theme/Tokens.cs`, `Theme/*.axaml`) follow the Windows app theme live; the bundled faces are
  static subsets of Anybody, Instrument Sans and Martian Mono (SIL OFL).
- PerMonitorV2: Avalonia lays out in logical units and renders per monitor scale; the tray draws its icons for the
  taskbar's DPI.
- Defensive runtime guards: UI thread dispatcher, global exception handlers in both processes, owned dialogs.

## 13. Windows integration, installer, CI

- `Osmium.App.exe --register --scope user|machine --features contextmenu,assoc,startup` writes a data-driven
  registration plan: `.osa` → `Osmium.Archive` (Open / Extract here / Extract to folder / Test),
  `*\shell\Osmium` and `Directory\shell\Osmium` cascading menus (Add to archive… / Compress to .osa (profile)),
  `Directory\Background` "Compress this folder", `MultiSelectModel=Player` on every verb, Run key for `--tray`.
  `--unregister --all` reverses exactly what was written. (Windows 11 shows these under "Show more options";
  a top-level `IExplorerCommand` needs a signed sparse package — backlog.)
- **Inno Setup**: per-user by default with an all-users option, tasks for desktop icon / startup / context menu /
  association / Send To / PATH, graceful `--quit` before upgrade, `--unregister` on uninstall with a registry fallback,
  optional removal of user data.
- **CI** (`ubuntu-latest`, `windows-latest` and native `windows-11-arm`): restore, build, the Core, Desktop, Cli, Tray
  and Ui test suites on all three, publish the tray and the window as native code and the CLI self-contained into one
  checked folder (`build/publish.ps1`), `--selftest-ui` screenshots, Inno Setup compile and installer tests (upgrades
  over a running 0.1.1 included), portable ZIP, release on `v*` tags. Further workflows run a smoke run of the tray
  and the window, the accessibility probe and the native-versus-JIT parity check, the compatibility check with
  Osmium 0.1.1 and the seeded fuzz runs.

## 14. Security model

| Threat | Mitigation |
|---|---|
| Malicious archive: path traversal / device names / ADS | Strict path validation (FORMAT §7); extraction root containment check after full-path resolution |
| Malicious archive: decompression bomb / memory exhaustion | Every stage must produce exactly its declared size, and sizes no writer produces are refused before decoding; memory for the largest stage (CM table bits, LZMA dictionary, zstd window, PPMd memory) is reserved **before** decoding against a configurable limit, and a block that needs more than the limit decodes alone (FORMAT §3); expansion and free space are checked before writing; index size, counts and path text capped |
| Corrupted archive | Hash checks at header, footer, index, block and file level; corrupted blocks reported, other files still extract |
| Password attacks on encrypted archives | AES-256-GCM, Argon2id (1 GiB, 2 passes, 4 lanes by default; PBKDF2-HMAC-SHA512 for Compatible), unique salt per archive, file names inside encrypted index, optional size hiding |
| Known-plaintext confirmation | No plaintext hashes or sizes in inline headers of encrypted archives |
| LAN attacker vs cluster | Mutual HMAC authentication bound to the ECDH transcript, AES-GCM frames with sequence numbers, discovery HMAC + timestamp + nonce, handshake rate limiting, firewall rule on the Private profile only |
| Malicious or buggy worker | Every remote block decoded and hash-checked locally; trial spot checks; quarantine; workers never receive file names |
| Local privilege issues | Tray app never elevated; per-user named pipe with `CurrentUserOnly`; registry writes scoped to HKCU unless installed for all users |

## 15. Testing strategy
xUnit suites in `tests/`: `Osmium.Core.Tests` (1,068 test methods; 2,498 test cases on Linux, of which 113 run on
Windows only and are skipped elsewhere with a reason), `Osmium.Desktop.Tests` (541 methods), `Osmium.Cli.Tests`
(105), `Osmium.Ui.Tests` (179) and `Osmium.Tray.Tests` (107).
- **Codecs and filters**: every method in the registry round-trips the same samples: empty, 1 byte, 5 bytes,
  odd-length random data, zeros, text, UTF-8, 32-bit records and x86-like and adversarial x86 bytes
  (`MethodRoundTripTests`). Golden vectors pin the output of every Osmium CM model set, of every filter (each needs
  at least two; a test fails otherwise) and of CM2 (`GoldenVectorTests`, `Cm2Tests`), on Linux, Windows x64 and
  Windows ARM64.
- **Damaged and crafted input**: targeted tests for hostile blocks, descriptors, indexes, encrypted archives and
  salvage (`HostileBlockTests`, `DescriptorStrictnessTests`, `IndexValidationTests`, `Salvage*Tests`, …), and seeded
  fuzz runs of every reader and of block descriptors (`Fuzz/`), which a nightly workflow runs with more cases.
- **Cluster**: real workers on loopback, and a fake worker that answers wrongly, slowly or not at all
  (`FakeWorker`, `ClusterResultTests`, `ClusterTimeoutTests`).
- **App**: the tray's logic and the window's pages run headless on Linux (`Osmium.Tray.Tests`, `Osmium.Ui.Tests`);
  on Windows CI, `--selftest-ui` runs both processes, does real work on a generated sample folder and renders every
  page, dialog and tray state.

## 16. Scope

**v1 (this repository)** — everything in §3–§13 except the items below.

**Backlog (tracked in IMPROVISATION.md)**
- Bit-exact deflate recompression (PNG/ZIP/PDF/DOCX) via preflate-style reconstruction; lossless JPEG recompression.
- GA parameter search; persistent analysis/plan caches; crash-resume journal.
- Intra-file segmentation (different pipelines for regions of one file).
- Out-of-process job host for the tray app; NativeAOT shell forwarder.
- Windows 11 top-level context menu (IExplorerCommand + signed sparse package); real toasts with actions.
- Cross-worker verification of symmetric-codec blocks; IPv6 discovery.
- Recovery records (Reed–Solomon parity) and multi-volume archives.
