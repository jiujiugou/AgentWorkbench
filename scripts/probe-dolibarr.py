#!/usr/bin/env python3
"""Dolibarr 24 的约束探测：不问「能不能跑通」，只问「它怎么拒绝」。

为什么是探测而不是验收
    真实企业给过来的条件从来不是干净的。要知道它接受什么、拒绝时给什么码，
    才能写对 ActionSpec 的必填项、写对 DolibarrErrorCodes 的翻译表。
    跑通了 happy path 不产生任何可用信息；每条路撞出一句话才产生。

每一条探测都对应一个将来的代码位置
    缺 login / 缺 lastname        → ActionSpec 的必填项，不是我们猜的
    重复 login                    → 唯一性错误码翻译
    不设 pass                     → 决定「建账号」和「设凭据」要不要拆成两个动作
    statut 越界                   → 枚举校验严格度，决定 Rules 要不要前置拦
    只读用户写                     → 权限拒绝的措辞（要能翻成 permission_denied）
    读不存在的 id                  → 404 还是 200+空，决定 QuerySpec 怎么判「查不到」
    statut=0 再启用                → 关闭是否可逆，逆动作能不能这么写

与 Odoo 的形状差异是重点
    Odoo 抛 odoo.exceptions.AccessError，名字与措辞分开给；
    Dolibarr 只给 HTTP 码 + 一句 message，名字要我们自己从措辞里认。
    这不是缺陷，是「两家连错误的表达方式都不同」——正是要接两个真系统的理由。

用法
    python3 probe-dolibarr.py                     # 用 api_key.txt
    python3 probe-dolibarr.py --key <DOLAPIKEY>
    python3 probe-dolibarr.py --keep              # 留住造出来的用户，进界面看

2026-12-09 对 Dolibarr 24.0.3 的实测结论（写在这里，因为它比注释更容易被再次读到）
    1. 缺 login      → 500「login field missing」。message 是真话，没有 error["0"]。
    2. 缺 lastname   → 200，建成了，lastname 是空串。**不是必填**，企业脏数据的来源之一。
    3. 不设 pass     → 200，建成且 statut=1。允许「有账号、无密码」，所以建账号和设凭据
                       可以拆成两个动作，凭据不必由底座制造。
    4. 重复 login    → 500，原因在 error["0"]：「登陆 xxx 已经存在。」（原文如此，带错别字）
                       —— 文案走 i18n 且不稳定，绝不能拿来分类。
    5. statut=2/-1/99 → **全部 200，并且实际写成 1**。枚举校验宽松、静默纠正。
                       这意味着「传 0 想建停用账号」可能变成「建了个活跃账号」。
                       写这一类动作之前，Rules 必须自己拦枚举；写完必须回读确认。
    6. 读不存在的 id → 404「User not found」。干净，QuerySpec 可以据此判「查不到」。
    7. 未知字段      → 200，静默忽略、不回显。所以不能把 aw_request_id 之类的私有标注
                       带过去，按业务键反查只能靠对方的字段。
    8. 低权限建用户  → 403「User creation not allowed for login xxx」。权限判定来自对方。
    9. statut=0 再启用 → 200，可逆。
   10. DELETE        → 真删（删后 404），不是软删。所以逆动作只能用 statut=0，不能用删除。
   11. PUT api_key   → 405「The property api_key can't be set/modified using the APIs」。
                       凭据只能来自对方界面/数据库，底座不能制造凭据——正本 §1.2 的实证。
"""

from __future__ import annotations

import argparse
import json
import sys
import urllib.error
import urllib.request

BASE = "http://127.0.0.1:8090/api/index.php"


def call(method: str, path: str, key: str, body: dict | None = None, timeout: int = 30):
    """返回 (http_code, payload)。payload 是解析后的 JSON，或原始文本的兜底。"""
    data = None
    headers = {"DOLAPIKEY": key, "Accept": "application/json"}
    if body is not None:
        data = json.dumps(body).encode("utf-8")
        headers["Content-Type"] = "application/json"
    req = urllib.request.Request(BASE + path, data=data, headers=headers, method=method)
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            raw = resp.read().decode("utf-8", "replace")
            code = resp.status
    except urllib.error.HTTPError as exc:
        raw = exc.read().decode("utf-8", "replace")
        code = exc.code
    except Exception as exc:  # 连不上就是连不上，也要如实报
        return 0, {"transport_error": f"{type(exc).__name__}: {exc}"}
    try:
        return code, json.loads(raw)
    except ValueError:
        return code, {"raw": raw[:400]}


