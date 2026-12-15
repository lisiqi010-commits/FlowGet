"""Short-lived loopback fixture to test a user-initiated download of the bundled guide."""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import quote
import time

file = Path(__file__).resolve().parents[2] / "release" / "轻舟下载使用说明.txt"
payload = file.read_bytes()
class Guide(BaseHTTPRequestHandler):
    def do_GET(self):
        if self.path == "/":
            html = ('<!doctype html><meta charset=utf-8><title>轻舟下载 · 本机验证</title>'
                    '<body style="text-align:center;background:#f1f8f7;color:#183e40;font:16px Microsoft YaHei;padding:12vh">'
                    '<h1>轻舟下载</h1><p>这是本机上的下载测试页。文件由本机提供，无需登录。</p>'
                    '<a style="text-decoration:none;display:inline-block;margin:24px;padding:14px 24px;background:#087f70;border-radius:10px;color:white" '
                    'href="/guide.txt" download="轻舟下载使用说明.txt">下载轻舟使用说明</a></body>').encode()
            self.send_response(200)
            self.send_header("Content-Type", "text/html; charset=utf-8")
            self.send_header("Content-Length", str(len(html)))
            self.end_headers()
            self.wfile.write(html)
        elif self.path == "/guide.txt":
            print("FlowGet" if self.headers.get("User-Agent","").startswith("FlowGet/") else "Browser",flush=True)
            self.send_response(200)
            self.send_header("Content-Type", "text/plain; charset=utf-8")
            self.send_header("Content-Disposition", "attachment; filename*=UTF-8''" + quote(file.name))
            self.send_header("Content-Length", str(len(payload)))
            self.send_header("Cache-Control","no-store")
            self.end_headers()
            try:
                for i in range(0, len(payload), 128):
                    self.wfile.write(payload[i:i+128])
                    self.wfile.flush()
                    time.sleep(.13)
            except ConnectionError:
                pass
        else:
            self.send_error(404)
    def log_message(self,*args): pass
with ThreadingHTTPServer(("127.0.0.1",0),Guide) as server:
    server.timeout=1
    print(f"http://127.0.0.1:{server.server_port}/",flush=True)
    started=time.time()
    signal=Path("artifacts/guide.finished")
    end=time.monotonic()+120
    while time.monotonic()<end and not (signal.is_file() and signal.stat().st_mtime >= started):
        server.handle_request()
