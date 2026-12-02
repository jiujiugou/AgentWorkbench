"""本地脚本化 OpenAI 兼容端点：只为端到端回放，返回一句固定答复。"""
import json
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

REPLY = "这是脚本化模型的一次真实答复：S01 输入编号已进入身份作用域，run 完整跑通。"


class Handler(BaseHTTPRequestHandler):
    def do_POST(self):
        length = int(self.headers.get("Content-Length", "0"))
        try:
            body = json.loads(self.rfile.read(length) or b"{}")
        except Exception:
            body = {}

        if not self.path.endswith("/chat/completions"):
            self.send_error(404)
            return

        model = body.get("model", "scripted-e2e")
        base = {"id": "chatcmpl-e2e", "created": int(time.time()), "model": model}

        if body.get("stream"):
            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream")
            self.send_header("Cache-Control", "no-cache")
            self.end_headers()
            for piece in (REPLY[:12], REPLY[12:]):
                chunk = dict(base, object="chat.completion.chunk", choices=[
                    {"index": 0, "delta": {"role": "assistant", "content": piece}, "finish_reason": None}])
                self.wfile.write(("data: " + json.dumps(chunk) + "\n\n").encode())
                self.wfile.flush()
            fin = dict(base, object="chat.completion.chunk", choices=[
                {"index": 0, "delta": {}, "finish_reason": "stop"}],
                usage={"prompt_tokens": 11, "completion_tokens": 22, "total_tokens": 33})
            self.wfile.write(("data: " + json.dumps(fin) + "\n\n").encode())
            self.wfile.write(b"data: [DONE]\n\n")
            self.wfile.flush()
        else:
            payload = dict(base, object="chat.completion", choices=[
                {"index": 0, "message": {"role": "assistant", "content": REPLY}, "finish_reason": "stop"}],
                usage={"prompt_tokens": 11, "completion_tokens": 22, "total_tokens": 33})
            raw = json.dumps(payload).encode()
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(raw)))
            self.end_headers()
            self.wfile.write(raw)

    def do_GET(self):
        if self.path.endswith("/models"):
            raw = json.dumps({"object": "list", "data": [{"id": "scripted-e2e", "object": "model"}]}).encode()
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(raw)))
            self.end_headers()
            self.wfile.write(raw)
        else:
            self.send_error(404)

    def log_message(self, fmt, *args):
        pass


if __name__ == "__main__":
    ThreadingHTTPServer(("127.0.0.1", 18080), Handler).serve_forever()
