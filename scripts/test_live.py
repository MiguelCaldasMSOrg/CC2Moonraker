"""Explicit, opt-in CC2 hardware checks. Credentials are never printed."""

import argparse
import hashlib
import json
import os
import pathlib
import random
import secrets
import socket
import struct
import subprocess
import time
import urllib.error
import urllib.parse
import urllib.request

from test_integration import WebSocket, free_port, mqtt_packet, mqtt_read, mqtt_string


class Cc2Client:
    def __init__(self, host, access_code, timeout=10):
        self.connection = None
        self.client_id = f"1_PC_{random.randrange(1000, 10000)}"
        self.request_id = 0
        self.last_ping = time.monotonic()
        self.captures = []
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as discovery:
            discovery.settimeout(timeout)
            discovery.sendto(b'{"id":0,"method":7000}', (host, 52700))
            while True:
                response, sender = discovery.recvfrom(65536)
                if sender[0] == socket.gethostbyname(host):
                    break
        self.discovery = json.loads(response)["result"]
        if self.discovery.get("lan_status") != 1:
            raise RuntimeError("The printer must be in LAN-only mode.")
        self.serial = self.discovery["sn"]
        try:
            self.connection = socket.create_connection((host, 1883), timeout=timeout)
            self.connection.settimeout(timeout)
            connect = mqtt_string("MQTT") + bytes([4, 0xC2, 0, 30])
            connect += mqtt_string(self.client_id) + mqtt_string("elegoo") + mqtt_string(access_code)
            self.connection.sendall(mqtt_packet(0x10, connect))
            kind, payload = mqtt_read(self.connection)
            if kind != 0x20 or payload != b"\x00\x00":
                raise RuntimeError("The printer rejected MQTT authentication.")
            topics = [
                f"elegoo/{self.serial}/{self.client_id}/api_response",
                f"elegoo/{self.serial}/api_status",
                f"elegoo/{self.serial}/{self.client_id}_req/register_response",
            ]
            subscription = b"\x00\x01" + b"".join(mqtt_string(topic) + b"\x00" for topic in topics)
            self.connection.sendall(mqtt_packet(0x82, subscription))
            kind, payload = mqtt_read(self.connection)
            if kind != 0x90 or payload[:2] != b"\x00\x01" or any(code >= 128 for code in payload[2:]):
                raise RuntimeError("The printer rejected MQTT subscriptions.")
            self.publish(f"elegoo/{self.serial}/api_register",
                         {"client_id": self.client_id, "request_id": self.client_id + "_req"})
            while True:
                topic, registration = self.receive()
                if topic.endswith("/register_response"):
                    break
            if registration.get("client_id") != self.client_id or registration.get("error") != "ok":
                raise RuntimeError("The printer rejected client registration.")
            self.ping()
        except BaseException:
            self.close()
            raise

    def publish(self, topic, value):
        self.connection.sendall(mqtt_packet(0x30, mqtt_string(topic) + json.dumps(value).encode()))

    def receive(self):
        while True:
            kind, payload = mqtt_read(self.connection)
            if kind >> 4 != 3:
                continue
            length = struct.unpack("!H", payload[:2])[0]
            topic = payload[2:2 + length].decode()
            offset = 2 + length
            qos = (kind >> 1) & 3
            if qos:
                packet_id = payload[offset:offset + 2]
                offset += 2
                if qos != 1:
                    raise RuntimeError("Unsupported MQTT delivery mode.")
                self.connection.sendall(mqtt_packet(0x40, packet_id))
            return topic, json.loads(payload[offset:])

    def ping(self):
        self.publish(f"elegoo/{self.serial}/{self.client_id}/api_request", {"type": "PING"})
        self.last_ping = time.monotonic()

    def request(self, method, parameters=None):
        if time.monotonic() - self.last_ping >= 10:
            self.ping()
        self.request_id += 1
        self.publish(f"elegoo/{self.serial}/{self.client_id}/api_request",
                     {"id": self.request_id, "method": method, "params": parameters or {}})
        deadline = time.monotonic() + self.connection.gettimeout()
        while time.monotonic() < deadline:
            _, message = self.receive()
            if message.get("id") != self.request_id or message.get("method") != method:
                continue
            result = message.get("result")
            self.captures.append({"method": method, "params": parameters or {}, "result": result})
            if not isinstance(result, dict) or result.get("error_code") != 0:
                code = result.get("error_code") if isinstance(result, dict) else "missing"
                raise RuntimeError(f"CC2 method {method} failed with error code {code}; it was not retried.")
            return result
        raise TimeoutError(f"CC2 method {method} was not acknowledged; it was not retried.")

    def close(self):
        if self.connection is not None:
            try:
                self.connection.sendall(mqtt_packet(0xE0))
            except OSError:
                pass
            self.connection.close()
            self.connection = None


