# MicaStats Display for Android Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A sideloaded Android app shows a full-screen live MicaStats dashboard, fed by a new opt-in MicaStats service that pairs devices and streams status over TLS on the local network or USB (ADB).

**Architecture:** On Windows, `Services/RemoteDisplay/` adds a TLS TCP server (port 47615) that pairs devices with a 6-digit code and streams one JSON snapshot per second built from `MetricsHistory`, alert rules and `ProcessSampler`; discovery is mDNS via Windows' `DnsServiceRegister` plus a UDP probe responder (47616); an ADB bridge runs `adb reverse` for USB phones. On Android, a Kotlin/Compose app under `android/` discovers PCs (NsdManager, UDP probe, `127.0.0.1` for ADB, manual address), pairs once, pins the PC's certificate, and renders the six-tile dashboard.

**Tech Stack:** .NET 8 WPF (existing), `System.Net.Security.SslStream`, `dnsapi.dll` P/Invoke, xUnit; Kotlin, Jetpack Compose, kotlinx.serialization, Android `NsdManager`, JUnit 4; Android SDK at `%LOCALAPPDATA%\Android\Sdk` (platform 37.2, build-tools 37.0.0), JDK 21.

**Spec:** `docs/superpowers/specs/2026-10-18-android-display-design.md`

## Global Constraints

