# NMEA2000-Analyzer

NMEA2000 log analyzer for Windows, using the canboat JSON definitions for PGN decoding.

![App Screenshot](images/Screenshot1.png)

## Platform

Windows 10/11 only

## Supported log formats

* TwoCan CSV
* Actisense EBL binary log
* CanDump
* Yacht Devices Wireless Gateway
* PCANView
* Yacht Devices CSV

## PGN Definitions

Custom PGN overrides can be added in `local.json`.

Numeric fields can specify an optional unsigned integer `RawRangeMax`. Wire values above this limit decode as `Not available` before resolution or unit conversion is applied. This preserves exact sentinel boundaries even when scaled ranges use floating-point values.

For example, Raymarine Sailing Data uses `"RawRangeMax": 4294967292` for its 32-bit distance fields and `"RawRangeMax": 65531` for its 16-bit target speed. Fields without this property retain their existing decoding behavior.

## Releases

The release workflow keeps only the newest published release and its downloads. After verifying that release has a complete application ZIP, it removes older published releases while preserving Git tags and commit history. Draft releases are left alone.

The ZIP is uploaded directly to the release. Separate workflow build artifacts are not retained; previously stored duplicate application artifacts are removed after a successful release.

## Presets

You can define your own presets in `presets.json`.

## Live capture

Supported capture interfaces:

* CANable-compatible boards using the PCAN driver
* Actisense NGT-1 compatible direct serial capture
* Actisense DLL capture
* Mastervolt 77030100 USB Interface and compatible Mastervolt HID gateways
* SocketCAN over SSH with password authentication and `candump -L`

Saved captures are exported in candump format.

### SSH streaming capture

Choose `File -> Capture -> Candump over SSH` and enter the host, SSH port, username,
password, and one CAN interface (for example, `can0` or `vecan1`). The interface must
already be configured on the remote Linux host, with `candump` available in PATH.
The analyzer checks the remote user ID. Non-root accounts run both `candump` and
`cansend` through `sudo -S`, using the SSH password through standard input. The
account must have sudo permission for those commands. Root accounts run them directly.
The password is sent only when sudo prompts for it; passwordless or cached sudo
commands receive no password input.

The analyzer runs `candump -L`, preserves its Unix timestamps, and streams frames
directly into memory. Both Assembled and Unassembled views update during capture;
filters and packet inspection remain available. No temporary capture log is written.
`Stop` retains the capture for analysis; `File -> Save` explicitly exports it.
The frame limit (250,000 by default) stops capture while retaining the collected frames.

The dialog remembers the last connection values in
`%LOCALAPPDATA%\NMEA2000Analyzer\ssh-capture.json`, excluding the password.
SSH host fingerprints are remembered separately in `ssh-known-hosts.json` in that folder.

`Request device info` uses `cansend` through another channel of the same SSH connection.
It discovers addresses, claims an available source address, and requests Product
Information (126996), Configuration Information (126998), and PGN Lists (126464).
Replies arrive through the running capture stream. The remote interface must support
transmission, and `cansend` must be available in PATH. Address conflicts are handled
by yielding and claiming a different address.

## Views

The main grid can switch between:

* `Assembled` packets
* `Unassembled` raw frames

## Statistics

In `Statistics`:

* double-click a row in `Devices` to open a packet-rate graph for that device
* double-click a row in `PGNs` to open a packet-rate graph for that PGN
* graphs are available only when the loaded log contains timestamps

![Traffic Graph Screenshot](images/Screenshot2.png)

In `Statistics -> Devices`:

* right-click a device row and choose `Supported PGNs` to see transmit and receive PGN lists learned from `126464`
* right-click a device row and choose `Emulate this device` to replay that device over PCAN from the currently loaded log

![Supported PGNs Screenshot](images/Screenshot3.png)

## Device emulation

Device emulation uses the currently loaded log as the replay source.

* startup sends the device address claim from the selected emulated source address
* routine packets from that device are replayed in a loop using the original raw-frame timing
* destination remaps are learned from a short live bus scan before the emulation window opens
* ISO Requests received during emulation are answered from the recorded device-information PGNs when available

## Highlighting

Optional PGN row highlights can be defined in `highlight.json` using web colors such as `#F8D7DA`.

## Export

`File -> Save` exports the full unassembled capture in candump format.

## Command line

You can open a file directly from the command line:

```powershell
NMEA2000Analyzer.exe "C:\path\to\capture.log"
```

The file is loaded on startup using the same detection logic as `File -> Open`.

For CLI-style validation and search commands:

```powershell
NMEA2000Analyzer.exe --summary "C:\path\to\capture.log"
NMEA2000Analyzer.exe --verify "C:\path\to\capture.log"
NMEA2000Analyzer.exe --search-pgn 126208
```

Commands:

* `--summary <file>` prints a JSON load summary
* `--verify <file>` loads the file and returns success/failure
* `--search-pgn <pgn>` searches all files in the current working directory and prints matching filenames
