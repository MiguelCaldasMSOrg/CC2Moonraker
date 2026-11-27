"""Simulator-only integration tests. Never connects to a physical printer."""

import argparse
import base64
import hashlib
import http.server
import io
import json
import os
import pathlib
import re
import shutil
import socket
import socketserver
import struct
import subprocess
import tempfile
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
import zipfile


KEY = "integration-test-only"
SERIAL = "FAKE_CC2"


def free_port():
    with socket.socket() as connection:
        connection.bind(("127.0.0.1", 0))
        return connection.getsockname()[1]


def exact(connection, count):
    result = bytearray()
    while len(result) < count:
        part = connection.recv(count - len(result))
        if not part:
            raise EOFError("Connection closed.")
        result.extend(part)
    return bytes(result)


def mqtt_packet(kind, payload=b""):
    remaining = len(payload)
    length = bytearray()
    while True:
        digit = remaining % 128
        remaining //= 128
        length.append(digit | (128 if remaining else 0))
        if not remaining:
            return bytes([kind]) + length + payload


def mqtt_read(connection):
    kind = exact(connection, 1)[0]
    length, multiplier = 0, 1
    for _ in range(4):
        digit = exact(connection, 1)[0]
        length += (digit & 127) * multiplier
        if digit < 128:
            if length > 1024 * 1024:
                raise ValueError("MQTT test payload too large.")
            return kind, exact(connection, length)
        multiplier *= 128
    raise ValueError("Invalid MQTT remaining length.")


def mqtt_string(text):
    encoded = text.encode()
    return struct.pack("!H", len(encoded)) + encoded


