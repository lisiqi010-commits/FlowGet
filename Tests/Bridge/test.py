"""Run on Windows: py Tests/Bridge/test.py path/to/FlowGet.exe

Exercises Chrome's native message framing, the named pipe and the real queue.
No browser, extension installation or credentials required. Only the optional
--public-sample test uses the network to fetch the public Big Buck Bunny film.
"""
import argparse
import hashlib
import json
import os
import struct
import subprocess
import threading
import time
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path


ORIGIN = "chrome-extension://lbflpgcmdfbicidccodbanjedapdiaab/"
FILE = bytes(range(256)) * 1024 + b"test payload"
HTML = b"<!doctype html><title>Sign in</title>"


class Fixture(BaseHTTPRequestHandler):
    def do_GET(self):
        page = self.path == "/html"
        body = HTML if page else FILE
        self.send_response(200)
        self.send_header("Content-Type", "text/html" if page else "application/octet-stream")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        try:
            self.wfile.write(body)
        except ConnectionError:  # The app rejects mismatched headers before reading the body.
            pass

    def log_message(self, *args):
        pass


def expect(condition, message):
    if not condition:
        raise AssertionError(message)


def check_file(path):
    until = time.monotonic() + 8
    while not path.exists() and time.monotonic() < until:
        time.sleep(0.05)
    expect(path.is_file(), f"Missing output: {path}")
    data = path.read_bytes()
    expect(len(data) == len(FILE), f"Wrong size: {path}")
    expect(hashlib.sha256(data).digest() == hashlib.sha256(FILE).digest(), f"Bad SHA-256: {path}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("exe", type=Path)
    parser.add_argument("--public-sample", action="store_true")
    args = parser.parse_args()
    exe = args.exe.resolve(strict=True)
    test_id = uuid.uuid4().hex
    root = Path(os.environ["LOCALAPPDATA"]).resolve() / "FlowGet" / ("test-" + test_id)
    downloads = root / "Downloads"
    startup = subprocess.STARTUPINFO()
    startup.dwFlags |= subprocess.STARTF_USESHOWWINDOW
    startup.wShowWindow = subprocess.SW_HIDE
    options = dict(env=dict(os.environ, FLOWGET_TEST_ID=test_id), cwd=exe.parent,
                   creationflags=subprocess.CREATE_NO_WINDOW, startupinfo=startup)

    def native(message, expected):
        body = json.dumps(message, ensure_ascii=False).encode("utf-8")
        frame = struct.pack("<I", len(body)) + body
        with subprocess.Popen([exe, ORIGIN, "--parent-window=0"], stdin=subprocess.PIPE,
                              stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, **options) as host:
            host.stdin.write(frame)
            host.stdin.close()
            # Replies are tiny. Read one frame, not EOF, since an auto-launched
            # desktop process can inherit a pipe handle from the native host.
            try:
                code = host.wait(timeout=18)
            except subprocess.TimeoutExpired:
                host.kill()
                raise
            expect(code == 0, f"Native host exited with code {code}")
            header = host.stdout.read(4)
            expect(len(header) == 4, "Missing response length")
            length, = struct.unpack("<I", header)
            expect(0 < length <= 196608, f"Invalid frame size: {length}")
            data = host.stdout.read(length)
            expect(len(data) == length, "Truncated response")
        reply = json.loads(data.decode("utf-8"))
        expect(reply.get("ok") is expected, f"For {message!r} received {reply!r}")

    with ThreadingHTTPServer(("127.0.0.1", 0), Fixture) as server:
        root.mkdir(parents=True, exist_ok=False)
        downloads.mkdir()
        threading.Thread(target=server.serve_forever, daemon=True).start()
        launched = False

        def download(route, filename, *, automatic=True, size=len(FILE), ok=True, ttl=11500):
            url = f"http://127.0.0.1:{server.server_port}/{route}"
            native(dict(type="download", url=url, filename=filename, automatic=automatic,
                        size=size, expiresAt=int(time.time() * 1000) + ttl), ok)

        try:
            native({"type": "ping"}, True)
            expect((root / "chrome-connected").exists(), "Host did not use the isolated data folder")
            native({"type": "download", "url": "file:///not-a-web-link"}, False)
            native({"type": "invalid"}, False)
            print("PASS ping and invalid messages")

            launched = True
            download("auto", "自动.bin")
            check_file(downloads / "自动.bin")
            print("PASS automatic handoff, length and SHA-256")

            download("wrong-size", "wrong.bin", size=len(FILE) + 1, ok=False)
            download("html", "login.bin", size=len(HTML), ok=False)
            download("expired", "late.bin", ttl=-1000, ok=False)
            expect(set(downloads.iterdir()) == {downloads / "自动.bin"}, "Rejected handoff left a file")
            print("PASS size mismatch, HTML and expired requests rejected")

            original = downloads / "existing.bin"
            original.write_bytes(b"never replace this file")
            download("duplicate", original.name)
            check_file(downloads / "existing (1).bin")
            expect(original.read_bytes() == b"never replace this file", "Existing file overwritten")
            print("PASS same-name protection")

            download("manual", "manual.bin", automatic=False)
            check_file(downloads / "manual.bin")
            print("PASS manual handoff")

            if args.public_sample:
                native(dict(type="download", url="https://www.bilibili.com/video/BV1Fb4111732/",
                            filename="sample.mp4", automatic=False, video=True, hls=False,
                            expiresAt=int(time.time()*1000) + 11500), True)
                until = time.monotonic() + 90
                while not list(downloads.glob("*.mp4")) and time.monotonic() < until:
                    time.sleep(0.25)
                movies = list(downloads.glob("*.mp4"))
                expect(len(movies) == 1 and movies[0].name != "sample.mp4", "Missing titled Bili MP4")
                probe = subprocess.check_output(
                    ["ffprobe", "-v", "error", "-show_entries", "stream=codec_type,height,duration",
                     "-of", "json", movies[0]], timeout=15, **options)
                streams = {s["codec_type"]: s for s in json.loads(probe)["streams"]}
                expect(set(streams) == {"audio", "video"}, "Expected both audio and video")
                expect(all(633 < float(s["duration"]) < 636 for s in streams.values()), "Incomplete movie")
                print("PASS Bili public sample via bridge, queue, mux and final save", streams)
        finally:
            server.shutdown()
            if launched:
                subprocess.run([exe, "--test-exit"], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                               stderr=subprocess.DEVNULL, timeout=12, check=True, **options)
                time.sleep(0.5)
            if (root / "error.txt").exists():
                print((root / "error.txt").read_text(encoding="utf-8-sig"))
            # Limit cleanup to the two folders created above, never the regular queue.
            for folder in (downloads, root):
                for item in folder.iterdir():
                    if item.is_file():
                        item.unlink()
                folder.rmdir()


if __name__ == "__main__":
    main()