- Feature off by default: no listening socket, UDP responder, mDNS registration or adb process while `RemoteDisplayEnabled` is false.
- Read-only link: no message from a phone changes anything on the PC except pairing state.
- Ports: TCP 47615 (configurable 1024–65535), UDP probe 47616 (fixed = TCP port + 1).
- mDNS service `_micastats._tcp`, TXT `id`, `name`, `v=1`; Windows 10 1809+ API only, no own port 5353 socket.
- Pairing: code 6 digits, valid 2 minutes, 5 wrong attempts end it; ignored/declined device muted 10 minutes; token 32 random bytes, PC stores only SHA-256 hex; at most 4 simultaneous phones.
- Data: snapshot every second, 60-second backfill on connect, top 5 processes every 2 s only to devices that asked; slow clients get the newest snapshot only (never a queue); data older than 3 s shows "Reconnecting…" on the phone.
- Android: minSdk 28, compileSdk 37, package `com.kil0bit.micastats.display`; dark theme (#0F1115 / #1A1D24 / accent #3FD2E4 / amber #E8A53C); Thai and English strings, Thai when the phone language is Thai; keep screen on, hide system bars on the dashboard.
- Windows rules: tests via `test.ps1` at below-normal priority; Release builds under `artifacts/`; Thai catalog entry for every new Windows string; no private hosts or addresses in committed files; files keep their existing line endings (new files LF).
- Missing readings (`-1`, no battery, no GPU) display "—" and never `-1`.

## Review Focus

1. A phone that stops reading (backgrounded app, Wi-Fi drop) must never block MicaStats' telemetry thread or grow memory — newest-snapshot-only sending, write timeout 5 s then drop. Test in Task 3.
2. Turning the feature off, changing the port, or quitting MicaStats closes every connection, deregisters mDNS and frees both ports at once. Test in Task 6.
3. Spam: repeated hellos from an unknown device or wrong codes cannot raise more than one notice per 10 minutes or exceed 5 guesses. Test in Task 2.
4. A PC without GPU temperature, battery or sensors produces a snapshot the app renders with "—" and a hidden battery tile. Tests in Task 1 (Windows) and Task 8 (Android).
5. Network changes (IP change, sleep/resume, Wi-Fi switch) — the phone reconnects by itself within 10 s of the PC being reachable again; mDNS registration is refreshed on network change. Tests in Task 4 and Task 7.

---

### Task 1: Protocol messages and snapshot builder (Windows)

**Files:**
- Create: `Services/RemoteDisplay/DisplayProtocol.cs`, `Services/RemoteDisplay/DisplaySnapshotBuilder.cs`
- Test: `tests/Kil0bitSystemMonitor.Tests/RemoteDisplayProtocolTests.cs`

**Interfaces:**
- Produces: newline-delimited JSON, camelCase, every message has `type`. Protocol v1:
  - phone → PC: `hello {v, deviceId, deviceName, token?, wants: ["processes"]?}`, `pair {code}`
  - PC → phone: `welcome {v, pcId, pcName}`, `pairing {state: "waiting"|"enter-code"|"wrong-code"|"declined"|"expired"|"muted", attemptsLeft?}`, `paired {token}`, `history {samples: snapshot[]}`, `snapshot {...}`, `alert {label, detail, at}`, `processes {top: [{name, cpu, ramMb}]}`, `bye {reason}`
  - snapshot: `{t, cpu{usage, ghz?, tempC?}, gpu{usage, tempC?, vramGb?, name}, ram{pct, usedGb, totalGb}, net{downBps, upBps, adapter}, disk{name, activity, freeGb}?, battery{pct, charging, minutesLeft?}?, sensors[{name, value, unit}], hot: string[]}`; optional fields omitted when unknown.
  - `static class DisplayProtocol { const int Version = 1; byte[] Encode(object message); bool TryDecode(ReadOnlySpan<byte> line, out JsonElement message); const int MaxLineBytes = 16384; }`
  - `sealed class DisplaySnapshotBuilder { DisplaySnapshot Build(SystemMetrics m, IReadOnlyList<AlertRule> rules, string selectedDisks); }` where `hot` lists `cpu|gpu|ram|disk|battery` whose enabled rule threshold is crossed.

- [ ] **Step 1: Write failing tests** — `snapshot_omits_unknown_readings` (CpuTemperature -1, BatteryPercent -1, no GPU temp → JSON has no `tempC`, no `battery`), `hot_lists_tiles_over_their_enabled_rule` (CPU usage 95 with rule CpuUsage>90 enabled → `hot` = ["cpu"]; disabled rule → empty), `decode_rejects_lines_over_16KB_and_non_objects`, `encode_ends_every_message_with_one_newline`.
- [ ] **Step 2: Run** `./test.ps1 -Filter "FullyQualifiedName~RemoteDisplayProtocol"` — Expected: build error, types missing.
- [ ] **Step 3: Implement** both files with `System.Text.Json` (`JsonNamingPolicy.CamelCase`, `DefaultIgnoreCondition = WhenWritingNull`).
- [ ] **Step 4: Run** the same filter — Expected: PASS.
- [ ] **Step 5: Commit** `feat: remote display protocol and snapshot builder`.

### Task 2: Trust store and pairing (Windows)

**Files:**
- Create: `Services/RemoteDisplay/DisplayTrust.cs`, `Services/RemoteDisplay/DisplayPairing.cs`
- Modify: `Models/SystemMetrics.cs` (AppConfig) — add `RemoteDisplayEnabled` (false), `RemoteDisplayPort` (47615, clamped 1024–65535), `RemoteDisplayAdbEnabled` (true), `RemoteDisplayAdbPath` (""), `RemoteDisplayPcId` (generated GUID "N" on first read when empty), `RemoteDisplayDevices` (`List<RemoteDisplayDevice>`; record `RemoteDisplayDevice(string Id, string Name, string TokenHash, DateTime PairedAt, DateTime LastSeen)`).
- Test: `tests/Kil0bitSystemMonitor.Tests/RemoteDisplayPairingTests.cs`, extend `StackChanConfigTests`-style defaults test in a new `RemoteDisplayConfigTests.cs`

**Interfaces:**
- Consumes: `AppConfig` properties above.
- Produces: `sealed class DisplayTrust(AppConfig config, TimeProvider clock) { bool IsTrusted(string deviceId, string token); string Trust(string deviceId, string name); void Remove(string deviceId); event Action<string>? Removed; void Touch(string deviceId); }` (token = Base64Url of 32 random bytes; stores SHA-256 hex; compares in constant time).
  `sealed class DisplayPairing(TimeProvider clock) { PairingRequest? Request(string deviceId, string deviceName); bool Accept(string deviceId); void Decline(string deviceId); PairResult TryCode(string deviceId, string code); event Action<PairingRequest>? Requested; string? CurrentCode; }` with `enum PairResult { Paired, Wrong, Expired, NoSession }` and `record PairingRequest(string DeviceId, string DeviceName)`. `Request` returns null while that device is muted (10 min after decline or a request left unanswered for 2 min). `Accept` creates the code (6 digits from `RandomNumberGenerator`), valid 2 min, 5 attempts.

- [ ] **Step 1: Failing tests** — `defaults_keep_the_feature_off`, `port_is_clamped`, `token_is_stored_only_as_a_hash`, `wrong_token_and_removed_device_are_not_trusted`, `one_notice_per_device_per_ten_minutes` (Review Focus 3), `five_wrong_codes_end_the_session`, `code_expires_after_two_minutes`, `accepted_code_pairs_once`.
- [ ] **Step 2: Run** `./test.ps1 -Filter "FullyQualifiedName~RemoteDisplay"` — Expected: build errors.
- [ ] **Step 3: Implement**.
- [ ] **Step 4: Run** — Expected: PASS.
- [ ] **Step 5: Commit** `feat: remote display trust store and pairing`.

### Task 3: TLS certificate and display server (Windows)

**Files:**
- Create: `Services/RemoteDisplay/DisplayCertificate.cs`, `Services/RemoteDisplay/DisplayServer.cs`
- Test: `tests/Kil0bitSystemMonitor.Tests/RemoteDisplayServerTests.cs`

**Interfaces:**
- Consumes: Task 1 protocol and builder, Task 2 trust and pairing.
- Produces: `static class DisplayCertificate { X509Certificate2 LoadOrCreate(string path); }` — ECDSA P-256 self-signed, 10 years, PFX bytes protected with DPAPI CurrentUser (entropy "MicaStats.RemoteDisplay"), file `%APPDATA%\MicaStats\remote-display.cert`.
  `sealed class DisplayServer : IAsyncDisposable { DisplayServer(DisplayServerOptions o, DisplayTrust trust, DisplayPairing pairing, Func<DisplaySnapshot?> latest, TimeProvider clock); Task StartAsync(); Task StopAsync(); void Publish(DisplaySnapshot s); void PublishAlert(AlertEvent a); void PublishProcesses(IReadOnlyList<ProcessUsage> top); int ConnectedCount; event Action? Changed; void Disconnect(string deviceId); }` with `record DisplayServerOptions(IPAddress Bind, int Port, X509Certificate2 Certificate, string PcId, string PcName, int MaxClients = 4)`.
  Per client: SslStream (TLS 1.2/1.3), hello within 10 s or drop; trusted → `welcome`, `history` (≤60 samples from a ring buffer kept by the server), then live messages; unknown → pairing flow; each client has a single-slot "latest snapshot" mailbox and its own writer task; write timeout 5 s drops the client.

- [ ] **Step 1: Failing tests** (loopback, test certificate from `DisplayCertificate.LoadOrCreate` in a temp dir, client = `SslStream` accepting any cert):
  `trusted_device_gets_welcome_history_then_snapshots`, `unknown_device_waits_then_pairs_with_the_code`, `wrong_code_reports_attempts_left`, `fifth_client_is_refused_with_bye`, `stalled_reader_is_dropped_without_blocking_publish` (Review Focus 1: client never reads; 200 `Publish` calls return within 1 s total; client dropped after write timeout; memory per client stays one snapshot), `no_hello_within_10s_is_dropped`, `processes_only_sent_to_clients_that_asked`, `certificate_is_reused_across_loads`.
- [ ] **Step 2: Run** `./test.ps1 -Filter "FullyQualifiedName~RemoteDisplayServer"` — Expected: build error.
- [ ] **Step 3: Implement** (injectable timeouts for tests via options).
- [ ] **Step 4: Run** — Expected: PASS.
- [ ] **Step 5: Commit** `feat: remote display TLS server`.

### Task 4: Discovery — mDNS registration and UDP probe (Windows)

**Files:**
- Create: `Services/RemoteDisplay/MdnsRegistration.cs`, `Services/RemoteDisplay/UdpProbeResponder.cs`
- Test: `tests/Kil0bitSystemMonitor.Tests/RemoteDisplayDiscoveryTests.cs`

**Interfaces:**
- Produces: `sealed class MdnsRegistration : IDisposable { static bool IsSupported; void Register(string instanceName, int port, IReadOnlyDictionary<string,string> txt); void Unregister(); }` — P/Invoke `DnsServiceConstructInstance`, `DnsServiceRegister`, `DnsServiceDeRegister`, `DnsServiceFreeInstance` (dnsapi.dll); instance name = PC name, host = `<computer>.local`. Re-registers on `NetworkChange.NetworkAddressChanged` (debounced 2 s).
  `sealed class UdpProbeResponder : IDisposable { UdpProbeResponder(int port, Func<byte[]> answer); void Start(); }` — replies only to datagram exactly `MICASTATS?` with `{"type":"here","v":1,"pcId","pcName","port"}`; rate limit 10 replies/s.

- [ ] **Step 1: Failing tests** — `probe_answers_with_pc_identity_and_port` (loopback UDP), `probe_ignores_other_datagrams`, `probe_rate_limits`, `mdns_txt_contains_id_name_version` (tests the TXT builder; the native call is wrapped behind an interface and verified manually in Task 10), `address_change_reregisters_after_debounce` (Review Focus 5, fake network-change source).
- [ ] **Step 2: Run** `./test.ps1 -Filter "FullyQualifiedName~RemoteDisplayDiscovery"` — Expected: build error.
- [ ] **Step 3: Implement**.
- [ ] **Step 4: Run** — Expected: PASS. Then manual: with the feature host from a test console, `dns-sd`-style check is deferred to Task 10 on the phone.
- [ ] **Step 5: Commit** `feat: remote display discovery`.

### Task 5: ADB bridge for USB phones (Windows)

**Files:**
- Create: `Services/RemoteDisplay/AdbBridge.cs`
- Test: `tests/Kil0bitSystemMonitor.Tests/RemoteDisplayAdbTests.cs`

**Interfaces:**
- Produces: `sealed class AdbBridge : IDisposable { AdbBridge(Func<string?> adbPath, IProcessRunner runner, TimeProvider clock, int port); void Start(); void Stop(); IReadOnlyList<AdbPhone> Phones; event Action? Changed; static string? FindAdb(string configuredPath); }` with `record AdbPhone(string Serial, string Model, AdbState State)` (`Authorized`, `Unauthorized`, `Offline`) and `interface IProcessRunner { Task<(int Exit, string Output)> RunAsync(string exe, string args, TimeSpan timeout, CancellationToken ct); }`.
  Polls `adb devices -l` every 3 s; for each newly authorized serial runs `adb -s <serial> reverse tcp:<port> tcp:<port>`; repeats after reconnect. `FindAdb` order: configured path, `%LOCALAPPDATA%\Android\Sdk\platform-tools\adb.exe`, `ANDROID_HOME`/`ANDROID_SDK_ROOT`, PATH. Runs adb with no window, below-normal priority.

- [ ] **Step 1: Failing tests** — `authorized_phone_gets_reverse_once`, `replugged_phone_gets_reverse_again`, `unauthorized_phone_is_listed_but_not_reversed`, `missing_adb_reports_not_found`, `adb_timeout_does_not_stop_polling`.
- [ ] **Step 2: Run** `./test.ps1 -Filter "FullyQualifiedName~RemoteDisplayAdb"` — Expected: build error.
- [ ] **Step 3: Implement**.
- [ ] **Step 4: Run** — Expected: PASS.
- [ ] **Step 5: Commit** `feat: remote display ADB bridge`.

### Task 6: App wiring, Settings page and pairing notice (Windows)

**Files:**
- Create: `Services/RemoteDisplay/RemoteDisplayHost.cs`, `App.RemoteDisplay.cs`, `RemoteDisplayPairWindow.cs` (small topmost notice like `BreakToastWindow`), `SettingsWindow.RemoteDisplay.cs`
- Modify: `App.xaml.cs` (start after `StartStackChan`, stop in shutdown), `SettingsWindow.xaml` (nav item `Tag="RemoteDisplay"` "Phone & tablet display", section `RemoteDisplaySection`), `SettingsWindow.xaml.cs` (case), `Services/Localization/Catalogs/settings.json` + `app.json`, `GUIDE.md`, `CONTEXT.md` (glossary: Display device, Pairing code)
- Test: `tests/Kil0bitSystemMonitor.Tests/RemoteDisplayHostTests.cs`, `RemoteDisplaySettingsTests.cs`

**Interfaces:**
- Consumes: Tasks 1–5; `MetricsHistory.Updated/Latest`, `AlertMonitor.Raised/Rules`, `App.SharedProcessSampler` (`Retain()`/`Release()` only while a client asked for processes).
- Produces: `sealed class RemoteDisplayHost : IAsyncDisposable { Task ApplyAsync(); RemoteDisplayStatus Status; event Action? Changed; void Pair(); }` — starts/stops server, discovery, ADB bridge from config; restarts on port change; `record RemoteDisplayStatus(bool Running, string? Error, IReadOnlyList<string> Addresses, int Connected, IReadOnlyList<AdbPhone> UsbPhones, bool AdbFound)`.
  Settings page: switch, status, port box, **Pair a new device** (opens the code), trusted list (name, last seen, Remove), USB section (adb found/path box/Browse, phones seen, "Connect over USB" switch, link to platform-tools page and a one-line USB debugging how-to), firewall hint ("When Windows asks, allow both Private and Public networks to use it at the office").

- [ ] **Step 1: Failing tests** — `off_means_nothing_listens` (port free, no UDP, no mDNS calls, no adb runs), `turning_off_closes_clients_and_frees_ports` and `port_change_rebinds` (Review Focus 2), `removing_a_device_drops_its_connection`, `settings_page_markup_has_switch_pair_button_device_list_and_usb_section`, `every_new_string_has_thai`.
- [ ] **Step 2: Run** `./test.ps1 -Filter "FullyQualifiedName~RemoteDisplay"` — Expected: failures/build errors.
- [ ] **Step 3: Implement**; pairing notice shows device name, **Pair** and **Not now**; after Pair it shows the code in large digits with a 2-minute countdown.
- [ ] **Step 4: Run** the filter, then the full suite `./test.ps1` — Expected: all PASS.
- [ ] **Step 5: Commit** `feat: phone and tablet display service in MicaStats`.

### Task 7: Android project, protocol and connection (Kotlin)

**Files:**
- Create: `android/settings.gradle.kts`, `android/build.gradle.kts`, `android/gradle.properties`, `android/gradlew(.bat)` + wrapper, `android/local.properties` (git-ignored; `sdk.dir`), `android/app/build.gradle.kts`, `android/app/src/main/AndroidManifest.xml`, `android/app/src/main/java/com/kil0bit/micastats/display/protocol/{Messages.kt, Snapshot.kt}`, `.../net/{PinnedTls.kt, DisplayConnection.kt, Credentials.kt}`, tests under `android/app/src/test/java/...`
- Modify: `.gitignore` (android build outputs, `local.properties`, `.gradle/`)

**Interfaces:**
- Consumes: Task 1 protocol v1 exactly.
- Produces: `sealed interface ConnectionState { Searching; Connecting(pc); WaitingForOwner(pc); EnterCode(pc, attemptsLeft?); Live(pc, via: Via); Reconnecting(pc); Failed(reason) }`, `enum Via { Wifi, Usb }`;
  `class DisplayConnection(scope, socketFactory: PinnedTls, credentials: Credentials) { val state: StateFlow<ConnectionState>; val snapshots: StateFlow<Snapshot?>; val history: StateFlow<List<Snapshot>>; val alerts: SharedFlow<Alert>; val processes: StateFlow<List<Proc>>; fun connect(target: PcTarget); fun submitCode(code: String); fun disconnect() }`;
  `class PinnedTls { fun socketFor(host, port, pinnedSha256: String?): SSLSocket }` (TOFU: null pin accepts and reports the fingerprint; non-null rejects mismatches);
  `class Credentials(prefs) { deviceId; tokenFor(pcId); pinFor(pcId); save(pcId, token, pin); forget(pcId) }` — EncryptedSharedPreferences-free implementation using Android Keystore AES-GCM wrap.
  Reconnect: backoff 1, 2, 4, 8 s capped at 8 s; "stale" when no snapshot for 3 s.

- [ ] **Step 1: Toolchain** — pick the newest stable Android Gradle Plugin, Kotlin and Compose BOM that support compileSdk 37 by reading Google Maven metadata (`https://dl.google.com/dl/android/maven2/com/android/tools/build/gradle/maven-metadata.xml`) and the Kotlin release page; record the chosen versions in the ledger. Generate the Gradle wrapper. Run `gradlew.bat --version` with `JAVA_HOME` = JDK 21 — Expected: prints versions.
- [ ] **Step 2: Failing JVM tests** — `decodes_snapshot_with_missing_fields`, `encodes_hello_with_token_and_wants`, `pairing_flow_reaches_live` (fake server over a local `SSLServerSocket` with a test keystore), `mismatched_pin_fails`, `reconnects_with_backoff_after_server_restart` (Review Focus 5), `stale_after_three_seconds_without_snapshot`.
- [ ] **Step 3: Run** `android\gradlew.bat -p android testDebugUnitTest` at below-normal priority — Expected: compile failures.
- [ ] **Step 4: Implement**.
- [ ] **Step 5: Run** — Expected: PASS.
- [ ] **Step 6: Commit** `feat(android): project, protocol and pinned TLS connection`.

### Task 8: Android discovery and dashboard UI

**Files:**
- Create: `.../discovery/{NsdDiscovery.kt, UdpProbe.kt, Discovery.kt}`, `.../ui/{MainActivity.kt, DashboardScreen.kt, Tile.kt, Sparkline.kt, PickerScreen.kt, PairScreen.kt, Theme.kt}`, `res/values/strings.xml`, `res/values-th/strings.xml`, launcher icon (vector)
- Test: `android/app/src/test/.../{UdpProbeTest.kt, DashboardModelTest.kt}`

**Interfaces:**
- Consumes: Task 7 `DisplayConnection`, `Snapshot`.
- Produces: `class Discovery { val found: StateFlow<List<PcTarget>>; fun start(); fun stop() }` merging NSD `_micastats._tcp`, UDP probe broadcast to 255.255.255.255:47616 every 3 s while the picker shows, and a fixed `PcTarget("USB", "127.0.0.1", 47615, via = Usb)` probed by connect attempt; `data class PcTarget(pcId?, name, host, port, via)`.
  `object DashboardModel { fun tiles(s: Snapshot?, history: List<Snapshot>, tablet: Boolean): List<TileModel> }` — phone: CPU, GPU, RAM, Network, Disk, Battery (Battery replaced by Sensors when no battery); tablet adds Top processes and Sensors; missing values → "—"; `hot` → amber.
  Screens: picker (found PCs, manual address, USB entry), pair (waiting / code entry with 6 boxes), dashboard (header: PC name, Wi-Fi/USB, clock, live dot; alert bar; grid 3×2 phone, 4×2 tablet ≥600dp, 2 columns portrait). Dashboard: `FLAG_KEEP_SCREEN_ON`, immersive system bars; last PC auto-connects on launch.

- [ ] **Step 1: Failing tests** — `probe_reply_parses_to_target`, `phone_tiles_hide_battery_without_battery_and_show_dash_for_missing` (Review Focus 4), `tablet_adds_processes_and_sensors`, `hot_tile_is_amber`.
- [ ] **Step 2: Run** `android\gradlew.bat -p android testDebugUnitTest` — Expected: failures.
- [ ] **Step 3: Implement**.
- [ ] **Step 4: Run** tests, then `android\gradlew.bat -p android assembleDebug` — Expected: PASS and `app-debug.apk`.
- [ ] **Step 5: Commit** `feat(android): discovery, pairing and dashboard`.

### Task 9: Whole-branch review

- [ ] Run `./test.ps1` and the Android unit tests; build Release under `artifacts/android-display/Release` and the APK under `artifacts/android-display/`.
- [ ] Final review by a fresh reviewer on the most capable model and by Codex in parallel (owner rule); one fix pass for Critical/Important findings, each RED→GREEN.

### Task 10: On-device verification and handoff

- [ ] Deploy MicaStats (normal Quit, backup, hash check, relaunch); with USB debugging on, `adb install -r` the APK on the OPPO A31.
- [ ] Check on device: discovery over Wi-Fi lists the PC; pairing notice → code → Live; USB path via ADB reverse shows "USB"; dashboard values match MicaStats; unplug/replug and Wi-Fi off/on reconnect within 10 s; turning the feature off ends the stream. Record results in `artifacts/android-display/validation.md`.
- [ ] Update `GUIDE.md` (how to install the APK, enable USB debugging, pair) and memory; report to the owner.
