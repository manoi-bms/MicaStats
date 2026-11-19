# Time Machine-Style Backup Solution for MicaStats ("MicaVault")

Research date: 2026-11-18. Status: Research & architectural proposal (not yet implemented).

## 1. Product Vision & Goals

Bring the effortless, trustworthy experience of **macOS Time Machine** to Windows inside **MicaStats**—upgraded with modern **Content-Defined Chunking (FastCDC)** deduplication, **client-side AES-256-GCM encryption**, **DiffPlex inline version comparison**, and **MicaStats telemetry-aware throttling** so backups never slow down games, meetings, or interactive work.

### Core User Promise
1. **Zero-setup protection:** Pick an external USB drive, secondary SSD/HDD, or SMB network share (`\\NAS\Backups`), set a **Recovery Passphrase**, and turn the switch on.
2. **Automatic hourly history:** Captures lightweight incremental snapshots every hour, retaining **hourly backups for 24 hours, daily for 30 days, and weekly thereafter**.
3. **Instant time-travel & diff:** Scrub through a visual timeline, filter to **"Only versions where this file changed"**, preview text/code/Markdown differences side-by-side before restoring, and restore either **in place** or **as a copy beside the current file**—or recover the entire workspace onto a **brand-new PC**.
4. **Honest, calm status (`DESIGN.md`):** Never claim a file is backed up until its chunks, packfile, and signed snapshot manifest are fsynced on the destination. Surface skipped/locked files and drive-unplugged reminders in plain Thai/English words.

---

## 2. Why Existing Windows Tools Leave a Gap

| Approach | Strength | Weakness on Windows 11 |
| :--- | :--- | :--- |
| **Windows File History** | Built into Windows | Deprecated UI features in Windows 11; copies whole files on every 1-byte edit; unencrypted on USB drives; fragile catalog corruption. |
| **macOS Time Machine (Hardlink / APFS)** | Iconic timeline UX, hourly/daily/weekly retention | Hardlink trees (`Backup.backupdb`) fail on exFAT USB drives and many NAS shares, create millions of NTFS metadata entries, and do not deduplicate sub-file edits inside large files. |
| **CLI Engines (Restic / Kopia / Borg)** | FastCDC deduplication, immutable packfiles, strong AEAD crypto, fast pruning | Command-line or generic web UI; no Windows telemetry awareness (runs during fullscreen games/meetings); no native MicaPad / `DiffPlex` / `Ask MicaStats` integration. |

**Recommendation:** Combine **Time Machine's UX and retention schedule** with a **Kopia/Restic-class content-addressable packfile engine** written natively in **.NET 8** using primitives already in `Kil0bitSystemMonitor.csproj` (`System.Security.Cryptography.AesGcm`, `HMACSHA256`, `BrotliStream`, `DiffPlex`, `AvalonEdit`, `ModernWpfUI`).

---

## 3. Repository & Cryptography Architecture

### 3.1 Dual-Slot Key Wrapping (Surviving Total PC Loss)
A critical trap on Windows: **DPAPI (`ProtectedData`) keys are tied to the current Windows user profile/machine**—if an SSD dies or a laptop is stolen, a backup encrypted *only* with DPAPI is permanently unrecoverable on a replacement PC.

