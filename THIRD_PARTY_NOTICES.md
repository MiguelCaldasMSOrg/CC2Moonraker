# Third-party reference notices

The root Unlicense applies to original CC2Moonraker application code and
original project documentation. It does **not** relicense third-party content.
The reference collection is kept separate from application build/publish
inputs and is not a linked dependency of the executable.

| Reference | Upstream license | Original notice |
| --- | --- | --- |
| OrcaSlicer source submodule | GNU AGPL v3 | `external\OrcaSlicer\LICENSE.txt` |
| ElegooSlicer source submodule | GNU AGPL v3 | `external\ElegooSlicer\LICENSE.txt` |
| CentauriCarbon2 firmware source submodule | GNU GPL v3 | `external\CentauriCarbon2\LICENSE` |
| elegoo-link SDK source submodule | Apache License 2.0 | `external\elegoo-link\LICENSE` |
| Moonraker documentation snapshot | GNU GPL v3 | `docs\references\moonraker\upstream\LICENSE` |
| Klipper documentation snapshot | GNU GPL v3 | `docs\references\klipper\upstream\COPYING` |
| Community CC2 protocol document | MIT | `docs\references\cc2-community\upstream\LICENSE` |
| CBD SDCP v3 specification submodule | No explicit license found upstream | Kept as an upstream Git reference, not relicensed or vendored into application source. |

Original upstream license files and notices are retained without modification.
Submodules pin public upstream commits; the parent repository records Git links,
not a relicensed copy of their implementation.

Consult the upstream licenses before incorporating any implementation code.
In particular, do not assume that copying GPL/AGPL code into an Unlicensed
application is permitted without additional obligations. Protocol study and
an independently authored implementation must remain distinct from copying
third-party implementation code.

The self-contained application bundles Microsoft .NET / ASP.NET Core
components, which retain their own licenses and notices.
