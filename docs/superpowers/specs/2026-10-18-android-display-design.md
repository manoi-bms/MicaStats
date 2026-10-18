# MicaStats Display for Android — design

Date: 2026-10-18 · Status: owner answers applied; awaiting approval

## Intent

The owner wants a phone or tablet standing next to the laptop to act as a full-screen MicaStats
dashboard: live system status at a glance, readable from across the desk, without giving up
screen space on the PC. The phone finds the PC by itself on the local network (mDNS/Bonjour),
and also works over the USB cable.

## Goals

- An Android app, **MicaStats Display**, that opens straight to a full-screen live dashboard.
- MicaStats on Windows serves live status to paired phones and tablets over the local network.
- Zero typing in the common case: the app discovers the PC, the owner pairs once with a code.
- Works over Wi-Fi and over USB.

## Non-goals

- Controlling the PC from the phone (ending processes, changing settings). The link is read-only.
- Viewing over the internet, cloud relay, or accounts.
- iPhone/iPad, Play Store publishing, home-screen widgets.

## Anti-goals (would make this a failure even if it works)

- Any device on a shared or office Wi-Fi can watch the PC's status without the owner's consent.
- MicaStats opens a network port without the owner turning the feature on.
- The dashboard is hard to read at arm's length, or the phone screen sleeps while showing it.
- The Windows app becomes slower or less stable because a phone is connected or disconnects.

## Decided by the owner

- **Full-screen dashboard, layout A "six live tiles"** (mockup chosen in the browser companion):
  a big value plus a 1-minute graph per tile for CPU, GPU, RAM, network, disk and battery; a tile
  turns amber when its value crosses the owner's alert threshold; an alert bar across the top
  names the active alert.
- **Content:** what the desktop overlay and diagnostics show — CPU, GPU, RAM, temperatures,
  network, disk, battery, alerts.
- **Pairing:** the first connection from a new device shows a 6-digit code in MicaStats; the owner
  types it on the phone once; the device stays trusted until removed in MicaStats Settings.
- **Transports:** Wi-Fi discovery and connection, and USB.
- **Networks:** works on any Wi-Fi or Ethernet network the PC is on, office included — not only
  networks Windows marks Private. (Pairing is what keeps strangers out.)
- **USB uses ADB**, not USB tethering, so the laptop's internet never moves to the phone's data.
  MicaStats sets the ADB link up by itself and again after each replug or phone restart.
- **PC locked:** the phone keeps showing live stats while the PC is locked (owner answered "yes" to
  keep showing; read as: no blanking, top processes included).

## Decided by the designer (owner may override)

- **Phone vs tablet:** phone landscape shows the six tiles in 3×2; tablet (smallest width
  ≥ 600 dp) shows 4×2, adding **Top processes** (top 5 by CPU) and **Sensors** (temperatures and
  fans). Portrait stacks the same tiles in two columns.
- **Tile details:** CPU — usage, clock, temperature. GPU — usage, temperature, VRAM, adapter name.
  RAM — percent, used/total. Network — down and up rates, adapter. Disk — busiest selected disk's
  activity and free space. Battery — percent, charging, time left (tile hidden on desktops without
  a battery; tablet grid fills the slot with Sensors).
- **Header line:** PC name, connection (Wi-Fi/USB), time, and a dot that turns grey when data is
  more than 3 seconds old ("Reconnecting…").