def why(payload) -> str:
    """把 Dolibarr 的拒绝理由压成一行。

    坑：真正的原因不在 error.message 里，而在一个数字键 error["0"] 里。
        message 永远是一句 "Internal Server Error: Error creating"，
        而 "0" 才写着「您的密码必须至少包含 12 个字符」这类话。
        只看 message 会得出「它什么都报同一个错」的错误结论——
        这条是实测撞出来的，不是文档写的。
    """
    if isinstance(payload, dict):
        err = payload.get("error")
        if isinstance(err, dict):
            reason = err.get("0") or err.get("message", "")
            return f"code={err.get('code')} · {str(reason)[:200]}"
        if "transport_error" in payload:
            return payload["transport_error"]
        if "raw" in payload:
            return payload["raw"][:180]
        return json.dumps(payload, ensure_ascii=False)[:180]
    return str(payload)[:180]


class Report:
    def __init__(self):
        self.rows: list[tuple[str, str, str]] = []

    def probe(self, name: str, expect: str, code: int, payload, extra: str = ""):
        """一条探测：记下期望与实际，不判通过/失败——探测没有通过这回事。"""
        verdict = "符合预期" if self._match(expect, code, payload) else "与预期不同"
        detail = why(payload)
        if extra:
            detail = extra + " · " + detail
        self.rows.append((name, expect, f"HTTP {code} · {verdict} · {detail}"))
        print(f"\n[{name}]")
        print(f"  期望：{expect}")
        print(f"  实际：HTTP {code} · {verdict}")
        print(f"        {detail}")

    @staticmethod
    def _match(expect: str, code: int, payload) -> bool:
        text = why(payload).lower()
        if "必填" in expect or "缺" in expect:
            return code >= 400 or "must" in text or "required" in text
        if "重复" in expect or "唯一" in expect:
            return code >= 400 or "already" in text or "exist" in text
        if "拒绝" in expect or "越权" in expect:
            return code in (401, 403) or "forbidden" in text or "not allowed" in text
        if "404" in expect:
            return code == 404
        if "成功" in expect or "允许" in expect:
            return 200 <= code < 300
        return code >= 400

    def dump(self):
        print("\n" + "=" * 78)
        print("约束与拒绝码表")
        print("=" * 78)
        for name, expect, actual in self.rows:
            print(f"\n{name}")
            print(f"  期望 {expect}")
            print(f"  实际 {actual}")


