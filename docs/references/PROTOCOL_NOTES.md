# Protocol distinctions and implementation boundaries

These notes summarize the pinned public sources in
[upstream-sources.json](upstream-sources.json). They do not implement an adapter
or describe credentials/configuration of a particular owner's printer.

## Current implementation boundary

The application now implements CC2 MQTT registration, read-only polling,
correlated command acknowledgments, a Moonraker HTTP/JSON-RPC subset, and an
embedded Mainsail frontend. It is not a complete Moonraker replacement.
The application capability list and README describe what is currently available;
this reference document also inventories future client requirements.

Only exported, understood state is advertised. In particular, CC2's flattened
`gcode_move_inf` cannot supply Klipper's homing origin or G-code coordinate
transform, so it is not advertised as a complete `gcode_move` object. Available
position values are mapped to `toolhead.position`. A firmware variant exposing
the actual coordinate-transform fields can supply `gcode_move` directly.

## CC2 is not the original Centauri Carbon's classic SDCP contract

The official slicer selects `ELEGOO_FDM_CC2` for the Centauri Carbon 2 in
`external\ElegooSlicer\src\slic3r\Utils\Elegoo\ElegooLink.cpp`.
It delegates connection parameters to the official elegoo-link SDK.

The SDK's CC2 implementation uses:

| Concern | Official CC2 SDK contract |
| --- | --- |
| Discovery | UDP port `52700`; JSON request with `id: 0`, `method: 7000`. |
| LAN transport | MQTT; `ElegooCC2MqttProtocol` connects to TCP port `1883`. |
| Registration | `elegoo/<serial>/api_register`; client and request IDs are correlated with `register_response`. |
| Commands | `elegoo/<serial>/<client-id>/api_request`; numeric `method` IDs. |
| Responses/status | Client-specific `api_response` plus shared `api_status`. |
| Attributes/status queries | Methods `1001` and `1002`, respectively. |
| Status events | Method `6000`; sequence/full-refresh handling lives in the CC2 message adapter. |
| Application heartbeat | `type: PING` / `type: PONG`; separate from MQTT keepalive. |

The bundled slicer LAN Device page also uses MQTT-over-WebSocket. See the
community compendium for port `9001` and firmware-specific observations, and
cross-check its claims against the pinned Device page before implementing them.

Classic CBD SDCP v3 instead documents UDP discovery on `3000` using `M99999`,
WebSocket port `3030`, `sdcp/...` topics, and `Cmd` IDs such as `0` and `1`
for refresh requests. The SDK keeps the original CC and CC2 adapters separate.
Do not mix their ports, envelopes, topics, status fields, or command numbers.

## Authoritative source entry points

| Source path | Use |
| --- | --- |
| `external\ElegooSlicer\deps\elegoolink\elegoolink.cmake` | Identifies the SDK dependency and its upstream branch selection. |
| `external\ElegooSlicer\src\slic3r\Utils\Elegoo\ElegooLink.cpp` | Model routing, connection/auth parameter forwarding, and SDK integration. |
| `external\ElegooSlicer\resources\web\elegoolink\lan_service_web\index.html` | Bundled Device-page network behavior; read as source, do not automatically run it against a printer. |
| `external\elegoo-link\src\lan\adapters\elegoo_cc2_adapters.h` | Discovery port and CC2 adapter interfaces. |
| `external\elegoo-link\src\lan\adapters\elegoo_fdm_cc2\elegoo_fdm_cc2_discovery_strategy.cpp` | Discovery payload and response/auth/network-mode interpretation. |
| `external\elegoo-link\src\lan\adapters\elegoo_fdm_cc2\elegoo_fdm_cc2_protocol.cpp` | MQTT transport, credentials selection, topics, registration, and heartbeat. |
| `external\elegoo-link\src\lan\adapters\elegoo_fdm_cc2\elegoo_fdm_cc2_message_adapter.cpp` | Command mapping, capabilities, status normalization, and sequence handling. |
| `external\elegoo-link\src\lan\adapters\elegoo_fdm_cc2\elegoo_fdm_cc2_http_transfer.cpp` | File transfer behavior; distinguish SDK expectations from stock-firmware support. |
| `external\elegoo-link\src\lan\adapters\generic_moonraker` | How Elegoo's client consumes Moonraker; useful corroboration, not this project's implementation. |

## Firmware and Canvas

The official firmware release has C++ printer/application logic and MCU source.
Its `elegoo\webhooks.cpp` creates an `AF_UNIX` socket using the configured
`apiserver` path and registers endpoints such as `objects/list`,
`objects/query`, `objects/subscribe`, and `gcode/script`.

That is an internal IPC boundary. It does not establish that an external host
can connect directly to Klipper webhooks over the LAN, nor that the published
tree contains every network-facing process in a stock firmware image.