class LiveBridge:
    def __init__(self, executable, client, host, access_code, directory, slot_map=None):
        self.api_key = secrets.token_hex(32)
        self.port = free_port()
        self.base = f"http://127.0.0.1:{self.port}"
        self.directory = directory / ("bridge-" + secrets.token_hex(4))
        self.directory.mkdir()
        self.log = (self.directory / "bridge.log").open("wb")
        environment = {key: value for key, value in os.environ.items() if not key.upper().startswith("BRIDGE__")}
        environment.update({
            "Bridge__PrinterHost": host, "Bridge__SerialNumber": client.serial,
            "Bridge__AccessCode": access_code, "Bridge__ApiKey": self.api_key,
            "Bridge__DataDirectory": str(self.directory / "data"),
            "Logging__LogLevel__Default": "Warning",
        })
        for index, slot in enumerate(slot_map or []):
            for key, value in slot.items():
                environment[f"Bridge__SlotMap__{index}__{key}"] = str(value)
        self.process = subprocess.Popen([str(executable.resolve()), "--urls", self.base],
                                        cwd=self.directory, env=environment,
                                        stdout=self.log, stderr=subprocess.STDOUT)
        try:
            self.wait(lambda: self.get("/bridge/status")["printer_connected"], timeout=30)
        except BaseException:
            self.close()
            raise

    def request(self, path, method="GET", body=None, content_type="application/json"):
        headers = {"X-Api-Key": self.api_key}
        if body is not None:
            if not isinstance(body, bytes):
                body = json.dumps(body).encode()
            headers["Content-Type"] = content_type
        request = urllib.request.Request(self.base + path, body, headers, method=method)
        try:
            response = urllib.request.urlopen(request, timeout=90)
        except urllib.error.HTTPError as error:
            response = error
        with response:
            data = response.read()
            value = json.loads(data) if response.headers.get_content_type() == "application/json" else data
            return response.status, value

    def get(self, path):
        status, body = self.request(path)
        if status != 200:
            raise RuntimeError(f"Bridge GET {path} failed with HTTP {status}: {body}")
        return body["result"]

    def script(self, script):
        status, body = self.request("/printer/gcode/script", "POST", {"script": script})
        if status != 200:
            raise RuntimeError(f"Bridge command failed with HTTP {status}: {body}")
        return body

    def upload(self, filename, data):
        boundary = "cc2moonraker-live-" + secrets.token_hex(8)
        body = bytearray()
        for key, value in {"root": "gcodes", "print": "false"}.items():
            body.extend((f'--{boundary}\r\nContent-Disposition: form-data; name="{key}"\r\n\r\n'
                         f"{value}\r\n").encode())
        body.extend((f'--{boundary}\r\nContent-Disposition: form-data; name="file"; filename="{filename}"\r\n'
                     "Content-Type: application/octet-stream\r\n\r\n").encode())
        body.extend(data)
        body.extend(f"\r\n--{boundary}--\r\n".encode())
        status, result = self.request("/server/files/upload", "POST", bytes(body),
                                      "multipart/form-data; boundary=" + boundary)
        if status != 201:
            raise RuntimeError(f"Bridge upload failed with HTTP {status}: {result}")
        if result.get("print_started") is not False or result.get("print_queued") is not False:
            raise AssertionError("Upload-only returned incorrect print flags.")
        return result

    def wait(self, predicate, timeout=15):
        deadline = time.monotonic() + timeout
        failure = None
        while time.monotonic() < deadline:
            if self.process.poll() is not None:
                raise RuntimeError(f"The temporary bridge exited with code {self.process.returncode}.")
            try:
                if predicate():
                    return
            except (urllib.error.URLError, ConnectionError) as error:
                failure = str(error)
            time.sleep(0.5)
        raise TimeoutError(f"Hardware condition was not observed within {timeout}s. {failure or ''}")

    def close(self):
        if self.process.poll() is None:
            self.process.terminate()
            try:
                self.process.wait(timeout=10)
            except subprocess.TimeoutExpired:
                self.process.kill()
                self.process.wait()
        self.log.close()


