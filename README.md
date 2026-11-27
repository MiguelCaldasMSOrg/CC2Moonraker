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

This repository is the development foundation, **not a working printer bridge
yet**. It contains a runnable ASP.NET Core host, self-contained publishing, and
cross-platform CI. There are no third-party application packages.

Printer discovery and communication, printer state mapping, Moonraker HTTP and
WebSocket compatibility, and file/print-job control are not implemented.
No requests are sent to a printer.

| Endpoint | Purpose |
| --- | --- |
| `GET /` | Project identity; explicitly reports `bridgeImplemented: false`. |
| `GET /healthz` | Web-host liveness only, not printer connectivity or readiness. |

## Development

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
The single-file executable bundles the .NET and ASP.NET Core runtimes; the
target machine does not need .NET installed. Configuration files remain beside
the executable. Supported OS versions and native OS dependencies still apply.
The Linux targets above use glibc, not Alpine Linux's musl.

The CI workflow builds on Windows, Linux, and macOS, publishes all six targets,
and smoke-tests each runner's native executable. ARM64/x64 cross-published
artifacts that do not match a runner are built but not executed there.
Windows packages use ZIP; Linux/macOS packages use tar.gz to preserve executable
permissions. Build outputs, local SDKs, and development credentials are excluded
from Git. Reference trees and local artifacts are also excluded from application
compilation and publishing.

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

## Hosting boundary

"Externally hosted" means outside the printer, not exposed to the public
Internet. The scaffold binds to loopback and has no authentication.
Do not expose it to an untrusted network. Authentication, TLS/reverse-proxy
deployment, and safe printer-command handling must be addressed as the bridge
is implemented.

Live-device captures belong under the Git-ignored `artifacts` directory.
Do not commit addresses, serial numbers, access codes, tokens, or raw captures.
Do not run filament-consuming commands without the printer owner's explicit
approval.

## Planned implementation

1. Verify CC2's actual LAN protocol and implement discovery, connection
   lifecycle, and reconnect behavior.
2. Map printer telemetry and capabilities to Moonraker's object model.
3. Implement the supported Moonraker HTTP and WebSocket/JSON-RPC surface.
4. Add file/job operations and protocol-focused tests, with explicit errors for
   unsupported operations.

## License

[The Unlicense](LICENSE). Application source is dedicated to the public domain.
Third-party references and bundled runtime components retain their own licenses
and notices. See [third-party reference notices](THIRD_PARTY_NOTICES.md).