def main() -> int:
    ap = argparse.ArgumentParser(description="Dolibarr 24 约束探测")
    ap.add_argument("--key", default=None)
    ap.add_argument("--key-file", default="D:/resource/_probe/api_key.txt")
    ap.add_argument("--keep", action="store_true")
    ap.add_argument("--lowpriv-key", default=None,
                    help="低权限用户的 DOLAPIKEY；不给就跳过越权那条")
    a = ap.parse_args()

    key = a.key
    if not key:
        with open(a.key_file, encoding="utf-8") as f:
            key = f.read().strip()

    rep = Report()
    made: list[int] = []

    print(f"目标 {BASE}  key={key[:8]}…")

    # 0. 基线：先确认它是活的、版本对不对。不是探测的一部分，是前置。
    code, payload = call("GET", "/status", key)
    print(f"前置：/status HTTP {code} · {why(payload)}")
    if code != 200:
        print("连不上或 key 无效，后面都不用跑。")
        return 2

    # 1. 缺 login：它是必填项还是我们以为的必填项
    code, payload = call("POST", "/users", key, {"lastname": "PROBE-NOLOGIN", "pass": "Probe1234!xyz"})
    rep.probe("1 缺 login 建用户", "必填拒绝（4xx 且提到 must/required）", code, payload)

    # 2. 缺 lastname：Dolibarr 的 lastname 也可能必填
    code, payload = call("POST", "/users", key, {"login": "probe-nolast", "pass": "Probe1234!xyz"})
    rep.probe("2 缺 lastname 建用户", "必填拒绝", code, payload)

    # 3. 不设 pass：这一条决定「建账号」和「设凭据」要不要拆成两个动作
    code, payload = call("POST", "/users", key, {"login": "probe-nopass", "lastname": "PROBE-NOPASS"})
    if 200 <= code < 300:
        uid = payload if isinstance(payload, int) else payload.get("id")
        if isinstance(uid, int):
            made.append(uid)
            # 建成了，继续问：它登得上吗（statut 与 pass 的实际状态）
            code2, p2 = call("GET", f"/users/{uid}", key)
            statut = p2.get("statut") if isinstance(p2, dict) else "?"
            rep.probe("3 不设 pass 建用户", "允许，但账号不可登录（pass 为空）", code,
                      payload, extra=f"建成 id={uid} statut={statut}")
        else:
            rep.probe("3 不设 pass 建用户", "允许", code, payload)
    else:
        rep.probe("3 不设 pass 建用户", "可能被拒——那就要拆成建账号与设凭据两步", code, payload)

    # 4. 重复 login：唯一性错误的形状
    dup = {"login": "probe-dup", "lastname": "PROBE-DUP", "pass": "Probe1234!xyz"}
    code, payload = call("POST", "/users", key, dict(dup))
    if 200 <= code < 300:
        uid = payload if isinstance(payload, int) else payload.get("id")
        if isinstance(uid, int):
            made.append(uid)
    code, payload = call("POST", "/users", key, dict(dup))
    rep.probe("4 重复 login", "唯一性拒绝（不是 500）", code, payload)

    # 5. statut 越界：枚举校验严格还是宽松
    for bad in (2, -1, 99):
        code, payload = call("POST", "/users", key,
                             {"login": f"probe-statut{bad}", "lastname": f"PROBE-S{bad}",
                              "pass": "Probe1234!xyz", "statut": bad})
        if 200 <= code < 300:
            uid = payload if isinstance(payload, int) else payload.get("id")
            if isinstance(uid, int):
                made.append(uid)
                got = call("GET", f"/users/{uid}", key)[1]
                actual = got.get("statut") if isinstance(got, dict) else "?"
                extra = f"接受了，实际写成 statut={actual}"
            else:
                extra = "接受了"
            rep.probe(f"5 statut={bad}", "应当拒绝（枚举只有 0/1）", code, payload, extra=extra)
        else:
            rep.probe(f"5 statut={bad}", "拒绝", code, payload)

    # 6. 读不存在的 id：404 还是 200+空。这条决定 QuerySpec 怎么判「查不到」
    code, payload = call("GET", "/users/999999", key)
    rep.probe("6 读不存在的 id", "404（不是 200 + 空对象）", code, payload)

    # 7. 未知字段：忽略还是报错。决定我们能不能顺手带私有标注
    code, payload = call("POST", "/users", key,
                         {"login": "probe-extra", "lastname": "PROBE-EXTRA",
                          "pass": "Probe1234!xyz", "aw_request_id": "should-be-ignored"})
    if 200 <= code < 300:
        uid = payload if isinstance(payload, int) else payload.get("id")
        if isinstance(uid, int):
            made.append(uid)
            got = call("GET", f"/users/{uid}", key)[1]
            echoed = "aw_request_id" in json.dumps(got, ensure_ascii=False) if isinstance(got, dict) else False
            rep.probe("7 未知字段", "静默忽略（不回显、不报错）", code, payload,
                      extra=f"建成 id={uid}，回显={echoed}")
    else:
        rep.probe("7 未知字段", "报错——那私有标注只能放本地", code, payload)

    # 8. 越权：低权限用户能不能建用户。没有低权限 key 就明说跳过，不假装测过
    if a.lowpriv_key:
        code, payload = call("POST", "/users", a.lowpriv_key,
                             {"login": "probe-should-not-exist", "lastname": "X", "pass": "Probe1234!xyz"})
        rep.probe("8 低权限用户建用户", "权限拒绝（401/403 或 Forbidden）", code, payload)
    else:
        print("\n[8 低权限用户建用户]\n  跳过：没给 --lowpriv-key。用 admin 测这条等于没测。")

    # 9. 关闭再启用：逆动作能不能这么写
    if made:
        uid = made[0]
        code, payload = call("PUT", f"/users/{uid}", key, {"statut": 0})
        off = why(payload)
        code2, payload2 = call("PUT", f"/users/{uid}", key, {"statut": 1})
        rep.probe("9 statut=0 后再启用", "允许（关闭可逆），且不需要额外前置", code2, payload2,
                  extra=f"关闭 HTTP {code} · {off[:90]}")

    # 10. 删除的语义：真删还是软删
    if made:
        uid = made[0]
        code, payload = call("DELETE", f"/users/{uid}", key)
        still = call("GET", f"/users/{uid}", key)
        rep.probe("10 删除用户", "真删（删后 404）还是软删（仍能读到 statut=-1）",
                  code, payload, extra=f"删后读取 HTTP {still[0]}")

    rep.dump()

    if not a.keep and made:
        print("\n清理：剩下的探测用户")
        for uid in made[1:] if made else []:
            c, _ = call("DELETE", f"/users/{uid}", key)
            print(f"  id={uid} → HTTP {c}")
    elif a.keep:
        print(f"\n--keep：保留 {made}，进界面搜 probe- 能看到")

    return 0


if __name__ == "__main__":
    try:
        sys.stdout.reconfigure(encoding="utf-8")
    except Exception:
        pass
    sys.exit(main())
