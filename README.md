# CC2Moonraker

An externally hosted Moonraker-compatible interface for the Elegoo Centauri
Carbon 2, built in C# on .NET 10. The bridge will run on a separate Windows,
Linux, or macOS host, without installing software on the printer.

**Protocol distinction:** Elegoo's official SDK routes CC2 through MQTT,
with a different message contract from classic SDCP. Both protocol references
are retained; the implementation must follow the CC2 adapter, not assume the
original Centauri Carbon's SDCP commands apply.

## Compatibility objective

Present a faithful Moonraker-compatible printer interface to clients configured
with the bridge's address. Whether the API runs on the printer or on a separate
host should not change the client-facing contract.

OrcaSlicer interoperability is the first objective, not the feature ceiling.
The architecture should support additional Moonraker APIs that OrcaSlicer does
not use. This means implementing real state, file/job semantics, notifications,
authentication, and errors, not an Orca-specific mock that merely passes a
connection check. Printer-dependent features remain limited by what CC2's
interfaces actually expose; host-owned features can be implemented by the bridge.

## Current status

This is an initial **partial Moonraker-compatible bridge**, with an embedded
Mainsail v2.19.0 frontend. It implements CC2 discovery/MQTT registration,
heartbeat/reconnect, correlated requests, state mapping, HTTP and WebSocket
JSON-RPC, persistent bridge-owned G-code files/settings, file transfer, and a
bounded set of printer command translations.

OrcaSlicer/Mainsail client shapes and a local CC2 simulator are used for
validation. Stock CC2 firmware **02.01.01.13** has also been exercised for
authenticated LAN registration, file transfer/readback/deletion, heater warmup,
fan controls, XYZ homing, and live notifications. Three explicitly approved
small PLA jobs verified Canvas tray-0 loading/mapping, actual completion,
pause, resume, and cancel. Resume/cancel exposed an acknowledgment-timeout
mismatch; the longer vendor control window passed the physical retest.
Stock idle telemetry also clears the finished job fields; the bridge now
retains observed terminal outcomes, with fail-before/pass-after regressions.
Simulator success is not certification of complete Moonraker coverage.

| Endpoint | Purpose |
| --- | --- |
| `GET /` | Bundled Mainsail frontend; redirects to bridge sign-in when a key is required. |
| `GET /bridge` | Bridge sign-in and setup guidance. |
| `GET /bridge/status` | Authenticated bridge/backend state and implementation identity. |
| `GET /healthz` | Web-host liveness only, not printer connectivity or readiness. |

## First launch

The deployed application is **one executable**. It needs neither an installed
.NET runtime nor Node.js, nginx, Python, a separate Mainsail install, or loose
HTML/CSS/JavaScript files. Defaults are compiled in; configuration is supplied
through environment variables or standard .NET command-line configuration.

Example in PowerShell:

```powershell
$env:Bridge__PrinterHost = "<printer address>"
$env:Bridge__AccessCode = "<printer access code>"
$env:Bridge__ApiKey = "<a long random bridge API key>"
.\CC2Moonraker.exe --urls http://0.0.0.0:7125
```

Open the bridge's address in a browser and sign in with the **bridge API key**,
not the printer code. Browser sessions use HttpOnly cookies; native clients use
`X-Api-Key`. Without a configured bridge key, API access is restricted to
loopback connections. Set a key before enabling access from another machine.
Use TLS via a trusted reverse proxy on networks that are not fully trusted.
Preserve the external Host header. Forwarded protocol/client headers are trusted
only from loopback by default; configure explicit `Bridge:TrustedProxies`
addresses for a separate proxy or container.

Configure OrcaSlicer with host type **Moonraker**, the bridge address/port, and
the bridge API key. Set its WebUI address to that same bridge address and
disable `use_3mf`: the initial implementation prints plain `.gcode` files.
Use a CC2-compatible G-code printer profile; API compatibility does not make an
arbitrary Klipper printer profile suitable for CC2 firmware.

## Implemented behavior and limits

