"""Short-lived loopback test page serving only locally generated, unencrypted sample video."""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import urlsplit
import time
import subprocess
import json
import hashlib

root = Path(__file__).resolve().parents[2] / "artifacts"
folder = root / "video-fixture"
folder.mkdir(parents=True, exist_ok=True)
exe = Path.home() / "AppData/Local/Microsoft/WinGet/Links/ffmpeg.exe"
def run(*args):
    subprocess.run([str(exe),"-v","error","-nostdin","-y",*args],cwd=folder,check=True,
                   creationflags=subprocess.CREATE_NO_WINDOW)
run("-f","lavfi","-i","testsrc2=size=640x360:rate=24", "-f","lavfi","-i","anullsrc=r=44100:cl=stereo",
    "-t","8","-c:v","libx264","-preset","veryfast","-g","24","-sc_threshold","0","-c:a","aac",
    "-movflags","+faststart","sample.mp4")
run("-i","sample.mp4","-c","copy","-f","hls","-hls_time","1","-hls_playlist_type","vod","movie.m3u8")
files = {"/"+p.name:p.read_bytes() for p in folder.iterdir() if p.suffix in (".ts",".mp4",".m3u8")}
html = """<!doctype html><meta charset=utf-8><title>轻舟下载 · 本机视频验证</title>
<style>body{background:#f6faf9;color:#193236;text-align:center;font:16px Microsoft YaHei;padding:5vh}
video{border-radius:14px;max-width:75vw}p{color:#4b7069}h1{font-size:24px}</style>
<h1>轻舟下载 · 网页视频验证</h1><p>本机生成的 8 秒测试样片，提供 MP4 和 HLS 两种格式。</p>
<video controls autoplay muted loop width=540 src="/sample.mp4" title="轻舟视频测试 MP4"></video>
<video preload=none hidden title="轻舟视频测试 HLS"><source type="application/vnd.apple.mpegurl" src="/movie.m3u8"></video>""".encode()

class Video(BaseHTTPRequestHandler):
    def do_GET(self):
        name=urlsplit(self.path).path
        if name!="/" and name not in files:
            self.send_error(404)
            return
        body = html if name == "/" else files[name]
        flow = self.headers.get("User-Agent","").startswith("FlowGet/")
        print("FlowGet" if flow else "Chrome",name,flush=True)
        self.send_response(200)
        self.send_header("Content-Type","text/html; charset=utf-8" if name=="/" else
                         "application/vnd.apple.mpegurl" if name.endswith(".m3u8") else
                         "video/mp2t" if name.endswith(".ts") else "video/mp4")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control","no-store")
        self.end_headers()
        try:
            if flow and name.endswith(".ts"):
                time.sleep(1.7)
            if flow and name.endswith(".mp4"):
                for i in range(0,len(body),8192):
                    self.wfile.write(body[i:i+8192])
                    time.sleep(.2)
            else:
                self.wfile.write(body)
        except ConnectionError:
            pass
    def log_message(self,*args): pass

with ThreadingHTTPServer(("127.0.0.1",0),Video) as server:
    server.timeout=1
    print(f"http://127.0.0.1:{server.server_port}/",flush=True)
    started=time.time()
    signal=root/"video.finished"
    while time.time()-started<270 and not (signal.is_file() and signal.stat().st_mtime >= started):
        server.handle_request()