Use a **two-slot envelope** in `repo.json` (modeled on LUKS / Restic / Age):
- Generate a random 256-bit **Master Repository Key** ($K_{\text{master}}$) and 256-bit **Chunk MAC Key** ($K_{\text{mac}}$) via `RandomNumberGenerator`.
- **Slot 1 — Portable Recovery Passphrase (Required):** Derive a wrapping key from the owner's passphrase via `Rfc2898DeriveBytes` (`PBKDF2-SHA256`, $\ge 600{,}000$ iterations, 32-byte salt) and wrap $(K_{\text{master}}, K_{\text{mac}})$ with `AesGcm`. Offer a printable **Recovery Key Sheet** at setup.
- **Slot 2 — Local Silent Schedule Slot (DPAPI):** Wrap $(K_{\text{master}}, K_{\text{mac}})$ with `ProtectedData.Protect(..., DataProtectionScope.CurrentUser)` stored locally under `%LOCALAPPDATA%\MicaStats\BackupKeys\`. Hourly background backups unlock silently on *this* PC without prompting, while any new PC can unlock the exact same USB/NAS repository using the passphrase or recovery key.

### 3.2 Content-Defined Chunking (FastCDC) & Deduplication
- **Small files ($< 256\text{ KB}$):** Stored as a single chunk to avoid metadata amplification.
- **Large files ($\ge 256\text{ KB}$):** Streamed through a zero-allocation `Span<byte>` **FastCDC** Gear-hash rolling window (`Min = 256 KB`, `Avg = 1 MB`, `Max = 4 MB`). Editing a few kilobytes inside a 1 GB database, PSD, or archive re-uploads only the ~1 MB changed chunk; the remaining 999 MB is deduplicated automatically across snapshots and renamed/moved paths.
- **Chunk ID:** `HMAC-SHA256(K_mac, plaintextChunk)` (hardware SHA-NI accelerated on modern x64 CPUs at $>1.5\text{ GB/s}$). Keyed HMAC prevents watermark/confirmation-of-a-file attacks against encrypted repositories.
- **Selective Compression:** Compress chunks with `.NET 8` `BrotliStream` (`CompressionLevel.Fastest`) *unless* the file extension or first-4KB byte entropy indicates pre-compressed/encrypted data (`.jpg`, `.png`, `.mp4`, `.zip`, `.7z`, `.onnx`, MicaPad `.mpe` files).
- **Authenticated Encryption:** Encrypt each compressed chunk and manifest with `AesGcm` (12-byte random nonce + 16-byte tag + 5-byte versioned magic header as AAD, matching `Services/Pad/StoreCipher.cs`).

### 3.3 Immutable Append-Only Packfiles (USB, exFAT & SMB Safe)
Writing millions of individual chunk files kills USB flash drives, exFAT tables, and SMB NAS latency. Instead, bundle encrypted chunks into **16–32 MB immutable packfiles**:

```text
MicaStatsBackup.vault/
├── repo.json                     # Version, KDF salt, wrapped key slots, repo ID
├── locks/                        # Advisory lease with hostname + timestamp
├── index/
│   └── <indexId>.idx             # Encrypted map: ChunkHash -> (PackId, Offset, Length)
├── packs/
│   ├── 00/<packId>.pack          # 16–32 MB immutable encrypted chunk bundles
│   └── ...
└── snapshots/
    └── <yyyyMMdd-HHmmss-id>.snap # Encrypted point-in-time metadata & root tree hash