| Area | Initial behavior |
| --- | --- |
| CC2 connection | UDP discovery or configured serial, MQTT 3.1.1 on TCP, required registration, application heartbeat, full status refresh, and reconnect. |
| State | Available heaters/fans, print state/progress, toolhead position, and Canvas inventory; missing coordinate transforms are not fabricated. |
| Moonraker API | Server/printer information, object query/subscription, client identification, lifecycle/status notifications, upload/download, directory/list/metadata, database settings, temperature/G-code stores, and host information. |
| Commands | Start/pause/resume/cancel; G28; M104/M140/M106/M107; supported SET_HEATER_TEMPERATURE/SET_FAN_SPEED; SDCARD_PRINT_FILE. Scripts are prevalidated before sending anything. |
| G-code storage | Files are owned by the bridge. Connected uploads transfer verified MD5/chunk ranges to CC2 before returning, while upload-only never starts a job. A per-connection cache avoids transferring the same file again during Orca's short print-start request. Offline uploads store locally. Directly uploaded printer files are not yet imported. |
| Canvas | Read-only inventory and an optional explicit `Bridge:SlotMap`. Multi-tool jobs without a complete mapping are rejected, not silently assigned to a tray. Actual firmware mapping behavior needs verification. |

Missing acknowledgments and failed transfers produce errors; control requests
are **never automatically retried**. A missing acknowledgment may mean the
printer performed the action, so inspect its state before manually retrying.
Resume and cancel use `Bridge__ControlTimeoutSeconds` (default 60 seconds),
matching the vendor Device page's longer control window; status/discovery
requests retain the shorter `Bridge__RequestTimeoutSeconds` timeout.
For large files saved while the printer was offline, re-upload after it connects
before starting through OrcaSlicer; its print-start timeout is shorter than its
upload timeout. Transfer caches are invalidated on reconnect or file changes.

**Do not rely on Mainsail's Emergency Stop button:** no verified CC2 emergency
stop translation is implemented. That endpoint returns an explicit error;
cancel-print is not mislabeled as emergency stop. Arbitrary G-code, coordinate
offset changes, firmware restart/update, printer configuration editing, full
history/job queues, and other unimplemented Moonraker features also remain
unsupported rather than receiving fabricated success responses.

Host data is created under the user's local application-data directory by
default. Override with `Bridge__DataDirectory` for portable storage or a
container volume. These generated data files are runtime state, not deployment
dependencies. A single executable is the deployment payload; native runtime
libraries may be extracted to the OS temporary directory by .NET.

## Verification

The simulator runner never contacts a physical printer:

```powershell
python scripts\test_integration.py artifacts\win-x64\CC2Moonraker.exe
```

The explicit hardware runner uses a private credential file and saves captures
locally. Keep both under the Git-ignored `artifacts` directory:

```powershell
python scripts\test_live.py --printer-host "<printer address>" `
  --access-code-file artifacts\printer-access-code.txt `
  --output artifacts\device-probes\hardware.json `
  --executable artifacts\win-x64\CC2Moonraker.exe --files --controls --motion