def verify_files(client, bridge, host, access_code):
    filename = "cc2moonraker-hardware-" + secrets.token_hex(4) + ".gcode"
    data = b"; CC2Moonraker upload validation; no extrusion instructions\n" * 6000
    data += b"G90\nM104 S0\nM140 S0\nM107\n"
    try:
        for content in (data, data + b"; replacement copy\n"):
            result = bridge.upload(filename, content)
            assert result["item"]["path"] == filename
            assert result["item"]["size"] == len(content)
            listing = client.request(1044, {"storage_media": "local", "path": "/"})["file_list"]
            remote = next((item for item in listing if item["filename"] == filename), None)
            if remote is None or remote["size"] != len(content):
                raise AssertionError("The acknowledged upload was not present at the expected size on the printer.")
            details = client.request(1046, {"storage_media": "local", "filename": filename})
            assert details["size"] == len(content)
            query = urllib.parse.urlencode({"X-Token": access_code, "file_name": filename})
            request = urllib.request.Request(f"http://{host}/download?{query}", headers={"X-Token": access_code})
            with urllib.request.urlopen(request, timeout=20) as response:
                downloaded = response.read(len(content) + 1)
            if downloaded != content:
                raise AssertionError("The printer download did not match the uploaded bytes.")
            assert bridge.request("/server/files/gcodes/" + filename)[1] == content
            print(json.dumps({"check": "file-transfer-readback", "bytes": len(content),
                              "sha256": hashlib.sha256(downloaded).hexdigest()}))
        assert client.request(1002)["machine_status"]["status"] == 1, "Upload-only must leave the printer idle."
    finally:
        listing = client.request(1044, {"storage_media": "local", "path": "/"})["file_list"]
        if any(item["filename"] == filename for item in listing):
            client.request(1047, {"storage_media": "local", "file_path": [filename]})
            remaining = client.request(1044, {"storage_media": "local", "path": "/"})["file_list"]
            if any(item["filename"] == filename for item in remaining):
                raise AssertionError("The hardware-test file was not deleted from printer storage.")
        bridge.request("/server/files/gcodes/" + filename, "DELETE")


def verify_controls(client, bridge):
    initial = client.request(1002)
    if initial["machine_status"]["status"] != 1:
        raise RuntimeError("Control checks require an idle printer.")
    original_targets = {heater: initial[heater]["target"] for heater in ("extruder", "heater_bed")}
    original_fans = {name: initial["fans"][name]["speed"] for name in ("fan", "aux_fan", "box_fan")}
    monitor = WebSocket(bridge.port, key=bridge.api_key)
    try:
        monitor.call("printer.objects.subscribe", {"objects": {"extruder": ["target"], "fan": ["speed"]}})
        bridge.script("M104 S40\nM140 S35")
        bridge.wait(lambda: client.request(1002)["extruder"]["target"] == 40)
        bridge.wait(lambda: client.request(1002)["heater_bed"]["target"] == 35)
        bridge.wait(lambda: client.request(1002)["extruder"]["temperature"] >= 38, timeout=90)
        bridge.wait(lambda: client.request(1002)["heater_bed"]["temperature"] >= 33, timeout=120)
        print(json.dumps({"check": "heater-targets-and-physical-warmup", "extruder": 40, "bed": 35}))
        bridge.script("M106 S64")
        bridge.wait(lambda: client.request(1002)["fans"]["fan"]["speed"] > 0)
        raw_speed = client.request(1002)["fans"]["fan"]["speed"]
        mapped_speed = bridge.get("/printer/objects/query?fan")["status"]["fan"]["speed"]
        print(json.dumps({"check": "fan-feedback", "raw_speed": raw_speed, "moonraker_speed": mapped_speed}))
        if abs(mapped_speed - 64 / 255) > 0.01:
            raise AssertionError("Moonraker fan speed does not match the commanded normalized PWM.")
        bridge.script("M107")
        bridge.wait(lambda: client.request(1002)["fans"]["fan"]["speed"] == 0)
        for fan in ("aux_fan", "box_fan"):
            bridge.script(f"SET_FAN_SPEED FAN={fan} SPEED=0.2")
            bridge.wait(lambda: client.request(1002)["fans"][fan]["speed"] > 0)
            bridge.script(f"SET_FAN_SPEED FAN={fan} SPEED=0")
        notifications = []
        for _ in range(30):
            message = monitor.receive()
            if message.get("method") == "notify_status_update":
                notifications.append(message)
                if any(item["params"][0].get("extruder", {}).get("target") == 40 for item in notifications):
                    break
        if not notifications:
            raise AssertionError("No live WebSocket status notification was received.")
        print(json.dumps({"check": "live-websocket-updates", "notifications": len(notifications)}))
    finally:
        monitor.close()
        client.request(1028, original_targets)
        client.request(1030, original_fans)
        bridge.wait(lambda: all(client.request(1002)[heater]["target"] == target
                                for heater, target in original_targets.items()))