class FakePrinter:
    def __init__(self):
        self.lock = threading.Lock()
        self.commands = []
        self.files = {}
        self.chunks = 0
        self.reject_upload = False
        self.malformed_upload = False
        self.reject_method = None
        self.skip_method = None
        self.delayed_method = None
        self.status = {
            "error_code": 0,
            "machine_status": {"status": 1, "sub_status": 0, "exception_status": [], "progress": 0},
            "print_status": {"filename": "", "state": "standby", "progress": 0, "print_duration": 0,
                             "total_duration": 0, "current_layer": 0, "total_layer": 0, "filament_used": 0},
            "extruder": {"temperature": 24.5, "target": 0},
            "heater_bed": {"temperature": 23.0, "target": 0},
            "ztemperature_sensor": {"temperature": 25.0},
            "fans": {"fan": {"speed": 128, "rpm": 2000}},
            "toolhead": {"homed_axes": ""},
            "gcode_move_inf": {"x": 1, "y": 2, "z": 3, "e": 4, "speed": 1200, "speed_mode": 1},
        }
        owner = self

        class MqttHandler(socketserver.BaseRequestHandler):
            def handle(self):
                client_id = ""
                send_lock = threading.Lock()

                def send_response(packet):
                    try:
                        with send_lock:
                            self.request.sendall(packet)
                    except OSError:
                        return

                try:
                    while True:
                        kind, payload = mqtt_read(self.request)
                        if kind >> 4 == 1:
                            assert payload[:6] == b"\x00\x04MQTT"
                            assert payload[6] == 4, "The printer requires MQTT 3.1.1."
                            send_response(b"\x20\x02\x00\x00")
                        elif kind >> 4 == 8:
                            packet_id = payload[:2]
                            offset = 2
                            results = bytearray()
                            while offset < len(payload):
                                length = struct.unpack("!H", payload[offset:offset + 2])[0]
                                offset += 2 + length + 1
                                results.append(0)
                            send_response(mqtt_packet(0x90, packet_id + results))
                        elif kind >> 4 == 3:
                            length = struct.unpack("!H", payload[:2])[0]
                            topic = payload[2:2 + length].decode()
                            data = json.loads(payload[2 + length:])
                            if topic.endswith("/api_register"):
                                client_id = data["client_id"]
                                output_topic = f"elegoo/{SERIAL}/{data['request_id']}/register_response"
                                response = {"client_id": client_id, "error": "ok"}
                            elif data.get("type") == "PING":
                                output_topic = f"elegoo/{SERIAL}/{client_id}/api_response"
                                response = {"type": "PONG"}
                            else:
                                method = data["method"]
                                with owner.lock:
                                    owner.commands.append((method, data.get("params", {})))
                                    if owner.skip_method == method:
                                        continue
                                    result = owner.respond(method, data.get("params", {}))
                                output_topic = f"elegoo/{SERIAL}/{client_id}/api_response"
                                response = {"id": data["id"], "method": method, "result": result}
                            packet = mqtt_packet(0x30, mqtt_string(output_topic) + json.dumps(response).encode())
                            if owner.delayed_method is not None and data.get("method") == owner.delayed_method:
                                delayed = threading.Timer(3, send_response, args=(packet,))
                                delayed.daemon = True
                                delayed.start()
                            else:
                                send_response(packet)
                        elif kind >> 4 == 12:
                            send_response(b"\xd0\x00")
                        elif kind >> 4 == 14:
                            return
                except (EOFError, ConnectionError, OSError):
                    return

        class UploadHandler(http.server.BaseHTTPRequestHandler):
            def do_PUT(self):
                assert self.path == "/upload"
                assert self.headers["X-Token"] == "test-access"
                data = self.rfile.read(int(self.headers["Content-Length"]))
                match = re.fullmatch(r"bytes (\d+)-(\d+)/(\d+)", self.headers["Content-Range"])
                assert match, "Missing Content-Range."
                start, end, total = map(int, match.groups())
                assert end - start + 1 == len(data)
                with owner.lock:
                    owner.chunks += 1
                    if owner.reject_upload:
                        result = {"error_code": 9002}
                    else:
                        name = self.headers["X-File-Name"]
                        previous = owner.files.get(name, b"") if start else b""
                        assert len(previous) == start
                        owner.files[name] = previous + data
                        if end + 1 == total:
                            assert hashlib.md5(owner.files[name]).hexdigest() == self.headers["X-File-MD5"]
                        result = {"error_code": 0}
                body = b"invalid json" if owner.malformed_upload else json.dumps(result).encode()
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)

            def log_message(self, *_):
                pass

        class Server(socketserver.ThreadingTCPServer):
            allow_reuse_address = True
            daemon_threads = True

        self.mqtt = Server(("127.0.0.1", 0), MqttHandler)
        self.http = http.server.ThreadingHTTPServer(("127.0.0.1", 0), UploadHandler)
        self.http.daemon_threads = True
        for server in (self.mqtt, self.http):
            threading.Thread(target=server.serve_forever, daemon=True).start()

    def respond(self, method, parameters):
        if method == self.reject_method:
            return {"error_code": 1003}
        if method == 1001:
            return {"error_code": 0, "hostname": "Simulator", "machine_model": "Centauri Carbon 2",
                    "software_version": {"ota_version": "simulator"}}
        if method == 1002:
            return json.loads(json.dumps(self.status))
        if method == 2005:
            return {"error_code": 0, "canvas_info": {"canvas_list": [
                {"canvas_id": 0, "connected": 1, "tray_list": [
                    {"tray_id": slot, "filament_color": "#FFFFFF", "filament_type": "PLA",
                     "status": 1, "min_nozzle_temp": 190} for slot in range(4)
                ]}
            ]}}
        if method in (1020, 1021, 1022, 1023):
            self.status["machine_status"]["status"] = 1 if method == 1022 else 2
            self.status["machine_status"]["sub_status"] = 2502 if method == 1021 else 2075
            self.status["print_status"]["state"] = {1020: "printing", 1021: "paused", 1022: "cancelled", 1023: "printing"}[method]
            if method == 1020:
                assert parameters["filename"] in self.files
                self.status["print_status"]["filename"] = parameters["filename"]
                self.status["print_status"]["uuid"] = str(uuid.uuid4())
            return {"error_code": 0}
        if method == 1028:
            for heater, target in parameters.items():
                self.status[heater]["target"] = target
            return {"error_code": 0}
        if method == 1030:
            for fan, speed in parameters.items():
                self.status["fans"].setdefault(fan, {})["speed"] = speed
            return {"error_code": 0}
        if method == 1026:
            self.status["toolhead"]["homed_axes"] = parameters["homed_axes"]
            return {"error_code": 0}
        return {"error_code": 1001}

    def count(self, method):
        with self.lock:
            return sum(code == method for code, _ in self.commands)

    def close(self):
        for server in (self.mqtt, self.http):
            server.shutdown()
            server.server_close()


