"""本地脚本化 OpenAI 兼容端点：前端演示专用。

行为按轮次固定：
  第 1 轮（请求里没有 tool 消息）→ 发一个 propose_action 工具调用，
      actionKey=issue.close，argumentsJson={"number":19}。
  第 2 轮（请求里带 tool 消息）→ 回一句人话："已提交关闭请求，等待人工审批。"

这样前端聊天框输入任何文本都会走完整链路：真 SignalR → 真 Hub → 真四道闸
→ 审批挂起 → 审批页出现待办。唯一回放的是"模型决定调哪个工具"这一环，
对应项目判据里"拿掉模型还能安全拒绝"——安全判定全在网关，不在模型。

只用于本地演示，不进测试、不进生产。
"""
import json
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

PORT = 18080
FIRST_REPLY = "我先提交关闭请求，等人工批准后才会真正执行。"
FINAL_REPLY = "已提交关闭议题的请求，正在等待人工审批。审批通过后对方系统会真的变更。"

TOOL_NAME = "propose_action"
CALL_ID = "call_demo_issue_close"
ARGS = json.dumps({
    "actionKey": "issue.close",
    "argumentsJson": json.dumps({"number": 19}, ensure_ascii=False, separators=(",", ":")),
}, ensure_ascii=False, separators=(",", ":"))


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

        model = body.get("model", "scripted-toolcall")
        messages = body.get("messages") or []
        has_tool_result = any(m.get("role") == "tool" for m in messages)

        if has_tool_result:
            self._reply_text(model, FINAL_REPLY, body.get("stream"))
        else:
            self._reply_toolcall(model, body.get("stream"))

    def _base(self, model):
        return {"id": "chatcmpl-demo", "created": int(time.time()), "model": model}

    def _sse(self, chunk):
        self.wfile.write(("data: " + json.dumps(chunk, ensure_ascii=False) + "\n\n").encode())
        self.wfile.flush()

    def _reply_text(self, model, text, stream):
        if stream:
            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream")
            self.send_header("Cache-Control", "no-cache")
            self.end_headers()
            for piece in (text[:12], text[12:]):
                if not piece:
                    continue
                self._sse(dict(self._base(model), object="chat.completion.chunk", choices=[
                    {"index": 0, "delta": {"role": "assistant", "content": piece}, "finish_reason": None}]))
            self._sse(dict(self._base(model), object="chat.completion.chunk", choices=[
                {"index": 0, "delta": {}, "finish_reason": "stop"}],
                usage={"prompt_tokens": 20, "completion_tokens": 30, "total_tokens": 50}))
            self.wfile.write(b"data: [DONE]\n\n")
            self.wfile.flush()
        else:
            self._json(dict(self._base(model), object="chat.completion", choices=[
                {"index": 0, "message": {"role": "assistant", "content": text}, "finish_reason": "stop"}],
                usage={"prompt_tokens": 20, "completion_tokens": 30, "total_tokens": 50}))

    def _reply_toolcall(self, model, stream):
        # 第一轮：先说一句，再发工具调用。流式与非流式都给出完整 tool_call。
        tool_call = {"index": 0, "id": CALL_ID, "type": "function",
                     "function": {"name": TOOL_NAME, "arguments": ARGS}}

        if stream:
            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream")
            self.send_header("Cache-Control", "no-cache")
            self.end_headers()
            self._sse(dict(self._base(model), object="chat.completion.chunk", choices=[
                {"index": 0, "delta": {"role": "assistant", "content": FIRST_REPLY}, "finish_reason": None}]))
            self._sse(dict(self._base(model), object="chat.completion.chunk", choices=[
                {"index": 0, "delta": {"tool_calls": [tool_call]}, "finish_reason": None}]))
            self._sse(dict(self._base(model), object="chat.completion.chunk", choices=[
                {"index": 0, "delta": {}, "finish_reason": "tool_calls"}],
                usage={"prompt_tokens": 40, "completion_tokens": 25, "total_tokens": 65}))
            self.wfile.write(b"data: [DONE]\n\n")
            self.wfile.flush()
        else:
            self._json(dict(self._base(model), object="chat.completion", choices=[
                {"index": 0,
                 "message": {"role": "assistant", "content": FIRST_REPLY, "tool_calls": [tool_call]},
                 "finish_reason": "tool_calls"}],
                usage={"prompt_tokens": 40, "completion_tokens": 25, "total_tokens": 65}))

    def _json(self, payload):
        raw = json.dumps(payload, ensure_ascii=False).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(raw)))
        self.end_headers()
        self.wfile.write(raw)

    def do_GET(self):
        if self.path.endswith("/models"):
            self._json({"object": "list", "data": [{"id": "scripted-toolcall", "object": "model"}]})
        else:
            self.send_error(404)

    def log_message(self, fmt, *args):
        pass


if __name__ == "__main__":
    print(f"scripted toolcall model listening on http://127.0.0.1:{PORT}/v1", flush=True)
    ThreadingHTTPServer(("127.0.0.1", PORT), Handler).serve_forever()
