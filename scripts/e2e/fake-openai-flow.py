"""本地 OpenAI 兼容端点：第一轮返回 run_action_flow 的 tool_call，第二轮返回收尾答复。

只为端到端验证「前端输入 → 模型调编排工具 → 真 Gitea 两步流程」这条链，
模型行为是脚本化的（回放），其余全是生产代码与生产路径。
"""
import json
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

PORT = 18089
TOOL_ARGS = json.dumps({"flowId": "gitea.repo.read"}, ensure_ascii=False)


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_POST(self):
        length = int(self.headers.get("Content-Length", "0"))
        try:
            body = json.loads(self.rfile.read(length) or b"{}")
        except Exception:
            body = {}

        if not self.path.endswith("/chat/completions"):
            self.send_error(404)
            return

        model = body.get("model", "scripted-flow")
        messages = body.get("messages", [])
        has_tool_result = any(m.get("role") == "tool" for m in messages)
        base = {"id": "chatcmpl-flow", "created": int(time.time()), "model": model}

        if not has_tool_result:
            # 第一轮：让模型发起编排工具调用
            message = {
                "role": "assistant",
                "content": None,
                "tool_calls": [{
                    "id": "call_flow_1",
                    "type": "function",
                    "function": {"name": "run_action_flow", "arguments": TOOL_ARGS},
                }],
            }
            finish = "tool_calls"
        else:
            # 第二轮：拿到工具结果后收尾
            message = {"role": "assistant", "content": "编排流程已按预定义顺序执行完毕，结果见工具返回的 state 与每步 requestId。"}
            finish = "stop"

        if body.get("stream"):
            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream")
            self.send_header("Cache-Control", "no-cache")
            self.end_headers()
            first = dict(base, object="chat.completion.chunk", choices=[
                {"index": 0, "delta": {"role": "assistant",
                 "tool_calls": message.get("tool_calls")} if not has_tool_result
                 else {"role": "assistant", "content": message["content"]},
                 "finish_reason": None}])
            fin = dict(base, object="chat.completion.chunk", choices=[
                {"index": 0, "delta": {}, "finish_reason": finish}])
            self.wfile.write(("data: " + json.dumps(first) + "\n\n").encode())
            self.wfile.write(("data: " + json.dumps(fin) + "\n\n").encode())
            self.wfile.write(b"data: [DONE]\n\n")
            self.wfile.flush()
        else:
            payload = dict(base, object="chat.completion", choices=[
                {"index": 0, "message": message, "finish_reason": finish}],
                usage={"prompt_tokens": 0, "completion_tokens": 0, "total_tokens": 0})
            data = json.dumps(payload).encode()
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)


if __name__ == "__main__":
    print(f"fake-openai-flow listening on http://127.0.0.1:{PORT}/v1", flush=True)
    ThreadingHTTPServer(("127.0.0.1", PORT), Handler).serve_forever()