class WebSocket:
    def __init__(self, port, key=KEY, cookie=None):
        self.socket = socket.create_connection(("127.0.0.1", port), timeout=5)
        self.socket.settimeout(5)
        nonce = base64.b64encode(os.urandom(16)).decode()
        headers = [
            "GET /websocket HTTP/1.1", f"Host: 127.0.0.1:{port}", "Upgrade: websocket",
            "Connection: Upgrade", f"Sec-WebSocket-Key: {nonce}", "Sec-WebSocket-Version: 13",
        ]
        if key:
            headers.append("X-Api-Key: " + key)
        if cookie:
            headers.append("Cookie: " + cookie)
        self.socket.sendall(("\r\n".join(headers) + "\r\n\r\n").encode())
        response = bytearray()
        while not response.endswith(b"\r\n\r\n"):
            response.extend(exact(self.socket, 1))
        assert response.startswith(b"HTTP/1.1 101"), response.decode()

    def send(self, value, opcode=1):
        payload = value.encode() if isinstance(value, str) else json.dumps(value).encode()
        mask = os.urandom(4)
        length = len(payload)
        header = bytes([0x80 | opcode])
        if length < 126:
            header += bytes([0x80 | length])
        elif length < 65536:
            header += bytes([0xFE]) + struct.pack("!H", length)
        else:
            header += bytes([0xFF]) + struct.pack("!Q", length)
        self.socket.sendall(header + mask + bytes(byte ^ mask[index % 4] for index, byte in enumerate(payload)))

    def receive(self):
        while True:
            kind, size = exact(self.socket, 2)
            opcode, length = kind & 15, size & 127
            if length == 126:
                length = struct.unpack("!H", exact(self.socket, 2))[0]
            elif length == 127:
                length = struct.unpack("!Q", exact(self.socket, 8))[0]
            payload = exact(self.socket, length)
            if opcode == 9:
                self.send(payload.decode(), 10)
            elif opcode == 1:
                return json.loads(payload)
            elif opcode == 8:
                raise EOFError("WebSocket closed.")

    def call(self, method, parameters=None, request_id=1):
        self.send({"jsonrpc": "2.0", "id": request_id, "method": method, "params": parameters or {}})
        for _ in range(100):
            response = self.receive()
            if isinstance(response, dict) and response.get("id") == request_id:
                return response
        raise AssertionError("JSON-RPC response not received.")

    def close(self):
        self.socket.close()