```

`--files` uploads more than one chunk, replaces the file, compares downloaded
printer bytes, and deletes only its own test file. `--controls` checks heater
warmup and fan feedback, then restores the previous targets and fan settings.
`--motion` homes XYZ and checks exported position; ensure the build plate is
clear. Stock firmware may warm the nozzle while homing. None of these switches
starts a print or performs extrusion/filament loading.

Installed OrcaSlicer **2.5.2** and ElegooSlicer **1.5.3.5** passed their native
Moonraker connection and upload-only flows using isolated profiles. Uploaded
printer bytes were compared with the bridge copy, and upload-only left the
printer idle. Physical job lifecycle tests used actual OrcaSlicer-generated
CC2 G-code. The native GUI's combined Upload and Print button was not exercised
as an additional print. Embedded Mainsail displayed real temperatures and sent
a fan command with verified physical feedback.

Resume/cancel may take longer than a status query; their default control
timeout is 60 seconds. Completed/cancelled print status and filename remain
available after stock firmware clears its idle telemetry. New jobs and
disconnects invalidate the retained outcome rather than reusing stale state.

CC2's flattened position fields are exported as `toolhead.position`, including
firmware that names the extrusion coordinate `extruder` rather than `e`.
They do not establish Klipper's G-code coordinate transforms. Mainsail's
coordinate, jog, Z-offset, and machine-limit controls are therefore not fully
supported; do not mistake its default coordinate display for measured positions.

The current transport implements direct LAN MQTT, not Elegoo's cloud service.
The printer's LAN-only setting disables Elegoo cloud/app access. Concurrent
direct-LAN/cloud control has not been verified on stock firmware.

## Development

Project-owned C# uses 1TBS, braces around every control-flow body, two-space
indentation, no tabs, and explicit types wherever expressible. Optional
continuations are joined when the resulting line is shorter than 300 characters.
`.editorconfig` and the syntax-aware wrapping helper record these rules:

```powershell
dotnet format style CC2Moonraker.csproj --diagnostics IDE0008 IDE0011 --no-restore
dotnet format whitespace CC2Moonraker.csproj --no-restore
.\scripts\Format-CSharpWrapping.ps1
```

Repeat the style command if dependent type conversions expose more `IDE0008`
diagnostics. CI checks the combined formatter output because Roslyn alone
re-expands some expressions regardless of the configured line-length threshold.

Install a stable .NET 10 SDK, or open `CC2Moonraker.slnx` in Visual Studio 2026
with the ASP.NET/web development workload.

Clone with `--recurse-submodules` to include the pinned reference source trees.
For an existing clone, run:

```text
git submodule update --init --recursive
```

```text
dotnet build CC2Moonraker.slnx --configuration Release
dotnet run --project CC2Moonraker.csproj --no-launch-profile
```

The host defaults to `http://127.0.0.1:7125`. Override the address with standard
ASP.NET Core configuration, for example:

```text
dotnet run --project CC2Moonraker.csproj --no-launch-profile -- --urls http://127.0.0.1:7126
```

`ASPNETCORE_URLS` is also supported when no launch profile overrides it.
`global.json` selects a stable .NET 10 SDK, accepts newer .NET 10 feature bands,
and supports an optional, Git-ignored project-local SDK in `.dotnet`.

## Self-contained publishing

Publish a separate executable for each operating system and architecture:

```text
dotnet publish CC2Moonraker.csproj --configuration Release --runtime win-x64 -p:PublishProfile=SelfContained
```

Replace `win-x64` with the appropriate runtime identifier:

| Operating system | x64 | ARM64 | Executable |
| --- | --- | --- | --- |
| Windows | `win-x64` | `win-arm64` | `CC2Moonraker.exe` |
| Linux | `linux-x64` | `linux-arm64` | `CC2Moonraker` |
| macOS | `osx-x64` | `osx-arm64` | `CC2Moonraker` |

Run the executable from the publish directory printed by `dotnet publish`.
The publish directory contains exactly one executable, including Mainsail,
its source/licenses, dependencies, and the .NET/ASP.NET Core runtimes.
Supported OS versions and native OS dependencies still apply.
The Linux targets above use glibc, not Alpine Linux's musl.

The CI workflow builds on native x64 and ARM64 Windows, Linux, and macOS
runners, publishes all six targets, and runs the isolated-host and simulator
tests on each native executable. Runner architecture is checked explicitly;
cross-published artifacts are not mistaken for native execution evidence.
Windows packages use ZIP; Linux/macOS packages use tar.gz to preserve executable
permissions. Build outputs, local SDKs, and development credentials are excluded
from Git. Reference trees and local artifacts are also excluded from application
compilation and publishing.

## Docker targets

The Linux target uses **Debian 13 (trixie-slim)**: glibc compatibility avoids a
separate Alpine/musl build, while the image installs only the necessary native
dependencies and a health-check client. It runs as a non-root user.

The Windows target uses **Windows Server Core LTSC 2025**, supporting the
existing Windows self-contained executable. It requires a Windows container
engine and a compatible host kernel; Linux Docker mode cannot run it.
Both images contain one application executable with the same bundled frontend.