Useful firmware entry points include:

- `external\CentauriCarbon2\elegoo\webhooks.cpp`
- `external\CentauriCarbon2\elegoo\extras\print_stats.cpp`
- `external\CentauriCarbon2\elegoo\extras\gcode_move.cpp`
- `external\CentauriCarbon2\elegoo\extras\virtual_sdcard.cpp`
- `external\CentauriCarbon2\elegoo\extras\canvas_dev.cpp`

Canvas and internal safety/status fields must be distinguished from the subset
actually exported by the LAN middleware. Do not invent missing telemetry or
assume internal field names appear unchanged in MQTT.

## Moonraker-facing boundary

Moonraker's HTTP API generally wraps successful responses in `result`.
Its primary `/websocket` carries JSON-RPC 2.0, including correlated request IDs
and asynchronous notifications. File transfer has HTTP-specific behavior.
Matching JSON-RPC syntax alone is not Moonraker compatibility.

Klipper documentation supplies the object semantics behind Moonraker, while the
CC2 SDK supplies the printer-facing contract. The bridge must explicitly map
units, enums, capabilities, state transitions, subscriptions, and errors.
Unsupported Moonraker features must not receive fabricated success responses.

## OrcaSlicer is the first client, not the API boundary

The pinned OrcaSlicer source has a native `htMoonraker` print-host option and a
registered `MoonrakerPrinterAgent`. Both use the configured host URL. They do
not require the API service to be physically installed on the printer.

Important client contracts found in that source are:

| Area | Requests | Compatibility requirement |
| --- | --- | --- |
| Connection | `GET /server/info` | A Moonraker-shaped `result` with meaningful `klippy_state`; the REST connection check requires this field but does not require `ready`. |
| Storage | `GET /server/files/roots`; `GET /server/files/directory?path=gcodes` | Writable-root permissions and directory `disk_usage.free`, with correct JSON envelopes. |
| Upload | `POST /server/files/upload` | Multipart `file`, `root`, `print`, and optional `plateindex`; the upload response is a bare object with top-level `item.path`, `print_started`, and `print_queued`. |
| Print/control | `POST /printer/print/start`; `POST /printer/gcode/script` | Real operation/acknowledgment semantics. The native agent also starts files through `SDCARD_PRINT_FILE` and sends G-code such as `PAUSE`, `RESUME`, and `CANCEL_PRINT`. |
| State | `GET /printer/objects/list`; `GET /printer/objects/query` | Correct object discovery and `result.status` for `print_stats`, `virtual_sdcard`, heaters, fans, toolhead, and other available objects. |
| Events | `/websocket`; `server.connection.identify`; `printer.objects.subscribe` | JSON-RPC request IDs, initial subscription state, status deltas, and Klippy lifecycle notifications. |
| Optional filament inventory | `GET /server/database/item?namespace=lane_data`; queries for `mmu` or `box` | Firmware-/integration-dependent data; a potential Canvas interoperability surface, not evidence that Happy Hare or CFS is installed. |
| Embedded WebUI | `print_host_webui`, falling back to `print_host` | A browser frontend is separate from the Moonraker API. A full Device-tab experience may need a compatible frontend such as Mainsail or Fluidd. |

The REST uploader skips its fallback print-start request when `print_started`
or `print_queued` is true. Incorrect flags can cause duplicate starts or suppress
the only start request. The native agent's upload-only path instead sends
`print=false` and may start the resulting file through the G-code endpoint.
Both paths matter; three superficially matching endpoints are not complete
OrcaSlicer interoperability.

These findings are from the recorded current-main snapshot, not a certification
of every released OrcaSlicer version. The upstream client tests supply useful
behavior references, but no third-party implementation is copied into this
application.

The target remains the broader Moonraker contract. File metadata, authorization,
database, history, queues, and other host-owned services can be added without
requiring equivalent printer-side services. Printer state and hardware commands
need accurate CC2 mappings. A general G-code endpoint cannot be assumed merely
because CC2's internal firmware has a G-code engine.

The pinned CC2 SDK's command table comments out several control/file mappings.
This neither proves that the firmware lacks those operations nor establishes
that the SDK implements them. Cross-check the bundled slicer Device page and
community observations, then verify supported operations on the targeted
firmware before exposing them as successful Moonraker operations.

## Evidence still required during implementation

Verify authentication/network mode, stock-versus-community firmware behavior,
the actual field/unit mapping, status-sequence recovery, file metadata and
acknowledgments, and Canvas slot/safety semantics against the targeted firmware.
Community observations are leads, not universal guarantees.

Use read-only discovery and telemetry first. Do not run source examples that
start prints, load/extrude filament, or change hardware settings as an automatic
part of documentation research. Filament-consuming operations require explicit
approval from the printer owner.