```

- **Crash & unplug safety:** Every write follows strict ordering:
  1. Write `<packId>.pack.tmp` $\rightarrow$ `Flush(flushToDisk: true)` $\rightarrow$ atomic `File.Move` to `<packId>.pack`.
  2. Write `<indexId>.idx` atomically.
  3. Write `<snapshotId>.snap` **last**.
  If a USB cable is yanked mid-backup, no committed snapshot ever points to missing chunks; the next run resumes cleanly using chunks already indexed!

---

## 4. Windows File Discovery & Privilege Strategy

MicaStats deliberately runs **unelevated by default** (`App.xaml.cs`), whereas both **Windows VSS (`IVssBackupComponents`)** and **raw NTFS USN Journal (`FSCTL_READ_USN_JOURNAL`)** require Administrator / Backup Operator privileges on Windows.

### Two-Tier Capture Model
1. **Standard Mode (Default — Zero UAC, Standard User):**
   - **Pre-snapshot app flush:** Calls `PadWorkspace.FlushAll()` and `ConfigService.SaveConfig()` in-process so MicaPad notes, task dates, encrypted credentials, and settings are 100% consistent before capture begins.
   - **Fast incremental scan (`< 500 ms` for 200k files):** Uses `.NET 8` `FileSystemEnumerable<T>` (`FindFirstFileEx` with `FindExInfoBasic`—zero `FileInfo` allocations) combined with a local **Stat Cache** `(RelativePath, Length, LastWriteTimeUtc)` and optional `FileSystemWatcher` dirty-directory hints. Unchanged files are never re-read or re-hashed, reusing their prior chunk lists directly!
   - **Open-file tolerance:** Opens files with `FileShare.ReadWrite | FileShare.Delete` and `FileOptions.SequentialScan`. Exclusively locked files are retried briefly after the main pass and, if still locked, recorded transparently in the snapshot summary (`"Backed up 48,210 files · 2 files skipped while locked by another app"`).
2. **Complete Mode (Opt-in — VSS Point-in-Time Shadow Copy):**
   - Follows MicaStats' existing `MicaStats.exe --kill` privilege-separation precedent (`App.xaml.cs:141`): an opt-in helper `MicaStats.exe --vss-snapshot` (or a single-purpose Windows Scheduled Task authorized once by the owner) creates a transient read-only **VSS Shadow Copy** (`\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopyN`), streams locked files (e.g., Outlook `.pst`, active browser/SQLite stores) from the frozen volume without lock contention, and deletes the shadow copy in a `finally` block.

### Smart Default Scope & Exclusions
- **Included by default:**
  - **MicaStats Workspace** (`%APPDATA%\MicaStats`: MicaPad notes, history, vault, meeting transcripts, slowdown reports, config).
  - User-chosen folders (one-click presets for `Documents`, `Desktop`, `Pictures`, plus custom project directories).
- **Excluded by default (editable in Settings + `.micabackupignore` support):**
  - OS/transient caches (`Temp`, `INetCache`, `CrashDumps`, `$Recycle.Bin`, `System Volume Information`).
  - Reproducible developer build outputs (`node_modules/`, `.git/objects/pack/`, `bin/`, `obj/`, `.vs/`, `__pycache__/`, `.gradle/`, `artifacts/`).
  - Self-referential backup vaults (`MicaStatsBackup.vault/`).

---

## 5. Hardware-Aware Scheduling, Retention & Maintenance

### 5.1 Telemetry-Aware "Zero-Impact" Background Execution
Unlike standalone backup daemons, MicaStats *already* measures real-time system load, battery state, fullscreen apps, meetings, and desk presence:
- **CPU & I/O Priority:** Worker runs at `ThreadPriority.BelowNormal` and sets Win32 thread background I/O mode so foreground disk reads always preempt backup writes.
- **Smart Pause & Boost:**
  - **Pauses automatically** during fullscreen games/videos (`OverlayWindow` fullscreen state), active **Meeting Assistant** sessions, or when unplugged below **25% battery**.
  - **Runs quietly** at capped throughput (`e.g. 25 MB/s`) while the owner is working, and **lifts the cap** when StackChan **Presence detection** marks the desk `Away` or Windows user input is idle!
  - **Plug-and-go USB detection:** Listens for volume arrival (`WM_DEVICECHANGE` / volume GUID match). When the paired backup USB SSD is plugged in after 3 days in a bag, MicaStats starts catching up automatically within 15 seconds.

### 5.2 Time Machine Thinning & Safe Garbage Collection
- **Default GFS Retention Policy:**
  - Keep **all manual ("pinned") snapshots** until unpinned.
  - Keep **hourly** snapshots for the last **24 hours**.
  - Keep **daily** snapshots for the last **30 days**.
  - Keep **weekly** snapshots for **older history** (with optional free-space floor on the destination drive; **never** delete the newest completed snapshot).
- **Two-Phase Compaction & Anti-Bit-Rot Scrub:**
  - Pruning removes expired `.snap` files, marks reachable chunks across surviving snapshots, and repacks only packfiles containing **$> 30\%$ unreferenced bytes** (`write new pack -> update index -> delete old pack`).
  - Once a week while idle, verifies AES-GCM tags on a rolling **2–5% slice of packfiles**, raising a `MicaStats Alert` if storage media corruption is detected early.

---

## 6. UX/UI Design ("Time Machine" inside MicaStats)

```mermaid
flowchart LR
    subgraph Settings["Settings → Time Machine"]
        Dest["Destination Card (USB / Drive / NAS)"]
        Scope["Protected Folders & Smart Exclusions"]
        Key["Encryption & Recovery Key Sheet"]
    end
    subgraph Engine["Background Snapshot Engine"]
        Flush["Flush MicaPad & Config"] --> Scan["Fast Stat-Cache Delta Scan"]
        Scan --> CDC["FastCDC + Brotli + AES-256-GCM"]
        CDC --> Pack["Immutable 32 MB Packfiles + Manifest"]
    end
    subgraph Browser["Time Machine Browser Window"]
        Tree["Folder & Search Filter"]
        Diff["File List + Inline DiffPlex Preview"]
        Rail["Vertical Timeline Scrubber (Hourly/Daily/Weekly)"]
    end
    Settings --> Engine --> Browser