From the repository root in PowerShell:

```powershell
docker build -f containers\Dockerfile.linux -t cc2moonraker:linux .
docker build -f containers\Dockerfile.windows -t cc2moonraker:windows .
```

Run the appropriate image, supplying credentials through environment variables:

```powershell
docker run -d --name cc2moonraker -p 7125:7125 `
  -e Bridge__PrinterHost -e Bridge__AccessCode -e Bridge__ApiKey `
  --mount source=cc2moonraker-data,target=/data cc2moonraker:linux
```

For Windows, use `cc2moonraker:windows` and volume target `C:\data`.
Set the referenced environment variables in your shell first. Use a private
environment file if preferred; never commit access codes or API keys.
Explicit printer addresses support unicast discovery; a configured
`Bridge__SerialNumber` bypasses UDP discovery where container networking blocks it.

The default Docker build compiles from source and needs NuGet access. On a
network where public NuGet TLS is blocked, the Linux Dockerfile has an
equivalent `prebuilt` target:

```powershell
dotnet publish CC2Moonraker.csproj -c Release -r linux-x64 `
  -p:PublishProfile=SelfContained -o artifacts\linux-container
docker build --target prebuilt -f containers\Dockerfile.linux -t cc2moonraker:linux .
```

The offline target copies only that explicit executable, not development
credentials, reference trees, or other artifacts. The source-build target
supports Linux x64 and ARM64; the prebuilt example targets x64.
Windows uses a separate prebuilt Dockerfile because its legacy builder evaluates
preceding stages even when they are unused. Build the shared runtime base first;
this target stops before the SDK/source-build stage and needs no NuGet access:

```powershell
dotnet publish CC2Moonraker.csproj -c Release -r win-x64 `
  -p:PublishProfile=SelfContained -o artifacts\windows-container
docker build --target runtime-base -f containers\Dockerfile.windows -t cc2moonraker:windows-runtime .
docker build -f containers\Dockerfile.windows.prebuilt -t cc2moonraker:windows .
```

## Protocol and source references

Start with the [reference library](docs/references/README.md) and
[protocol distinctions](docs/references/PROTOCOL_NOTES.md).

`docs\references` contains the official SDCP specification checkout, a complete
Moonraker documentation snapshot, relevant Klipper contracts, and a separately
labeled community CC2 protocol compendium. Snapshots retain original licenses,
source revisions, and SHA-256 manifests.

`external` contains pinned, reference-only source submodules for official
OrcaSlicer, ElegooSlicer, the CentauriCarbon2 firmware release, and the
Apache-licensed elegoo-link SDK. They are not application dependencies and are
not built by this solution. Git LFS binaries were not fetched for these source
checkouts. The reference notes inventory OrcaSlicer's actual Moonraker calls
without restricting the intended API to that subset.
Mainsail's source is also pinned under `external\Mainsail`; its unmodified
release and corresponding source archive are bundled separately under `Web`.

## Hosting boundary

"Externally hosted" means outside the printer, not exposed to the public
Internet. The default binding is loopback. Remote API access requires the
configured bridge key or a signed-in browser session. Do not expose plaintext
HTTP or the printer's plaintext MQTT connection to an untrusted network.

Live-device captures belong under the Git-ignored `artifacts` directory.
Do not commit addresses, serial numbers, access codes, tokens, or raw captures.
Do not run filament-consuming commands without the printer owner's explicit
approval.

## Planned implementation

1. Verify the implemented paths against authenticated stock CC2 firmware,
   including file acknowledgments and Canvas mapping.
2. Expand object/command support only where actual printer-side semantics can
   be established.
3. Add host-owned history, queues, webcam integration, richer metadata, and
   additional Moonraker APIs without restricting the architecture to OrcaSlicer.

## License

[The Unlicense](LICENSE). Application source is dedicated to the public domain.
Third-party references and bundled runtime components retain their own licenses
and notices. See [third-party reference notices](THIRD_PARTY_NOTICES.md).