- **Look:** dark theme matching MicaStats (background #0F1115, tiles #1A1D24, accent #3FD2E4,
  amber #E8A53C). Thai and English, Thai by default, following the phone's language.
- **Behavior:** screen kept on and system bars hidden while the dashboard shows; reconnects by
  itself; remembers the last PC and connects to it on launch.
- **Android support:** Android 9 (API 28) and newer — the owner's OPPO A31 runs Android 9.
  Kotlin and Jetpack Compose; no third-party network or discovery libraries.
- **Discovery:** MicaStats registers an mDNS/DNS-SD service `_micastats._tcp` with TXT records
  `id` (stable random PC id), `name` (PC name), `v` (protocol version). It uses Windows' own mDNS
  responder (`DnsServiceRegister`, Windows 10 1809+), so MicaStats does not open port 5353 itself.
  The app browses with Android `NsdManager`. **Fallback:** the app also sends a UDP broadcast probe
  to port 47616 and MicaStats answers with the same id/name/port, for networks or ROMs where
  mDNS is unreliable. The owner can also type an address by hand.
- **Stream:** TCP port 47615 (configurable). TLS with a certificate MicaStats generates once and
  keeps; the phone pins its fingerprint at pairing (trust on first use), so stats and the pairing
  code are not readable by others on the Wi-Fi. Messages are newline-delimited JSON.
- **Pairing protocol:** after TLS, the phone sends its device id and name. Unknown device →
  MicaStats shows a small notice "<device> wants to connect — Pair?"; only when the owner clicks
  Pair (or uses **Pair a new device** in Settings) does a 6-digit code appear (valid 2 minutes,
  5 wrong attempts end it). A device whose request was ignored or declined is muted for 10 minutes,
  so nobody can keep popping notices. The phone sends the code; on success MicaStats issues a random device token. MicaStats
  stores only a SHA-256 hash of the token with the device name and last-seen time; the phone keeps
  the token in Android Keystore-backed storage. A trusted device reconnects with its token and
  needs no code. Removing a device in Settings drops its connection at once.
- **Data rate:** one snapshot per second (matching MicaStats' sampling); on connect, a backfill of
  the last 60 seconds for the graphs; alert events as they happen; top processes every 2 seconds
  (tablet only asks for them). A paused or slow phone gets the newest snapshot, never a queue.
- **USB (ADB):** MicaStats finds an existing `adb.exe` (Android SDK, PATH, or a path set in
  Settings) and, while the feature is on, watches `adb devices`; for each authorized phone it runs
  `adb reverse tcp:47615 tcp:47615`, again after replug or restart. The app always also tries
  `127.0.0.1:47615`, so over USB it connects with no discovery. MicaStats does not ship ADB; the
  Settings page links to Google's platform-tools download and explains enabling USB debugging.
  The phone shows "USB" in the header when connected this way.
- **Windows side:** a new **Phone & tablet display** page in Settings: on/off switch (off by
  default), status (listening address, connected devices), **Pair a new device** (shows the code),
  the trusted device list with Remove, the port, and the USB (ADB) section: adb found/path, phones
  seen, "Connect over USB" on/off. When turned on, Windows asks to allow the
  firewall once. Off means no listening socket and no mDNS registration.
- **Where the code lives:** Windows service under `Services/RemoteDisplay/`, Settings page beside
  the others; the Android project under `android/` in this repository with its own Gradle wrapper.
  The APK is built locally and sideloaded; attaching it to a GitHub release is a later decision.

## Constraints

- No Android SDK is installed except an obsolete one; a current SDK and Gradle are installed
  user-locally (as the .NET SDK is). JDK 17 and 21 are present.
- The test phone is an OPPO A31 (Android 9) on USB; USB debugging must be enabled by the owner to
  install builds over ADB.
- Listening covers Wi-Fi and Ethernet adapters. Windows' first-run firewall prompt offers Private
  and Public checkboxes; the Settings page tells the owner to tick both for office networks, and
  shows "Blocked by firewall on this network" when no phone has reached it while discovery is
  answered elsewhere (best effort).
- MicaStats rules apply: tests at below-normal priority via `test.ps1`, builds staged under
  `artifacts/`, no private hosts or addresses in anything pushed to GitHub, Thai catalog entries
  for every new Windows string.
- Must not disturb other MicaStats features; the display service starts only when enabled and
  failures stay inside it.

## Left to the builder

- Exact JSON field names and message shapes (versioned with `v`), class structure, and how the
  snapshot is assembled from `MetricsHistory`, `AlertEvaluator` events and `ProcessSampler`.
- Graph drawing in Compose, tile typography, and animation.
- Certificate generation details and storage location (protected with DPAPI like other secrets).
- Reconnect timing, socket timeouts, and the limit on simultaneous phones (suggested 4).
- Test strategy: .NET tests for the server, pairing and discovery answers; JVM unit tests for the
  app's protocol and state; an on-device check with the owner's phone.

## Risks and open points

- Trust on first use: an attacker actively intercepting the very first pairing on the same network
  could pair in the middle. Accepted for read-only stats; the pairing dialog shows the device name
  so the owner sees what is pairing.
- Some Android ROMs throttle or break `NsdManager`; the UDP probe and manual address cover this.
- Windows' mDNS registration API needs Windows 10 1809+; on older Windows only the UDP probe and
  manual address work.