class Application:
    def __init__(self, executable, fake, directory):
        self.port = free_port()
        self.base = f"http://127.0.0.1:{self.port}"
        directory = pathlib.Path(directory)
        binary = directory / pathlib.Path(executable).name
        shutil.copy2(executable, binary)
        binary.chmod(0o755)
        self.log_path = directory / "host.log"
        self.log = self.log_path.open("wb")
        environment = {key: value for key, value in os.environ.items() if not key.upper().startswith("BRIDGE__")}
        environment.update({
            "Bridge__ApiKey": KEY, "Bridge__PrinterHost": "127.0.0.1", "Bridge__SerialNumber": SERIAL,
            "Bridge__AccessCode": "test-access", "Bridge__MqttPort": str(fake.mqtt.server_address[1]),
            "Bridge__PrinterHttpPort": str(fake.http.server_address[1]), "Bridge__PollSeconds": "1",
            "Bridge__RequestTimeoutSeconds": "2", "Bridge__DataDirectory": str(directory / "data"),
            "Bridge__ControlTimeoutSeconds": "5",
            "ASPNETCORE_ENVIRONMENT": "Production",
        })
        self.process = subprocess.Popen([str(binary), "--urls", self.base], cwd=directory, env=environment,
                                        stdout=self.log, stderr=subprocess.STDOUT)
        try:
            self.wait(lambda: self.request("/server/info")[1]["result"]["klippy_state"] == "ready")
        except BaseException:
            self.close()
            raise

    def request(self, path, method="GET", body=None, key=KEY, headers=None):
        data = json.dumps(body).encode() if body is not None else None
        request_headers = {"X-Api-Key": key} if key else {}
        if body is not None:
            request_headers["Content-Type"] = "application/json"
        request_headers.update(headers or {})
        request = urllib.request.Request(self.base + path, data=data, method=method, headers=request_headers)
        try:
            response = urllib.request.urlopen(request, timeout=10)
        except urllib.error.HTTPError as error:
            response = error
        with response:
            content = response.read()
            value = json.loads(content) if response.headers.get_content_type() == "application/json" else content
            return response.status, value, response.headers

    def upload(self, name, data, start=False, checksum=None):
        boundary = "cc2moonraker-integration"
        fields = {"root": "gcodes", "print": str(start).lower()}
        if checksum is not None:
            fields["checksum"] = checksum
        body = b""
        for key, value in fields.items():
            body += (f"--{boundary}\r\nContent-Disposition: form-data; name=\"{key}\"\r\n\r\n{value}\r\n").encode()
        body += (f"--{boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"{name}\"\r\n"
                 "Content-Type: application/octet-stream\r\n\r\n").encode() + data + f"\r\n--{boundary}--\r\n".encode()
        request = urllib.request.Request(self.base + "/server/files/upload", body,
                                        headers={"X-Api-Key": KEY, "Content-Type": "multipart/form-data; boundary=" + boundary})
        try:
            response = urllib.request.urlopen(request, timeout=10)
        except urllib.error.HTTPError as error:
            response = error
        with response:
            return response.status, json.loads(response.read()), response.headers

    def wait(self, predicate, timeout=15):
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            if self.process.poll() is not None:
                raise AssertionError("Bridge exited:\n" + self.log_path.read_text(errors="replace"))
            try:
                if predicate():
                    return
            except (urllib.error.URLError, ConnectionError, KeyError, TimeoutError):
                pass
            time.sleep(0.1)
        raise AssertionError("Bridge condition timed out:\n" + self.log_path.read_text(errors="replace")[-5000:])

    def close(self):
        self.process.terminate()
        try:
            self.process.wait(timeout=10)
        except subprocess.TimeoutExpired:
            self.process.kill()
            self.process.wait()
        self.log.close()