```

### 6.1 `Settings → Time Machine` Page
Following `DESIGN.md` (ModernWpf cards, Fluent icons, Thai/English catalogs, state before detail):
1. **Status & Destination Card:** On/Off switch, target drive badge (free space bar, volume label, `Connected` / `Waiting for drive`), `Last backup: Today 09:00 (+142 MB)` + **Back up now** and **Browse Time Machine…** action buttons.
2. **Protected Folders Card:** Checkable presets (*MicaStats & MicaPad data*, *Documents*, *Desktop*, *Pictures*) + **Add folder…** + **Exclusions…** summary showing estimated source size.
3. **Schedule, Retention & Security Card:** Hourly toggle, battery/fullscreen pause rules, **Verify backup integrity**, and **Save Recovery Key…** status.

### 6.2 Informative Backup Progress Tracking (Multi-Surface & Honest)
Generic backup tools frustrate users with progress bars that jump from `10%` to `99%`, sit at `"Finishing…"` for minutes, or drop to `0 MB/s` with no explanation. Following `DESIGN.md` (*"State precedes detail… Display real state and counts only; never animate invented activity"*), MicaStats should expose a **5-stage observable pipeline** backed by atomic worker counters coalesced at $\le 5\text{ Hz}$ (`200 ms`, matching `Ai/RedrawPace.cs` so 100,000-file scans never flood the WPF dispatcher):

#### A. Five Explicit Stages (Never a Fake Single Percentage)
| Stage | Thai / English Label | Progress Mode & Real Metrics Shown |
| :--- | :--- | :--- |
| **1. Preparing** | `กำลังเตรียมข้อมูล` / `Preparing` | Flushing MicaPad & config, checking free space, optional VSS snapshot creation |
| **2. Scanning** | `สแกนไฟล์ที่เปลี่ยน` / `Scanning changes` | `Scanned 84,200 files · 312 changed (1.84 GB)` (bounded against prior snapshot file count) |
| **3. Backing up** | `กำลังสำรองข้อมูล` / `Backing up` | Deterministic `1.12 / 1.84 GB (61%) · 198 / 312 files · ~45s remaining` (EWMA-smoothed ETA after 3s warm-up) |
| **4. Committing** | `บันทึกและตรวจสอบ` / `Committing snapshot` | `Flushing pack 3 of 3 to disk & writing manifest…` (explicitly explains final `fsync` time) |
| **5. Thinning** | `จัดระเบียบสแนปช็อตเก่า` / `Thinning history` | `Applying retention (24h / 30d / weekly) · Freed 640 MB` |

#### B. Rich Live Inspector in `Settings → Time Machine`
- **Stage Stepper:** Visual 5-step pill strip showing the active phase and elapsed durations of completed phases.
- **Dual Throughput & Deduplication Readout:**
  - **Source Scan Rate** (e.g. `148 MB/s` processed through FastCDC) alongside **Vault Write Rate** (e.g. `19.2 MB/s` actually written to USB/NAS), plotted on a 60-second two-series `HistoryBarGraph`.
  - **Live Space-Saved Badge:** `"Saved 87% this run (1.12 GB processed → 146 MB written · 1,420 chunks reused, 194 new)"`.
  - **Current File Breadcrumb:** Relative path + size of the file currently chunking (coalesced at 5 Hz so tiny files never flicker), with **Pause / Resume** and **Cancel cleanly** (discards uncommitted `.tmp` pack, keeping earlier completed packs indexed for fast resume).
- **Explicit Throttle & Pause Explanations:** Whenever throughput is capped or paused, display the exact reason in plain words:
  - *"Paused automatically — Fullscreen application active"*
  - *"Paused automatically — Meeting Assistant is listening"*
  - *"Paused — On battery (19%). Plug in or click Resume once"*
  - *"Throttled to 25 MB/s while you are at the desk · speeds up when idle"*
  - *"Waiting for USB drive 'Samsung T7' — resumes automatically when plugged in"*
- **Run History & Skipped-File Audit Drawer:** Retains the last 30 run summaries (`Succeeded`, `Completed with N locked files skipped`, `Interrupted`, `Failed`) with expandable per-file lock diagnostics (e.g., *"Skipped `Outlook.pst` — locked by another app; enable Complete Mode (VSS) or close the app"*).

#### C. Unobtrusive HUD & Privacy-Safe Companion Progress
- **`StatsPanelWindow` Live Card:** Appears while a backup is running (or when attention is needed), showing phase, `61% · ~45s`, `Written 146 MB (−87%)`, and one-click **Pause** / **Details…**.
- **Companion Displays (`MicaStats Display` Android, Turzx, StackChan):** Receive **aggregate numeric telemetry only** (`phase`, `percent`, `writeMbPerSec`, `etaSeconds`, `lastBackupAgeMinutes`)—**never** file names, folder paths, or user text (`CONTEXT.md`).

### 6.3 Time Machine Browser Window (`BackupTimelineWindow`)
A dedicated dark/theme-aware window designed for calm, confident recovery:
- **Top Bar:** Search box (filters across current folder *or* across all dates, e.g., *"find deleted `budget.xlsx`"*), toggle pill **"Only dates where selection changed"** (eliminating blind stepping through identical hourly snapshots!), and snapshot timestamp header.
- **Left Pane:** Folder tree at the selected point in time.
- **Center Pane:** Virtualized file list with status badges (`Modified`, `Added`, `Deleted later`) + **collapsible live preview / `DiffPlex` side-by-side diff** comparing the historical version against the current file on disk (reusing MicaStats' existing `DiffPlex` + `AvalonEdit` components!).
- **Right Rail (Signature Timeline Scrubber):** Tactile vertical tick-bar grouped into *Today*, *Yesterday*, *Earlier this month*, and *Months/Years*, scrubbable by mouse drag, wheel, or `Alt+Up`/`Alt+Down`.
- **Footer Actions:** Explicit, non-destructive recovery choices:
  - **Restore Copy** *(default safe action — writes `report (2026-11-17 14-00).docx` beside the current file)*
  - **Replace Current…** *(confirms overwrite; optionally takes a quick safety snapshot first)*
  - **Restore to Folder…**

### 6.4 Ecosystem Touchpoints Across MicaStats
- **Stats Panel & Overlay Menu:** Optional compact `BACKUP` status row in `StatsPanelWindow` and `Browse Time Machine…` / `Back up now` in the overlay right-click menu; overdue warning (`> 3 days` without backup) integrates with `AlertMonitor`.
- **MicaPad Integration:** In MicaPad's `History` pane, offer an action to inspect older vault snapshots beyond the 90-day local note-history prune window.
- **`Ask MicaStats` & MCP Read-Only Tools:** Add read-only metadata tools (`list_backup_snapshots`, `find_backed_up_file`) so the user can ask in Thai or English: *"ฉันลบไฟล์ contract.pdf ไปเมื่อไหร่?"* ("When did I delete `contract.pdf`?")—answering from local snapshot manifests without exposing file contents.

---

## 7. Phased Implementation Roadmap

1. **Phase 1 — Core Vault Engine & CLI/Test Harness (`Services/Backup/`):**
   - `FastCdcChunker`, `VaultCipher` (AES-256-GCM + dual-slot PBKDF2/DPAPI key envelope), `PackfileWriter`/`PackfileReader`, `SnapshotManifest`, `StatCacheScanner`, and GFS `RetentionPolicy` + crash-injection unit tests (corrupted tail `.tmp`, missing pack detection, bit-flip tag rejection, full restore round-trip).
2. **Phase 2 — Background Scheduler & `Settings → Time Machine` UI:**
   - `BackupService` with `PadWorkspace`/`ConfigService` pre-flush, telemetry/battery/fullscreen/meeting awareness, USB drive auto-detection, Thai/English localization catalogs, and `Settings → Time Machine` panel.
3. **Phase 3 — Time Machine Browser Window (`BackupTimelineWindow`):**
   - Vertical timeline scrubber, virtualized tree/file browser, `"Changed versions only"` filter, inline `DiffPlex` text/code/Markdown diff preview, and safe `Restore Copy` / `Replace` workflows.
4. **Phase 4 — Ecosystem Polish & Optional VSS Helper:**
   - `StatsPanelWindow` status row, overdue alerts, `Ask MicaStats` / MCP read-only file-history lookup, background packfile integrity scrubbing, and optional `MicaStats.exe --vss-snapshot` helper for locked files.

## References
- Xia et al., *FastCDC: A Fast and Efficient Content-Defined Chunking Approach for Data Deduplication*, USENIX ATC 2016.
- Restic Cryptographic & Repository Design Specification (`restic.readthedocs.io/en/stable/100_references.html`).
- Kopia Content-Addressable Storage, Pack Blobs & GFS Snapshot Retention Architecture (`kopia.io/docs/advanced/architecture/`).
- Microsoft Win32 Documentation: *Volume Shadow Copy Service (VSS) Security Considerations* & *Change Journals (`FSCTL_READ_USN_JOURNAL`)*.