def verify_position(client, bridge):
    status = client.request(1002)
    raw = status.get("gcode_move_inf", status.get("gcode_move", {}))
    expected = [raw.get(axis) for axis in ("x", "y", "z")]
    expected.append(raw.get("e", raw.get("extruder")))
    if any(value is None for value in expected):
        raise AssertionError("The firmware did not export complete position telemetry.")
    bridge.wait(lambda: bridge.get("/printer/objects/query?toolhead")["status"]["toolhead"].get("position") == expected)
    print(json.dumps({"check": "actual-position-mapping", "position": expected}))


def verify_motion(client, bridge):
    initial = client.request(1002)
    if initial["machine_status"]["status"] != 1:
        raise RuntimeError("Homing checks require an idle printer and a clear build plate.")
    try:
        acknowledgment_error = None
        try:
            bridge.script("G28")
        except RuntimeError as error:
            acknowledgment_error = error
        bridge.wait(lambda: client.request(1002).get("tool_head", {}).get("homed_axes") == "xyz", timeout=180)
        verify_position(client, bridge)
        if acknowledgment_error is not None:
            raise acknowledgment_error
        print(json.dumps({"check": "physical-homing", "homed_axes": "xyz"}))
    finally:
        client.request(1028, {"extruder": initial["extruder"]["target"]})


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--printer-host", required=True)
    parser.add_argument("--access-code-file", required=True, type=pathlib.Path)
    parser.add_argument("--output", required=True, type=pathlib.Path,
                        help="Private local diagnostics file; never commit hardware captures.")
    parser.add_argument("--executable", type=pathlib.Path, help="Self-contained bridge executable to exercise.")
    parser.add_argument("--files", action="store_true", help="Upload, read back, replace, and delete a test file.")
    parser.add_argument("--controls", action="store_true", help="Warm heaters moderately and exercise fans; restore settings.")
    parser.add_argument("--motion", action="store_true", help="Home XYZ. Requires a clear build plate; firmware may warm the nozzle.")
    arguments = parser.parse_args()
    if any((arguments.files, arguments.controls, arguments.motion)) and arguments.executable is None:
        parser.error("Active checks require --executable.")
    access_code = arguments.access_code_file.read_text(encoding="utf-8-sig").strip()
    if not access_code or any(ord(character) < 32 for character in access_code):
        raise ValueError("The credential file must contain one nonempty access-code line.")
    client = None
    bridge = None
    try:
        client = Cc2Client(arguments.printer_host, access_code)
        attributes = client.request(1001)
        status = client.request(1002)
        canvas = client.request(2005)
        files = client.request(1044, {"storage_media": "local", "path": "/"})
        print(json.dumps({
            "lan_only": client.discovery["lan_status"] == 1,
            "firmware": attributes.get("software_version", {}).get("ota_version"),
            "machine_status": status.get("machine_status"),
            "extruder": status.get("extruder"),
            "heater_bed": status.get("heater_bed"),
            "fans": status.get("fans"),
            "toolhead": status.get("toolhead", status.get("tool_head")),
            "gcode_move_inf": status.get("gcode_move_inf"),
            "canvas_count": len(canvas.get("canvas_info", {}).get("canvas_list", [])),
            "file_response_fields": list(files),
            "file_count": len(files.get("file_list", [])),
        }, indent=2))
        if arguments.executable is not None:
            arguments.output.parent.mkdir(parents=True, exist_ok=True)
            bridge = LiveBridge(arguments.executable, client, arguments.printer_host, access_code,
                                arguments.output.parent)
            verify_position(client, bridge)
            if arguments.files:
                verify_files(client, bridge, arguments.printer_host, access_code)
            if arguments.controls:
                verify_controls(client, bridge)
            if arguments.motion:
                verify_motion(client, bridge)
    except Exception as error:
        print(str(error).replace(access_code, "[REDACTED]"))
        raise SystemExit(1) from None
    finally:
        if bridge is not None:
            bridge.close()
        if client is not None:
            arguments.output.parent.mkdir(parents=True, exist_ok=True)
            arguments.output.write_text(json.dumps(client.captures, indent=2), encoding="utf-8")
            client.close()


if __name__ == "__main__":
    main()
