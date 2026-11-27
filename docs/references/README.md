# Reference library

This collection was assembled on **2026-11-27**. Sources are pinned to full Git
commit IDs, not floating branches. It is a foundational development set, not a
claim that every undocumented stock-firmware behavior is known.

## Start here

1. Read [protocol distinctions](PROTOCOL_NOTES.md).
2. Use the official CC2 SDK and slicer source to establish the printer-facing
   contract.
3. Use Moonraker's public API and Klipper status references to define the
   client-facing contract.
4. Read OrcaSlicer's native Moonraker client as the first interoperability target,
   not as the definition of the entire API.
5. Check the community CC2 compendium for firmware-dependent observations,
   then verify those observations against official code and authorized devices.

## Sources

| Area | Local location | Authority and scope |
| --- | --- | --- |
| Mainsail frontend | `external\Mainsail` | Official GPL v3 frontend source, pinned to the embedded v2.19.0 release. The unmodified web release and corresponding source ZIP are embedded under `Web`, not deployed as loose files. |
| OrcaSlicer client | `external\OrcaSlicer` | Official initial acceptance client: native Moonraker print-host and printer-agent implementations, HTTP/WebSocket calls, and mock-server tests. AGPL v3. |
| CC2 network SDK | `external\elegoo-link` | Official Elegoo SDK: discovery, MQTT, registration, heartbeat, command mapping, HTTP transfer, and status normalization. Apache-2.0. |
| Slicer usage | `external\ElegooSlicer` | Official ElegooSlicer source, including its SDK integration and bundled LAN Device page. AGPL v3. |
| Printer firmware | `external\CentauriCarbon2` | Complete published official firmware release tree: application, MCU, internal webhooks, Canvas, and printer-state logic. GPL v3. This is not a guarantee that every stock-image binary is published. |
| Classic SDCP v3 | `sdcp\upstream` | Official CBD English and Chinese specifications in a pinned submodule. No explicit upstream license was found, so the public parent records the upstream reference rather than vendoring/relicensing its text. |
| Moonraker | `moonraker\upstream` | Complete official `docs` tree plus README, license, and MkDocs configuration: 41 files. GPL v3. |
| Klipper | `klipper\upstream` | API server, status objects, G-code, configuration, templates, architecture, overview, and protocol background: 11 files. GPL v3. |
| CC2 community research | `cc2-community\upstream` | `CC2_PROTOCOL.md` and its MIT license: 2 files. Secondary evidence; distinguishes stock and OpenCentauri behavior. |

[upstream-sources.json](upstream-sources.json) records all revisions and locations.
Each copied snapshot has a `snapshot.json` with the source revision, selection,
original file paths, and SHA-256 hashes. Original bytes are preserved rather
than rewritten to match this project's formatting.

## Moonraker reading order

- [API introduction](moonraker/upstream/docs/external_api/introduction.md):
  HTTP envelopes, JSON-RPC, WebSocket setup, transport differences.
- [Server API](moonraker/upstream/docs/external_api/server.md) and
  [printer API](moonraker/upstream/docs/external_api/printer.md):
  discovery/capabilities, object queries/subscriptions, G-code and job operations.
- [Notifications](moonraker/upstream/docs/external_api/jsonrpc_notifications.md):
  asynchronous state changes and client events.
- [File manager](moonraker/upstream/docs/external_api/file_manager.md),
  [authorization](moonraker/upstream/docs/external_api/authorization.md), and
  [webcams](moonraker/upstream/docs/external_api/webcams.md):
  file lifecycle, access controls, and camera integration.
- [Printer objects](moonraker/upstream/docs/printer_objects.md),
  [configuration](moonraker/upstream/docs/configuration.md), and
  [API changes](moonraker/upstream/docs/api_changes.md):
  data shapes, component configuration, and compatibility history.

The complete external API set is included, including components that the initial
OrcaSlicer client does not use. Inclusion is not a current compatibility claim.

## OrcaSlicer reading order

- `external\OrcaSlicer\src\slic3r\Utils\PrintHost.cpp`: native Moonraker host
  selection and independent WebUI URL configuration.
- `external\OrcaSlicer\src\slic3r\Utils\Moonraker.cpp` and `.hpp`: connection
  checking, upload/storage behavior, print-start fallback, and API-key handling.
- `external\OrcaSlicer\src\slic3r\Utils\MoonrakerPrinterAgent.cpp` and `.hpp`:
  object queries, G-code commands, upload/print control, WebSocket
  identification/subscriptions, status notifications, and optional filament data.
- `external\OrcaSlicer\src\slic3r\Utils\NetworkAgentFactory.cpp`: built-in
  Moonraker printer-agent registration.
- `external\OrcaSlicer\tests\slic3rutils\test_moonraker_printer_agent.cpp` and
  `test_moonraker_filament_sources.cpp`: mock-server and client-behavior references.

The inspected source is a pinned current `main` snapshot. Establish a specific
released/installed OrcaSlicer version when validating interoperability; do not
assume every release has precisely the same client paths.

## Klipper reading order

- [API server](klipper/upstream/docs/API_Server.md): Klipper's internal socket
  protocol, not a replacement for Moonraker's external API.
- [Status reference](klipper/upstream/docs/Status_Reference.md): object names,
  fields, and semantics.
- [G-code reference](klipper/upstream/docs/G-Codes.md) and
  [configuration reference](klipper/upstream/docs/Config_Reference.md):
  command and object context.
- [Code overview](klipper/upstream/docs/Code_Overview.md): architecture context.
  [MCU protocol](klipper/upstream/docs/Protocol.md) is background only; this
  project does not need to implement Klipper's MCU transport.

The Klipper selection is intentionally curated. For links to documents outside
that selection, use the pinned upstream repository recorded in the manifest.

## Maintaining the collection

Initialize source references with `git submodule update --init --recursive`.
Review source/license changes before advancing pins, then update the manifests
and notes in the same change. Do not automatically track upstream branch tips.

ElegooSlicer's dependency declaration follows the SDK's `origin/main`; this
collection pins both repositories explicitly so research is reproducible.

Raw live-device observations belong in Git-ignored `artifacts`, not here.
Never publish device identifiers, access codes, or captures as part of a
reference update. See [third-party notices](../../THIRD_PARTY_NOTICES.md).