def test(application, fake):
    assert application.request("/server/info", key=None)[0] == 401
    assert application.request("/server/info", headers={"Origin": "https://unrelated.invalid"})[0] == 403
    assert application.request("/healthz", key=None)[0] == 200
    status, body, headers = application.request("/bridge/login", "POST", {"api_key": KEY}, key=None)
    assert status == 200
    cookie = headers["Set-Cookie"].split(";")[0]
    assert "httponly" in headers["Set-Cookie"].lower()
    page = application.request("/", key=None, headers={"Cookie": cookie})[1]
    assert b"Mainsail" in page
    assets = re.findall(r'(?:src|href)="([^"]+)"', page.decode())
    for asset in assets:
        if asset.startswith("/"):
            assert application.request(asset, key=None)[0] == 200, f"Embedded asset not served: {asset}"
    assert b"CC2Moonraker" in application.request("/bridge", key=None)[1]
    source = application.request("/third-party/mainsail-source.zip", key=None)[1]
    with zipfile.ZipFile(io.BytesIO(source)) as archive:
        assert any(name.endswith("/LICENSE") for name in archive.namelist())
    info = application.request("/server/info")[1]["result"]
    assert info["klippy_connected"] is True
    assert info["moonraker_version"].endswith("cc2moonraker")
    query = application.request("/printer/objects/query?extruder=temperature&fan&toolhead")[1]["result"]["status"]
    assert query["extruder"] == {"temperature": 24.5}
    assert abs(query["fan"]["speed"] - 128 / 255) < 0.0001
    assert query["toolhead"]["position"] == [1, 2, 3, 4]
    objects = application.request("/printer/objects/list")[1]["result"]["objects"]
    assert "gcode_move" not in objects, "Unavailable coordinate transforms must not be invented for the frontend."
    with fake.lock:
        original_move = fake.status.pop("gcode_move_inf")
        fake.status["gcode_move"] = {"x": 52.5, "y": 264.0, "z": 384.47, "extruder": 0.0, "speed": 1500}
    try:
        application.wait(lambda: application.request("/printer/objects/query?toolhead")[1]["result"]["status"]
                         ["toolhead"].get("position") == [52.5, 264.0, 384.47, 0.0])
        objects = application.request("/printer/objects/list")[1]["result"]["objects"]
        assert "gcode_move" not in objects, "Flattened CC2 telemetry does not establish a Klipper coordinate transform."
    finally:
        with fake.lock:
            fake.status["gcode_move_inf"] = original_move
            del fake.status["gcode_move"]
    assert application.request("/server/gcode_store?count=invalid")[0] == 400
    application.wait(lambda: "temperature_sensor chamber" in application.request("/server/temperature_store")[1]["result"])
    monitor = application.request("/server/temperature_store")[1]["result"]["temperature_sensor chamber"]
    assert "targets" not in monitor, "A monitor without a heater target must not acquire a fabricated target."
    application.wait(lambda: len(application.request("/server/database/item?namespace=lane_data")[1]["result"]["value"]) == 4)
    lanes = application.request("/server/database/item?namespace=lane_data")[1]["result"]["value"]
    assert lanes["lane0"]["material"] == "PLA"
    assert application.request("/server/database/item", "POST",
                               {"namespace": "mainsail", "key": "view.theme", "value": "dark"})[0] == 200
    assert application.request("/server/database/item?namespace=mainsail&key=view.theme")[1]["result"]["value"] == "dark"
    assert application.request("/server/database/item?namespace=mainsail&key=missing")[0] == 404
    assert application.request("/server/database/item", "POST", {"namespace": "mainsail", "key": "invalid..key", "value": 1})[0] == 400
    assert application.request("/server/files/metadata?filename=..%2Fprivate")[0] == 400
    assert application.request("/server/files/directory?path=config")[0] == 400
    assert application.request("/printer/emergency_stop", "POST")[0] == 501
    before = fake.count(1028)
    assert application.request("/printer/gcode/script", "POST", {"script": "M104 S200\nM112"})[0] == 501
    assert fake.count(1028) == before, "Prevalidation must prevent partial execution."
    assert application.request("/printer/gcode/script", "POST", {"script": "M104 S999"})[0] == 400
    assert application.request("/printer/gcode/script", "POST", {"script": "M104 S36.5"})[0] == 200
    assert fake.count(1028) == before + 1
    socket_client = WebSocket(application.port, cookie=cookie, key=None)
    try:
        assert socket_client.call("server.connection.identify", {"client_name": "mainsail"}, 0)["result"]["connection_id"] > 0
        result = socket_client.call("printer.objects.subscribe", {"objects": {"extruder": ["target"]}}, "subscription")
        assert result["id"] == "subscription"
        assert set(result["result"]["status"]["extruder"]) == {"target"}
        assert socket_client.call("unimplemented.method")["error"]["code"] == -32601
        assert socket_client.call("printer.objects.query", {"objects": {"extruder": "invalid"}})["error"]["code"] == 400
        socket_client.send("{invalid")
        while (response := socket_client.receive()).get("id") is not None or "error" not in response:
            pass
        assert response["error"]["code"] == -32700
        socket_client.send([
            {"jsonrpc": "2.0", "id": 11, "method": "server.info"},
            {"jsonrpc": "2.0", "id": 12, "method": "printer.objects.subscribe", "params": {"objects": {"fan": None}}},
        ])
        while not isinstance(response := socket_client.receive(), list):
            pass
        assert {item["id"] for item in response} == {11, 12}
    finally:
        socket_client.close()
    gcode = b"; simulator-only file\n" * 15000 + b"T0\nG1 X10\n"
    assert application.upload("checksum.gcode", gcode, checksum="0" * 64)[0] == 422
    assert application.request("/server/files/list")[1]["result"] == []
    status, result, headers = application.upload("single.gcode", gcode, checksum=hashlib.sha256(gcode).hexdigest())
    assert status == 201 and "result" not in result
    assert result["item"]["path"] == "single.gcode"
    assert result["print_started"] is False and result["print_queued"] is False
    assert headers["Location"].endswith("single.gcode")
    assert fake.count(1020) == 0, "Upload-only must not start a printer job."
    assert fake.files["single.gcode"] == gcode, "Connected uploads must transfer within Orca's upload phase."
    chunks = fake.chunks
    gcode += b"; file changed\n"
    assert application.upload("single.gcode", gcode)[0] == 201
    assert fake.chunks > chunks and fake.files["single.gcode"] == gcode
    assert application.request("/server/files/gcodes/single.gcode")[1] == gcode
    assert application.request("/server/files/directory?path=gcodes")[1]["result"]["disk_usage"]["free"] > 0
    fake.reject_upload = True
    assert application.upload("failed-transfer.gcode", gcode)[0] == 502
    assert fake.count(1020) == 0, "A failed chunk must never be followed by print-start."
    fake.reject_upload = False
    fake.malformed_upload = True
    assert application.upload("invalid-ack.gcode", gcode)[0] == 502
    assert fake.count(1020) == 0, "An invalid chunk acknowledgment must not be treated as an accepted transfer."
    fake.malformed_upload = False
    chunks = fake.chunks
    assert application.request("/printer/gcode/script", "POST",
                               {"script": 'SDCARD_PRINT_FILE FILENAME="single.gcode"'})[0] == 200
    assert fake.chunks == chunks, "A prepared file must not be transferred again during print-start."
    assert fake.files["single.gcode"] == gcode
    assert fake.count(1020) == 1
    application.wait(lambda: application.request("/printer/objects/query?print_stats")[1]["result"]["status"]["print_stats"]["state"] == "printing")
    with fake.lock:
        fake.status["print_status"]["total_layer"] = 2
    application.wait(lambda: application.request("/printer/objects/query?print_stats")[1]["result"]["status"]
                     ["print_stats"]["info"]["total_layer"] == 2)
    with fake.lock:
        del fake.status["print_status"]["total_layer"]
    refreshes = fake.count(1002)
    application.wait(lambda: fake.count(1002) >= refreshes + 2)
    assert application.request("/printer/objects/query?print_stats")[1]["result"]["status"]["print_stats"]["info"]["total_layer"] == 2
    assert application.upload("single.gcode", gcode)[0] == 409
    assert application.request("/server/files/gcodes/single.gcode", "DELETE")[0] == 409
    assert application.request("/printer/print/start", "POST", {"filename": "single.gcode"})[0] == 409
    assert fake.count(1020) == 1
    assert application.request("/printer/print/pause", "POST")[0] == 200
    assert application.request("/printer/print/resume", "POST")[0] == 200
    assert application.request("/printer/print/cancel", "POST")[0] == 200
    application.wait(lambda: application.request("/printer/objects/query?print_stats")[1]["result"]["status"]["print_stats"]["state"] == "cancelled")
    assert application.upload("multi.gcode", b"T0\nT1\n")[0] == 201
    assert application.request("/printer/print/start", "POST", {"filename": "multi.gcode"})[0] == 409
    assert fake.count(1020) == 1, "An incomplete Canvas mapping must not default silently to a tray."
    before = fake.count(1020)
    status, result, _ = application.upload("automatic.gcode", gcode, start=True)
    assert status == 201 and result["print_started"] is True
    assert fake.count(1020) == before + 1, "Upload-and-print must start exactly once."
    application.wait(lambda: application.request("/printer/objects/query?print_stats")[1]["result"]["status"]
                     ["print_stats"]["info"]["total_layer"] is None)
    for method, endpoint in ((1023, "/printer/print/resume"), (1022, "/printer/print/cancel")):
        fake.delayed_method = method
        before = fake.count(method)
        assert application.request(endpoint, "POST")[0] == 200, "Resume/cancel acknowledgments may exceed status-query timeouts."
        assert fake.count(method) == before + 1, "Slow control acknowledgments must never cause command retries."
    fake.delayed_method = None
    for terminal in ("complete", "cancelled"):
        with fake.lock:
            fake.status["machine_status"]["status"] = 2
            fake.status["machine_status"]["sub_status"] = 2077 if terminal == "complete" else 2504
            fake.status["print_status"]["state"] = terminal
            fake.status["print_status"]["filename"] = "automatic.gcode"
        application.wait(lambda: application.request("/printer/objects/query?print_stats")[1]["result"]["status"]
                         ["print_stats"]["state"] == terminal)
        with fake.lock:
            fake.status["machine_status"]["status"] = 1
            fake.status["machine_status"]["sub_status"] = 0
            fake.status["print_status"].update({"state": "", "filename": "", "uuid": ""})
        refreshes = fake.count(1002)
        application.wait(lambda: fake.count(1002) >= refreshes + 2)
        stats = application.request("/printer/objects/query?print_stats")[1]["result"]["status"]["print_stats"]
        assert stats["state"] == terminal and stats["filename"] == "automatic.gcode", "Stock firmware clearing idle telemetry must not erase a known job outcome."
    assert application.upload("fresh-job.gcode", gcode, start=True)[0] == 201
    application.wait(lambda: application.request("/printer/objects/query?print_stats")[1]["result"]["status"]
                     ["print_stats"]["filename"] == "fresh-job.gcode")
    assert application.request("/printer/objects/query?print_stats")[1]["result"]["status"]["print_stats"]["state"] == "printing"
    assert application.request("/printer/print/cancel", "POST")[0] == 200
    fake.reject_method = 1021
    assert application.request("/printer/print/pause", "POST")[0] == 400
    fake.reject_method = None
    fake.skip_method = 1021
    before = fake.count(1021)
    assert application.request("/printer/print/pause", "POST")[0] == 504
    assert fake.count(1021) == before + 1, "A control request must not be retried after a missing acknowledgment."
    fake.skip_method = None
    assert application.request("/bridge/logout", "POST", key=None, headers={"Cookie": cookie})[0] == 200
    assert application.request("/server/info", key=None, headers={"Cookie": cookie})[0] == 401


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("executable")
    parser.add_argument("--serve", action="store_true", help="Run a simulator for manual browser checks.")
    arguments = parser.parse_args()
    executable = str(pathlib.Path(arguments.executable).resolve())
    fake = FakePrinter()
    application = None
    with tempfile.TemporaryDirectory(prefix="cc2moonraker-integration-") as directory:
        try:
            application = Application(executable, fake, directory)
            if arguments.serve:
                print(json.dumps({"url": application.base, "api_key": KEY, "temporary_directory": directory}), flush=True)
                while True:
                    time.sleep(1)
            test(application, fake)
            print("Simulator integration passed: embedded Mainsail, auth, MQTT registration, state mapping, JSON-RPC, storage, print/control acknowledgment and safety failures.")
        except BaseException:
            if application is not None:
                print(application.log_path.read_text(errors="replace")[-7000:])
            raise
        finally:
            if application is not None:
                application.close()
            fake.close()


if __name__ == "__main__":
    main()
